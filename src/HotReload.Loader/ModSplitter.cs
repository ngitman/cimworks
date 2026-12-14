// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Colossal.Mono.Cecil;
using Colossal.Mono.Cecil.Cil;

namespace HotReload
{
    /// <summary>
    /// Prepares a new build of an ordinary, one-DLL mod for running next to the copy the game loaded at startup.
    /// Some types must stay the ones from startup ("pinned"): component types (entities hold their data by type), the
    /// settings, and the IMod itself. They are taken out of the new build, and everything in it that used them is
    /// pointed at the startup copy. The rest of the build is new code. No game state is touched here.
    /// </summary>
    static class ModSplitter
    {
        public const string KeepAttribute = "KeepOnReloadAttribute";
        const string kMod = "Game.Modding.IMod";
        const string kSystem = "Unity.Entities.ComponentSystemBase";

        static readonly string[] s_PinnedInterfaces =
        {
            "Unity.Entities.IComponentData",
            "Unity.Entities.IBufferElementData",
            "Unity.Entities.ISharedComponentData",
            "Unity.Entities.ICleanupComponentData",
            "Unity.Entities.ICleanupBufferElementData",
            "Unity.Entities.ICleanupSharedComponentData",
            "Unity.Entities.ISystem",
            kMod,
        };

        static readonly Dictionary<string, string> s_PinnedBases = new Dictionary<string, string>
        {
            { "Game.Settings.Setting", "the game holds your settings object" },
            { "UnityEngine.Object", "Unity holds objects of it" },
        };

        static readonly string[] s_SaveInterfaces =
        {
            "Colossal.Serialization.Entities.ISerializable",
            "Colossal.Serialization.Entities.IDefaultSerializable",
            "Colossal.Serialization.Entities.IJobSerializable",
        };

        /// <summary>One updateSystem.UpdateAt/UpdateBefore/UpdateAfter call in the mod's OnLoad.</summary>
        public sealed class Scheduled
        {
            public string Method;
            public string System;
            /// <summary>The second type argument, if any, and its assembly (null: the mod itself).</summary>
            public string Other;
            public string OtherAssembly;
            public int Phase;
        }

        public sealed class Result
        {
            public byte[] Image;
            public byte[] Symbols;
            /// <summary>Reflection name of each pinned type, with the reason.</summary>
            public readonly Dictionary<string, string> Pinned = new Dictionary<string, string>();
            /// <summary>Why this build can't be swapped in. Empty if it can.</summary>
            public readonly List<string> NeedsRestart = new List<string>();
            /// <summary>Things that were swapped in fine but that the author should know about.</summary>
            public readonly List<string> Notes = new List<string>();
            public List<Scheduled> Schedule = new List<Scheduled>();
        }

        /// <param name="searchDirs">Where the game's and the mod's own libraries are, to look up base types.</param>
        public static Result Split(byte[] image, byte[] symbols, byte[] startupImage, string newName, params string[] searchDirs)
        {
            var result = new Result();
            using (var resolver = Resolver(searchDirs))
            using (AssemblyDefinition startup = Read(startupImage, null, resolver))
            using (AssemblyDefinition build = Read(image, symbols, resolver))
            {
                ModuleDefinition module = build.MainModule;
                Dictionary<TypeDefinition, string> pinned = FindPinned(module);
                foreach (var entry in pinned)
                    result.Pinned[ReflectionName(entry.Key)] = entry.Value;
                result.Schedule = ReadSchedule(module);
                Compare(startup.MainModule, module, pinned, result);
                if (result.NeedsRestart.Count > 0)
                    return result;

                var startupReference = new AssemblyNameReference(startup.Name.Name, startup.Name.Version) { Culture = startup.Name.Culture };
                module.AssemblyReferences.Add(startupReference);
                var redirect = new Redirect(module, startupReference, pinned.Keys);
                foreach (TypeDefinition type in module.GetTypes().Where(t => !pinned.ContainsKey(t)).ToList())
                    Walk(type, redirect);
                Attributes(build.CustomAttributes, redirect);
                Attributes(module.CustomAttributes, redirect);
                foreach (TypeDefinition type in pinned.Keys)
                {
                    if (type.DeclaringType == null)
                        module.Types.Remove(type);
                    else if (!pinned.ContainsKey(type.DeclaringType))
                        type.DeclaringType.NestedTypes.Remove(type);
                }
                SkipAccessChecks(build);

                build.Name.Name = newName;
                module.Name = newName + ".dll";
                using (var output = new MemoryStream())
                using (var symbolOutput = new MemoryStream())
                {
                    var writer = new WriterParameters();
                    if (symbols != null)
                    {
                        writer.WriteSymbols = true;
                        writer.SymbolWriterProvider = new PortablePdbWriterProvider();
                        writer.SymbolStream = symbolOutput;
                    }
                    build.Write(output, writer);
                    result.Image = output.ToArray();
                    result.Symbols = symbols != null ? symbolOutput.ToArray() : null;
                }
            }
            return result;
        }

        /// <summary>The systems that a build's OnLoad schedules, for starting the startup copy again.</summary>
        public static List<Scheduled> ScheduleOf(byte[] image)
        {
            using (var resolver = Resolver())
            using (AssemblyDefinition build = Read(image, null, resolver))
                return ReadSchedule(build.MainModule);
        }

        static DefaultAssemblyResolver Resolver(params string[] searchDirs)
        {
            var resolver = new DefaultAssemblyResolver();
            foreach (string dir in searchDirs)
                resolver.AddSearchDirectory(dir);
            return resolver;
        }

        static AssemblyDefinition Read(byte[] image, byte[] symbols, IAssemblyResolver resolver)
        {
            var parameters = new ReaderParameters(ReadingMode.Deferred) { AssemblyResolver = resolver };
            if (symbols != null)
            {
                parameters.ReadSymbols = true;
                parameters.SymbolReaderProvider = new PortablePdbReaderProvider();
                parameters.SymbolStream = new MemoryStream(symbols);
            }
            return AssemblyDefinition.ReadAssembly(new MemoryStream(image), parameters);
        }

        static string ReflectionName(TypeReference type) => type.FullName.Replace('/', '+');

        // --- What has to stay -----------------------------------------------------------------------------------

        static Dictionary<TypeDefinition, string> FindPinned(ModuleDefinition module)
        {
            var pinned = new Dictionary<TypeDefinition, string>();
            void Pin(TypeDefinition type, string why)
            {
                if (pinned.ContainsKey(type))
                    return;
                pinned.Add(type, why);
                foreach (TypeDefinition nested in type.NestedTypes)
                    Pin(nested, $"it is inside {type.Name}");
            }

            List<TypeDefinition> all = module.GetTypes().ToList();
            var usesOf = new Dictionary<TypeDefinition, MemberUses>();
            foreach (TypeDefinition type in all)
            {
                Walk(type, usesOf[type] = new MemberUses());
                string why = WhyPinned(type);
                if (why != null)
                    Pin(type, why);
            }

            // New code that hands a value to a pinned type's member, or gets one from it, has to mean the same type.
            bool changed = true;
            while (changed)
            {
                changed = false;
                foreach (TypeDefinition type in all.Where(t => !pinned.ContainsKey(t)).ToList())
                {
                    foreach (MemberReference member in usesOf[type].Members)
                    {
                        TypeDefinition owner = InModule(member.DeclaringType, module);
                        if (owner == null || !pinned.ContainsKey(owner))
                            continue;
                        foreach (TypeDefinition inSignature in InModule(SignatureTypes(member), module).Where(t => !pinned.ContainsKey(t)).ToList())
                        {
                            Pin(inSignature, $"{owner.Name}.{member.Name} uses it");
                            changed = true;
                        }
                    }
                }
                foreach (TypeDefinition type in pinned.Keys.ToList())
                {
                    IEnumerable<TypeReference> parents = type.Interfaces.Select(i => i.InterfaceType).Concat(new[] { type.BaseType }).SelectMany(Parts);
                    foreach (TypeDefinition parent in InModule(parents, module).Where(t => !pinned.ContainsKey(t)).ToList())
                    {
                        Pin(parent, $"{type.Name} is based on it");
                        changed = true;
                    }
                }
            }
            return pinned;
        }

        static string WhyPinned(TypeDefinition type)
        {
            bool isSystem = false;
            string why = null;
            foreach (TypeDefinition t in BaseChain(type))
            {
                isSystem |= t.FullName == kSystem;
                if (why == null && t != type && s_PinnedBases.TryGetValue(t.FullName, out string because))
                    why = because;
                foreach (InterfaceImplementation implemented in t.Interfaces)
                {
                    string name = implemented.InterfaceType.FullName;
                    if (why == null && s_PinnedInterfaces.Contains(name))
                        why = name == kMod ? "the game holds it" : $"it implements {implemented.InterfaceType.Name}";
                }
            }
            if (why != null)
                return why;
            // On a system the attribute means "carry its data over" (see StateCarrier), not "never reload".
            if (!isSystem && type.CustomAttributes.Any(a => a.AttributeType.Name == KeepAttribute))
                return "it is marked [KeepOnReload]";
            return type.CustomAttributes.Any(a => a.AttributeType.Name == "HarmonyPatch") ? "it is a Harmony patch, applied at startup" : null;
        }

        static IEnumerable<TypeDefinition> BaseChain(TypeDefinition type)
        {
            while (type != null)
            {
                yield return type;
                TypeReference next = type.BaseType;
                if (next == null)
                    yield break;
                try { type = next.Resolve(); }
                catch (AssemblyResolutionException) { yield break; }
            }
        }

        static TypeDefinition InModule(TypeReference type, ModuleDefinition module) =>
            type?.GetElementType() is TypeDefinition definition && definition.Module == module ? definition : null;

        static IEnumerable<TypeDefinition> InModule(IEnumerable<TypeReference> types, ModuleDefinition module) =>
            types.Select(t => InModule(t, module)).Where(t => t != null).Distinct();

        static IEnumerable<TypeReference> SignatureTypes(MemberReference member)
        {
            switch (member)
            {
                case FieldReference field:
                    return Parts(field.FieldType);
                case GenericInstanceMethod generic:
                    return SignatureTypes(generic.ElementMethod); // type arguments are the caller's business
                case MethodReference method:
                    return Parts(method.ReturnType).Concat(method.Parameters.SelectMany(p => Parts(p.ParameterType)));
                default:
                    return Enumerable.Empty<TypeReference>();
            }
        }

        /// <summary>A type and every type it is built from: Dictionary&lt;A, B[]&gt; gives Dictionary, A, B[] and B.</summary>
        static IEnumerable<TypeReference> Parts(TypeReference type)
        {
            if (type == null)
                yield break;
            yield return type;
            if (type is GenericInstanceType generic)
                foreach (TypeReference part in generic.GenericArguments.SelectMany(Parts))
                    yield return part;
            if (type is IModifierType modifier)
                foreach (TypeReference part in Parts(modifier.ModifierType))
                    yield return part;
            if (type is TypeSpecification specification && !(type is FunctionPointerType))
                foreach (TypeReference part in Parts(specification.ElementType))
                    yield return part;
        }

        // --- What changed in it -----------------------------------------------------------------------------------

        static void Compare(ModuleDefinition startup, ModuleDefinition build, Dictionary<TypeDefinition, string> pinned, Result result)
        {
            var before = startup.GetTypes().ToDictionary(t => t.FullName);
            foreach (TypeDefinition type in pinned.Keys)
            {
                bool onLoadHelper = OnlyServesOnLoad(type);
                if (!before.TryGetValue(type.FullName, out TypeDefinition old))
                {
                    // A new lambda in OnLoad gets a new compiler-made class; it is reported with OnLoad itself.
                    if (!onLoadHelper)
                        result.NeedsRestart.Add($"{Name(type)} is new, and {pinned[type]}");
                    continue;
                }
                var onLoad = new HashSet<string>(old.Methods.Concat(type.Methods).Where(IsOnLoadCode).Select(Key));
                Dictionary<string, string> was = Describe(old), now = Describe(type);
                foreach (string member in was.Keys.Union(now.Keys))
                {
                    was.TryGetValue(member, out string a);
                    now.TryGetValue(member, out string b);
                    if (a == b)
                        continue;
                    string what = $"{Name(type)}{(member.Length > 0 ? "." + member : "")}";
                    if (onLoad.Contains(member) || onLoadHelper)
                        result.Notes.Add($"{what} changed; the systems it schedules are applied, anything else in it needs a restart");
                    else
                        result.NeedsRestart.Add($"{what} {(a == null ? "is new" : b == null ? "is gone" : "changed")}, and {pinned[type]}");
                }
            }

            var saved = new HashSet<string>(startup.GetTypes().Where(IsSavedSystem).Select(t => t.FullName));
            foreach (TypeDefinition type in build.GetTypes().Where(t => !pinned.ContainsKey(t) && IsSavedSystem(t) && !saved.Contains(t.FullName)))
                result.NeedsRestart.Add($"{Name(type)} is new in save files");

            // Pinned code was compiled against the startup copy of everything, so it never sees the new build's classes.
            foreach (TypeDefinition type in pinned.Keys)
            {
                var uses = new MemberUses();
                Walk(type, uses, method => !IsOnLoadCode(method));
                foreach (TypeDefinition stale in InModule(uses.Types, build).Where(t => !pinned.ContainsKey(t) && !IsCompilerMade(t) && t.Name != KeepAttribute))
                    result.Notes.Add($"{Name(type)} keeps using the startup version of {stale.Name}");
            }
        }

        static bool IsMod(TypeDefinition type) => type.Interfaces.Any(i => i.InterfaceType.FullName == kMod);

        static bool IsSavedSystem(TypeDefinition type) =>
            BaseChain(type).Any(t => t.FullName == kSystem)
            && BaseChain(type).SelectMany(t => t.Interfaces).Any(i => s_SaveInterfaces.Contains(i.InterfaceType.FullName));

        static string Name(TypeReference type) =>
            type.FullName.Substring(string.IsNullOrEmpty(type.Namespace) ? 0 : type.Namespace.Length + 1).Replace('/', '.');

        static bool IsCompilerMade(TypeReference type) => type.Name.StartsWith("<");

        static bool OnlyServesOnLoad(TypeDefinition type) => IsCompilerMade(type) && type.DeclaringType != null && IsMod(type.DeclaringType);

        static bool IsOnLoadCode(MethodDefinition method) =>
            OnlyServesOnLoad(method.DeclaringType)
            || IsMod(method.DeclaringType) && (method.Name == "OnLoad" || method.Name == "OnDispose" || TakesUpdateSystem(method));

        static bool TakesUpdateSystem(MethodDefinition method) => method.Parameters.Any(p => p.ParameterType.FullName == "Game.UpdateSystem");

        static string Key(MethodDefinition method)
        {
            string generic = method.HasGenericParameters ? "`" + method.GenericParameters.Count : "";
            return $"{method.Name}({string.Join(", ", method.Parameters.Select(p => p.ParameterType.Name))}){generic}";
        }

        /// <summary>A text per member, equal for two builds when the member is. "" is the type itself.</summary>
        static Dictionary<string, string> Describe(TypeDefinition type)
        {
            var members = new Dictionary<string, string>
            {
                [""] = $"{type.Attributes & ~TypeAttributes.BeforeFieldInit} : {type.BaseType?.FullName} "
                    + string.Join(",", type.Interfaces.Select(i => i.InterfaceType.FullName).OrderBy(n => n)),
            };
            foreach (FieldDefinition field in type.Fields)
                members[field.Name] = $"{field.Attributes} {field.FieldType.FullName} {(field.HasConstant ? field.Constant : null)}";
            foreach (MethodDefinition method in type.Methods)
            {
                var text = new StringBuilder().Append(method.Attributes).Append(' ').Append(method.ReturnType.FullName);
                if (method.HasBody)
                {
                    foreach (VariableDefinition variable in method.Body.Variables)
                        text.Append('|').Append(variable.VariableType.FullName);
                    var index = new Dictionary<Instruction, int>();
                    foreach (Instruction instruction in method.Body.Instructions)
                        index[instruction] = index.Count;
                    foreach (Instruction instruction in method.Body.Instructions)
                        text.Append('\n').Append(instruction.OpCode.Code).Append(' ').Append(Operand(instruction.Operand, index));
                    foreach (ExceptionHandler handler in method.Body.ExceptionHandlers)
                        text.Append('\n').Append(handler.HandlerType).Append(handler.CatchType?.FullName)
                            .Append(index[handler.TryStart]).Append('-').Append(index[handler.HandlerStart]);
                }
                members[Key(method)] = text.ToString();
            }
            return members;
        }

        static string Operand(object operand, Dictionary<Instruction, int> index)
        {
            switch (operand)
            {
                case Instruction target: return index[target].ToString();
                case Instruction[] targets: return string.Join(",", targets.Select(t => index[t]));
                case VariableDefinition variable: return "v" + variable.Index;
                case ParameterDefinition parameter: return "p" + parameter.Index;
                case MemberReference member: return member.FullName;
                default: return Convert.ToString(operand, System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        // --- What it schedules --------------------------------------------------------------------------------------

        static List<Scheduled> ReadSchedule(ModuleDefinition module)
        {
            var schedule = new List<Scheduled>();
            var seen = new HashSet<MethodDefinition>();
            void ReadMethod(MethodDefinition method)
            {
                if (method == null || !method.HasBody || !seen.Add(method))
                    return;
                foreach (Instruction instruction in method.Body.Instructions)
                {
                    if (instruction.Operand is GenericInstanceMethod call && call.DeclaringType.FullName == "Game.UpdateSystem")
                    {
                        bool hasPhase = call.ElementMethod.Parameters.Count == 1;
                        int? phase = hasPhase ? Constant(instruction.Previous) : -1;
                        if (phase == null)
                            throw new NotSupportedException($"{method.Name} calls {call.Name}<{call.GenericArguments[0].Name}> with a phase that isn't a constant");
                        TypeReference other = call.GenericArguments.Count > 1 ? call.GenericArguments[1] : null;
                        schedule.Add(new Scheduled
                        {
                            Method = call.Name,
                            System = ReflectionName(call.GenericArguments[0]),
                            Other = other == null ? null : ReflectionName(other),
                            OtherAssembly = other == null || InModule(other, module) != null ? null : other.Scope.Name,
                            Phase = phase.Value,
                        });
                    }
                    else if (instruction.Operand is MethodDefinition inner && TakesUpdateSystem(inner))
                        ReadMethod(inner);
                }
            }
            foreach (TypeDefinition type in module.GetTypes().Where(IsMod))
                ReadMethod(type.Methods.FirstOrDefault(m => m.Name == "OnLoad"));
            return schedule;
        }

        static int? Constant(Instruction instruction)
        {
            switch (instruction?.OpCode.Code)
            {
                case null: return null;
                case Code.Ldc_I4: return (int)instruction.Operand;
                case Code.Ldc_I4_S: return (sbyte)instruction.Operand;
                case Code.Ldc_I4_M1: return -1;
                default:
                    int n = instruction.OpCode.Code - Code.Ldc_I4_0;
                    return n >= 0 && n <= 8 ? n : (int?)null;
            }
        }

        // --- Visiting every reference in a type -----------------------------------------------------------------------

        abstract class Visitor
        {
            public abstract TypeReference Type(TypeReference type);
            public abstract MethodReference Method(MethodReference method);
            public abstract FieldReference Field(FieldReference field);
            public virtual void Attribute(CustomAttribute attribute) => attribute.Constructor = Method(attribute.Constructor);
        }

        /// <summary>Only notes what is used.</summary>
        sealed class MemberUses : Visitor
        {
            public readonly HashSet<MemberReference> Members = new HashSet<MemberReference>();
            public readonly HashSet<TypeReference> Types = new HashSet<TypeReference>();

            public override TypeReference Type(TypeReference type)
            {
                Types.UnionWith(Parts(type));
                return type;
            }

            public override MethodReference Method(MethodReference method)
            {
                Members.Add(method);
                Type(method.DeclaringType);
                if (method is GenericInstanceMethod generic)
                    foreach (TypeReference argument in generic.GenericArguments)
                        Type(argument);
                return method;
            }

            public override FieldReference Field(FieldReference field)
            {
                Members.Add(field);
                Type(field.DeclaringType);
                return field;
            }
        }

        /// <summary>Points references to pinned types at the startup assembly.</summary>
        sealed class Redirect : Visitor
        {
            readonly ModuleDefinition m_Module;
            readonly AssemblyNameReference m_Startup;
            readonly HashSet<TypeDefinition> m_Pinned;
            readonly string[] m_PinnedNames;
            readonly Dictionary<TypeDefinition, TypeReference> m_Outside = new Dictionary<TypeDefinition, TypeReference>();
            readonly Dictionary<MemberReference, MemberReference> m_Members = new Dictionary<MemberReference, MemberReference>();

            public Redirect(ModuleDefinition module, AssemblyNameReference startup, IEnumerable<TypeDefinition> pinned)
            {
                m_Module = module;
                m_Startup = startup;
                m_Pinned = new HashSet<TypeDefinition>(pinned);
                m_PinnedNames = m_Pinned.Select(ReflectionName).ToArray();
            }

            TypeReference Outside(TypeDefinition type)
            {
                if (m_Outside.TryGetValue(type, out TypeReference outside))
                    return outside;
                outside = new TypeReference(type.Namespace, type.Name, m_Module, m_Startup, type.IsValueType);
                m_Outside[type] = outside;
                if (type.DeclaringType != null)
                    outside.DeclaringType = Outside(type.DeclaringType);
                foreach (GenericParameter parameter in type.GenericParameters)
                    outside.GenericParameters.Add(new GenericParameter(parameter.Name, outside));
                return outside;
            }

            public override TypeReference Type(TypeReference type)
            {
                switch (type)
                {
                    case null:
                    case GenericParameter _:
                        return type;
                    case TypeDefinition definition:
                        return m_Pinned.Contains(definition) ? Outside(definition) : type;
                    case GenericInstanceType generic:
                        var instance = new GenericInstanceType(Type(generic.ElementType));
                        foreach (TypeReference argument in generic.GenericArguments)
                            instance.GenericArguments.Add(Type(argument));
                        return instance;
                    case ArrayType array:
                        var copy = new ArrayType(Type(array.ElementType));
                        copy.Dimensions.Clear();
                        foreach (ArrayDimension dimension in array.Dimensions)
                            copy.Dimensions.Add(dimension);
                        return copy;
                    case ByReferenceType reference:
                        return new ByReferenceType(Type(reference.ElementType));
                    case PointerType pointer:
                        return new PointerType(Type(pointer.ElementType));
                    case PinnedType local:
                        return new PinnedType(Type(local.ElementType));
                    case SentinelType sentinel:
                        return new SentinelType(Type(sentinel.ElementType));
                    case RequiredModifierType required:
                        return new RequiredModifierType(Type(required.ModifierType), Type(required.ElementType));
                    case OptionalModifierType optional:
                        return new OptionalModifierType(Type(optional.ModifierType), Type(optional.ElementType));
                    case FunctionPointerType function:
                        function.ReturnType = Type(function.ReturnType);
                        foreach (ParameterDefinition parameter in function.Parameters)
                            parameter.ParameterType = Type(parameter.ParameterType);
                        return function;
                    default:
                        return type; // already in another assembly
                }
            }

            public override MethodReference Method(MethodReference method)
            {
                if (method is GenericInstanceMethod generic)
                {
                    var instance = new GenericInstanceMethod(Method(generic.ElementMethod));
                    foreach (TypeReference argument in generic.GenericArguments)
                        instance.GenericArguments.Add(Type(argument));
                    return instance;
                }
                if (m_Members.TryGetValue(method, out MemberReference known))
                    return (MethodReference)known;
                MethodReference result = method;
                if (method is MethodDefinition definition)
                {
                    if (m_Pinned.Contains(definition.DeclaringType))
                    {
                        result = new MethodReference(method.Name, Type(method.ReturnType), Outside(definition.DeclaringType))
                        {
                            HasThis = method.HasThis,
                            ExplicitThis = method.ExplicitThis,
                            CallingConvention = method.CallingConvention,
                        };
                        foreach (ParameterDefinition parameter in method.Parameters)
                            result.Parameters.Add(new ParameterDefinition(Type(parameter.ParameterType)));
                        foreach (GenericParameter parameter in method.GenericParameters)
                            result.GenericParameters.Add(new GenericParameter(parameter.Name, result));
                    }
                }
                else
                {
                    method.DeclaringType = Type(method.DeclaringType);
                    method.ReturnType = Type(method.ReturnType);
                    foreach (ParameterDefinition parameter in method.Parameters)
                        parameter.ParameterType = Type(parameter.ParameterType);
                }
                m_Members[method] = result;
                return result;
            }

            public override FieldReference Field(FieldReference field)
            {
                if (m_Members.TryGetValue(field, out MemberReference known))
                    return (FieldReference)known;
                FieldReference result = field;
                if (field is FieldDefinition definition)
                {
                    if (m_Pinned.Contains(definition.DeclaringType))
                        result = new FieldReference(field.Name, Type(field.FieldType), Outside(definition.DeclaringType));
                }
                else
                {
                    field.DeclaringType = Type(field.DeclaringType);
                    field.FieldType = Type(field.FieldType);
                }
                m_Members[field] = result;
                return result;
            }

            public override void Attribute(CustomAttribute attribute)
            {
                base.Attribute(attribute);
                // Attributes store typeof(X) as text. Reading one needs its enum types resolved, so only do it when a
                // pinned type's name is in there; otherwise the attribute is written back as it was.
                string blob = Encoding.UTF8.GetString(attribute.GetBlob());
                if (!m_PinnedNames.Any(blob.Contains))
                    return;
                for (int i = 0; i < attribute.ConstructorArguments.Count; i++)
                    attribute.ConstructorArguments[i] = Argument(attribute.ConstructorArguments[i]);
                for (int i = 0; i < attribute.Properties.Count; i++)
                    attribute.Properties[i] = new CustomAttributeNamedArgument(attribute.Properties[i].Name, Argument(attribute.Properties[i].Argument));
                for (int i = 0; i < attribute.Fields.Count; i++)
                    attribute.Fields[i] = new CustomAttributeNamedArgument(attribute.Fields[i].Name, Argument(attribute.Fields[i].Argument));
            }

            CustomAttributeArgument Argument(CustomAttributeArgument argument)
            {
                object value = argument.Value;
                if (value is TypeReference type)
                    value = Type(type);
                else if (value is CustomAttributeArgument[] items)
                    value = items.Select(Argument).ToArray();
                else if (value is CustomAttributeArgument boxed)
                    value = Argument(boxed);
                return new CustomAttributeArgument(Type(argument.Type), value);
            }
        }

        static void Attributes(IEnumerable<CustomAttribute> attributes, Visitor visitor)
        {
            foreach (CustomAttribute attribute in attributes)
                visitor.Attribute(attribute);
        }

        static void Generics(IGenericParameterProvider provider, Visitor visitor)
        {
            foreach (GenericParameter parameter in provider.GenericParameters)
            {
                Attributes(parameter.CustomAttributes, visitor);
                foreach (GenericParameterConstraint constraint in parameter.Constraints)
                    constraint.ConstraintType = visitor.Type(constraint.ConstraintType);
            }
        }

        static void Walk(TypeDefinition type, Visitor visitor, Func<MethodDefinition, bool> wanted = null)
        {
            type.BaseType = visitor.Type(type.BaseType);
            Attributes(type.CustomAttributes, visitor);
            Generics(type, visitor);
            foreach (InterfaceImplementation implemented in type.Interfaces)
                implemented.InterfaceType = visitor.Type(implemented.InterfaceType);
            foreach (FieldDefinition field in type.Fields)
            {
                field.FieldType = visitor.Type(field.FieldType);
                Attributes(field.CustomAttributes, visitor);
            }
            foreach (PropertyDefinition property in type.Properties)
            {
                property.PropertyType = visitor.Type(property.PropertyType);
                Attributes(property.CustomAttributes, visitor);
            }
            foreach (EventDefinition e in type.Events)
            {
                e.EventType = visitor.Type(e.EventType);
                Attributes(e.CustomAttributes, visitor);
            }
            foreach (MethodDefinition method in type.Methods)
                if (wanted == null || wanted(method))
                    Walk(method, visitor);
        }

        static void Walk(MethodDefinition method, Visitor visitor)
        {
            method.ReturnType = visitor.Type(method.ReturnType);
            Attributes(method.CustomAttributes, visitor);
            Attributes(method.MethodReturnType.CustomAttributes, visitor);
            Generics(method, visitor);
            foreach (ParameterDefinition parameter in method.Parameters)
            {
                parameter.ParameterType = visitor.Type(parameter.ParameterType);
                Attributes(parameter.CustomAttributes, visitor);
            }
            for (int i = 0; i < method.Overrides.Count; i++)
                method.Overrides[i] = visitor.Method(method.Overrides[i]);
            if (!method.HasBody)
                return;
            foreach (VariableDefinition variable in method.Body.Variables)
                variable.VariableType = visitor.Type(variable.VariableType);
            foreach (ExceptionHandler handler in method.Body.ExceptionHandlers)
                handler.CatchType = visitor.Type(handler.CatchType);
            foreach (Instruction instruction in method.Body.Instructions)
            {
                switch (instruction.Operand)
                {
                    case TypeReference type:
                        instruction.Operand = visitor.Type(type);
                        break;
                    case MethodReference called:
                        instruction.Operand = visitor.Method(called);
                        break;
                    case FieldReference field:
                        instruction.Operand = visitor.Field(field);
                        break;
                    case CallSite site:
                        site.ReturnType = visitor.Type(site.ReturnType);
                        foreach (ParameterDefinition parameter in site.Parameters)
                            parameter.ParameterType = visitor.Type(parameter.ParameterType);
                        break;
                }
            }
            if (method.DebugInformation?.Scope != null)
                Walk(method.DebugInformation.Scope, visitor);
        }

        static void Walk(ScopeDebugInformation scope, Visitor visitor)
        {
            foreach (ConstantDebugInformation constant in scope.Constants)
                constant.ConstantType = visitor.Type(constant.ConstantType);
            for (ImportDebugInformation import = scope.Import; import != null; import = import.Parent)
                foreach (ImportTarget target in import.Targets)
                    if (target.Type != null)
                        target.Type = visitor.Type(target.Type);
            foreach (ScopeDebugInformation inner in scope.Scopes)
                Walk(inner, visitor);
        }

        // --- Private members across the two assemblies ------------------------------------------------------------------

        /// <summary>
        /// What C# writes for AllowUnsafeBlocks. Mono then skips its visibility checks for the assembly, so new code can
        /// still use internal members of the pinned types, and private ones where both were in the same class.
        /// </summary>
        static void SkipAccessChecks(AssemblyDefinition build)
        {
            ModuleDefinition module = build.MainModule;
            IMetadataScope corlib = module.TypeSystem.CoreLibrary;
            if (!module.CustomAttributes.Any(a => a.AttributeType.Name == "UnverifiableCodeAttribute"))
            {
                var unverifiable = new TypeReference("System.Security", "UnverifiableCodeAttribute", module, corlib);
                module.CustomAttributes.Add(new CustomAttribute(new MethodReference(".ctor", module.TypeSystem.Void, unverifiable) { HasThis = true }));
            }
            if (build.SecurityDeclarations.Any(d => d.Action == SecurityAction.RequestMinimum))
                return;
            var permission = new SecurityAttribute(new TypeReference("System.Security.Permissions", "SecurityPermissionAttribute", module, corlib));
            permission.Properties.Add(new CustomAttributeNamedArgument("SkipVerification", new CustomAttributeArgument(module.TypeSystem.Boolean, true)));
            var declaration = new SecurityDeclaration(SecurityAction.RequestMinimum);
            declaration.SecurityAttributes.Add(permission);
            build.SecurityDeclarations.Add(declaration);
        }
    }
}
