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
    /// Prepares a new build of an ordinary mod for running next to the copy the game loaded at startup: the mod's own DLL,
    /// together with the other DLLs it brings along that changed.
    /// Some types must stay the ones from startup ("pinned"): component types (entities hold their data by type), the
    /// settings, and the IMod itself. They are taken out of the new build, and everything in it that used them is pointed at
    /// the startup copy. The rest of the build is new code. No game state is touched here.
    /// ModSplitter.Pins.cs decides what stays, and ModSplitter.Generated.cs is about code that the mod's author didn't write.
    /// </summary>
    static partial class ModSplitter
    {
        public const string KeepAttribute = "KeepOnReloadAttribute";
        const string kMod = "Game.Modding.IMod";
        const string kSystem = "Unity.Entities.ComponentSystemBase";

        static readonly string[] s_SaveInterfaces =
        {
            "Colossal.Serialization.Entities.ISerializable",
            "Colossal.Serialization.Entities.IDefaultSerializable",
            "Colossal.Serialization.Entities.IJobSerializable",
        };

        /// <summary>One DLL of a mod. ModDlls collects them.</summary>
        public sealed class Dll
        {
            /// <summary>The assembly's name, e.g. MyMod.Rules.</summary>
            public string Name;
            /// <summary>The new build, or the startup copy if there is no new one.</summary>
            public byte[] Image;
            /// <summary>The .pdb that belongs to it, or null.</summary>
            public byte[] Symbols;
            /// <summary>What the game loaded at startup; null if the mod had no such DLL then.</summary>
            public byte[] StartupImage;
            /// <summary>False if the startup copy goes on running, because nothing changed for it.</summary>
            public bool IsReplaced;
        }

        /// <summary>The new code of one DLL, ready to load.</summary>
        public sealed class HotDll
        {
            public string Name;
            /// <summary>What it is loaded as, e.g. MyMod.Rules.hot3.</summary>
            public string HotName;
            /// <summary>Null if the build can't be swapped in.</summary>
            public byte[] Image;
            public byte[] Symbols;
            /// <summary>Reflection name of each of its types that stays the startup copy, with the reason.</summary>
            public readonly Dictionary<string, string> Pinned = new Dictionary<string, string>();
        }

        /// <summary>One updateSystem.UpdateAt/UpdateBefore/UpdateAfter call in the mod's OnLoad.</summary>
        public sealed class Scheduled
        {
            public string Method;
            /// <summary>The system's DLL, without ".dll", and its reflection name.</summary>
            public (string Dll, string Name) System;
            /// <summary>The second type argument, if there is one.</summary>
            public (string Dll, string Name)? Other;
            public int Phase;
        }

        public sealed class Result
        {
            /// <summary>The DLLs that are replaced, each after the ones it uses.</summary>
            public readonly List<HotDll> Dlls = new List<HotDll>();
            /// <summary>Why this build can't be swapped in. Empty if it can.</summary>
            public readonly List<string> NeedsRestart = new List<string>();
            /// <summary>Things that the author should know about.</summary>
            public readonly List<string> Notes = new List<string>();
            public List<Scheduled> Schedule = new List<Scheduled>();
        }

        /// <param name="dlls">The DLLs of the mod, each after the ones it uses, so the one with the IMod is last.</param>
        /// <param name="suffix">Tells this build's assemblies from the ones before it, e.g. ".hot3".</param>
        /// <param name="gameLibraries">The folder with the game's DLLs, to look up base types.</param>
        public static Result Split(IReadOnlyList<Dll> dlls, string suffix, string gameLibraries)
        {
            var result = new Result();
            string mod = dlls[dlls.Count - 1].Name;
            using (var game = new DefaultAssemblyResolver())
            using (var unchanged = new Side(game))
            using (var startup = new Side(unchanged))
            using (var build = new Side(unchanged))
            {
                game.AddSearchDirectory(gameLibraries);
                foreach (Dll dll in dlls)
                {
                    if (!dll.IsReplaced)
                    {
                        unchanged.Read(dll.Name, dll.Image);
                        continue;
                    }
                    if (dll.StartupImage != null)
                        startup.Read(dll.Name, dll.StartupImage);
                    build.Read(dll.Name, dll.Image, dll.Symbols, result.Notes);
                }

                Dictionary<TypeDefinition, MemberUses> uses = build.Types.ToDictionary(t => t, t => UsesOf(t));
                CheckThatTheyFit(uses, build, dlls);
                var pins = new Pins(build, uses);
                result.Schedule = ReadSchedule(build, mod);
                Compare(startup, build, mod, pins, result);
                foreach (Dll dll in dlls.Where(d => d.IsReplaced))
                {
                    var hot = new HotDll { Name = dll.Name, HotName = dll.Name + suffix };
                    foreach (var entry in pins.All.Where(p => build.DllOf(p.Key) == dll.Name))
                        hot.Pinned[ReflectionName(entry.Key)] = entry.Value;
                    result.Dlls.Add(hot);
                }
                if (result.NeedsRestart.Count > 0)
                    return result;
                foreach (HotDll hot in result.Dlls)
                    PointAtTheRightCopy(build[hot.Name], new Redirect(build[hot.Name].MainModule, startup, build, pins, suffix), pins);
                // From here on, a name means the startup copy, and only the name with the suffix the new build.
                build.RenameAll(startup, suffix);
                foreach (HotDll hot in result.Dlls)
                    TakeOutPinned(hot, build, pins);
            }
            return result;
        }

        /// <summary>The systems that the startup copy's OnLoad schedules, for starting it again.</summary>
        public static List<Scheduled> ScheduleOf(string mod, IEnumerable<KeyValuePair<string, byte[]>> startupImages)
        {
            using (var game = new DefaultAssemblyResolver())
            using (var startup = new Side(game))
            {
                foreach (var dll in startupImages)
                    startup.Read(dll.Key, dll.Value);
                return ReadSchedule(startup, mod);
            }
        }

        /// <summary>One copy of the DLLs that belong together, the new build or the startup copy, with their types.</summary>
        sealed class Side : IAssemblyResolver
        {
            IAssemblyResolver m_Others;
            string m_Suffix = "";
            readonly Dictionary<string, AssemblyDefinition> m_Dlls = new Dictionary<string, AssemblyDefinition>();
            readonly Dictionary<ModuleDefinition, string> m_Names = new Dictionary<ModuleDefinition, string>();
            readonly Dictionary<(string Dll, string Name), TypeDefinition> m_Types = new Dictionary<(string, string), TypeDefinition>();

            /// <param name="others">Finds the DLLs that aren't in here.</param>
            public Side(IAssemblyResolver others) => m_Others = others;

            public IEnumerable<TypeDefinition> Types => m_Types.Values;

            public AssemblyDefinition this[string dll] => m_Dlls[dll];

            public void Read(string name, byte[] image, byte[] symbols = null, List<string> notes = null)
            {
                AssemblyDefinition assembly;
                try { assembly = Open(image, symbols); }
                catch (Exception e) when (symbols != null && (e is SymbolsNotMatchingException || e is SymbolsNotFoundException || e is BadImageFormatException))
                {
                    // A .pdb left over from another build must not stop a reload.
                    notes?.Add($"no line numbers for {name}: its .pdb can't be used ({e.Message})");
                    assembly = Open(image, null);
                }
                m_Dlls[name] = assembly;
                m_Names[assembly.MainModule] = name;
                bool isGenerated = assembly.MainModule.GetTypeReferences().Any(t => t.FullName.StartsWith(kPatched));
                foreach (TypeDefinition type in assembly.MainModule.GetTypes())
                {
                    m_Types[(name, type.FullName)] = type;
                    if (isGenerated)
                        PutGeneratedCodeInPlace(type);
                }
            }

            AssemblyDefinition Open(byte[] image, byte[] symbols)
            {
                var parameters = new ReaderParameters(ReadingMode.Deferred) { AssemblyResolver = this };
                if (symbols != null)
                {
                    parameters.ReadSymbols = true;
                    parameters.SymbolReaderProvider = new PortablePdbReaderProvider();
                    parameters.SymbolStream = new MemoryStream(symbols);
                }
                return AssemblyDefinition.ReadAssembly(new MemoryStream(image), parameters);
            }

            /// <summary>The name the type's DLL was read under, also after it was renamed.</summary>
            public string DllOf(TypeDefinition type) => m_Names[type.Module];

            public TypeDefinition Find(string dll, string fullName) => m_Types.TryGetValue((dll, fullName), out TypeDefinition type) ? type : null;

            /// <summary>The type that a reference means, or that an array or generic type is made from. Null if it isn't in here.</summary>
            public TypeDefinition Find(TypeReference type)
            {
                type = type?.GetElementType();
                switch (type)
                {
                    case null:
                    case GenericParameter _:
                    case TypeSpecification _:
                        return null;
                    case TypeDefinition definition:
                        return m_Names.ContainsKey(definition.Module) ? definition : null;
                    default: // Unity's build step refers to the types of a DLL itself as if they were elsewhere, in its module
                        return Find(type.Scope is ModuleDefinition module && m_Names.TryGetValue(module, out string dll) ? dll : type.Scope?.Name, type.FullName);
                }
            }

            public IEnumerable<TypeDefinition> Find(IEnumerable<TypeReference> types) => types.Select(Find).Where(t => t != null).Distinct();

            public AssemblyDefinition Resolve(AssemblyNameReference name) =>
                name.Name.EndsWith(m_Suffix) && m_Dlls.TryGetValue(name.Name.Substring(0, name.Name.Length - m_Suffix.Length), out AssemblyDefinition dll)
                    ? dll : m_Others.Resolve(name);

            /// <param name="others">Has the DLLs that go by the old names now.</param>
            public void RenameAll(IAssemblyResolver others, string suffix)
            {
                (m_Others, m_Suffix) = (others, suffix);
                foreach (AssemblyDefinition dll in m_Dlls.Values)
                    dll.Name.Name += suffix;
            }

            public AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters) => Resolve(name);

            public void Dispose()
            {
                foreach (AssemblyDefinition dll in m_Dlls.Values)
                    dll.Dispose();
            }
        }

        /// <summary>
        /// Refuses DLLs from different builds, where one uses something that the other doesn't have. Without this it would
        /// only fail later, when that code first runs.
        /// </summary>
        static void CheckThatTheyFit(Dictionary<TypeDefinition, MemberUses> uses, Side build, IReadOnlyList<Dll> dlls)
        {
            var seen = new HashSet<MemberReference>();
            foreach (var entry in uses)
            {
                foreach (MemberReference used in entry.Value.Members.Concat(entry.Value.Types).Where(seen.Add))
                {
                    TypeReference owner = used as TypeReference ?? used.DeclaringType;
                    if (owner is TypeSpecification && !(owner is GenericInstanceType))
                        continue; // an array's own methods, for example
                    owner = owner.GetElementType();
                    if (owner is TypeDefinition || owner is GenericParameter || !(dlls.FirstOrDefault(d => d.Name == owner.Scope?.Name) is Dll dll))
                        continue;
                    bool exists;
                    try { exists = used is MethodReference method ? method.Resolve() != null : used is FieldReference field ? field.Resolve() != null : owner.Resolve() != null; }
                    catch (AssemblyResolutionException) { continue; } // inherited from a DLL that isn't here, so there is no telling
                    if (!exists)
                        throw new InvalidOperationException($"{build.DllOf(entry.Key)}.dll uses {Name(owner)}{(used is TypeReference ? "" : "." + used.Name)}, "
                            + $"which the {dll.Name}.dll {(dll.IsReplaced ? "next to it" : "from startup")} doesn't have. Both have to come from the same build");
                }
            }
        }

        static string ReflectionName(TypeReference type) => type.FullName.Replace('/', '+');

        static bool IsSystem(TypeDefinition type) => BaseChain(type).Any(t => t.FullName == kSystem);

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

        // --- What changed in the types that stay ------------------------------------------------------------------------

        static void Compare(Side startup, Side build, string mod, Pins pins, Result result)
        {
            string In(TypeDefinition type) => build.DllOf(type) == mod ? "" : $" in {build.DllOf(type)}.dll";
            void NeedsRestart(string reason)
            {
                if (!result.NeedsRestart.Contains(reason))
                    result.NeedsRestart.Add(reason);
            }
            var inside = new List<TypeDefinition>(); // types with a change only in what was generated for them, as far as is known
            void Differs(TypeDefinition type, string member, string how)
            {
                TypeDefinition author = WrittenBy(type);
                if ((author != type || IsGenerated(member)) && pins.Contains(author))
                    inside.Add(author);
                else
                    NeedsRestart($"{AsWritten(type, member)} {how}{In(type)}, and {pins.Why(type)}");
            }
            var elsewhere = new Dictionary<(string, string), TypeDefinition>(); // generated ones, whose name depends on their place
            foreach (TypeDefinition type in startup.Types.Where(t => s_Place.IsMatch(t.FullName)))
                elsewhere[(startup.DllOf(type), s_Place.Replace(type.FullName, ""))] = type;

            foreach (TypeDefinition type in pins.All.Select(p => p.Key))
            {
                bool onLoadHelper = OnlyServesOnLoad(type);
                TypeDefinition old = startup.Find(build.DllOf(type), type.FullName);
                if (old == null && !elsewhere.TryGetValue((build.DllOf(type), s_Place.Replace(type.FullName, "")), out old))
                {
                    // A new lambda in a method gets a new compiler-made class; it is reported with the method itself.
                    if (!onLoadHelper && !(IsCompilerMade(type) && type.DeclaringType != null))
                        Differs(type, "", "is new");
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
                    if (onLoad.Contains(member) || onLoadHelper)
                        result.Notes.Add($"{AsWritten(type, member)} changed; the systems it schedules are applied, anything else in it needs a restart");
                    else
                        Differs(type, member, a == null ? "is new" : b == null ? "is gone" : "changed");
                }
            }
            foreach (TypeDefinition type in inside.Where(t => !result.NeedsRestart.Any(r => r.StartsWith(Name(t) + "."))))
                NeedsRestart($"{Name(type)} changed{In(type)}, and {pins.Why(type)}");

            foreach (TypeDefinition type in build.Types.Where(t => !pins.Contains(t) && IsSavedSystem(t)))
                if (!(startup.Find(build.DllOf(type), type.FullName) is TypeDefinition old && IsSavedSystem(old)))
                    NeedsRestart($"{Name(type)} is new in save files");

            // Pinned code was compiled against the startup copy of everything, so it never sees the new build's classes.
            bool Changed(TypeDefinition type) => !(startup.Find(build.DllOf(type), type.FullName) is TypeDefinition old)
                || !Describe(old).OrderBy(m => m.Key).SequenceEqual(Describe(type).OrderBy(m => m.Key));
            foreach (TypeDefinition type in pins.All.Select(p => p.Key))
                foreach (TypeDefinition stale in build.Find(UsesOf(type, method => !IsOnLoadCode(method)).Types))
                    if (!pins.Contains(stale) && !IsCompilerMade(stale) && Changed(stale))
                        result.Notes.Add($"{Name(type)} keeps using the startup version of {stale.Name}");

            if (result.NeedsRestart.Count > 0 && IsOptimized(startup[mod]) != IsOptimized(build[mod]))
                result.NeedsRestart.Add($"or it only looks that way, because the game started with a {(IsOptimized(build[mod]) ? "Debug" : "Release")} build of the mod and this isn't one");
        }

        static bool IsOptimized(AssemblyDefinition dll) =>
            !dll.CustomAttributes.Any(a => a.AttributeType.Name == "DebuggableAttribute" && a.GetBlob().Skip(2).Take(4).ToArray() is byte[] modes && modes.Length == 4
                && (BitConverter.ToInt32(modes, 0) & (int)System.Diagnostics.DebuggableAttribute.DebuggingModes.DisableOptimizations) != 0);

        static bool IsMod(TypeDefinition type) => type.Interfaces.Any(i => i.InterfaceType.FullName == kMod);

        static bool IsSavedSystem(TypeDefinition type) =>
            IsSystem(type) && BaseChain(type).SelectMany(t => t.Interfaces).Any(i => s_SaveInterfaces.Contains(i.InterfaceType.FullName));

        static string Name(TypeReference type) =>
            type.FullName.Substring(string.IsNullOrEmpty(type.Namespace) ? 0 : type.Namespace.Length + 1).Replace('/', '.');

        static bool IsCompilerMade(TypeReference type) => type.Name.StartsWith("<");

        static bool OnlyServesOnLoad(TypeDefinition type) => IsCompilerMade(type) && type.DeclaringType != null && IsMod(type.DeclaringType);

        static bool IsOnLoadCode(MethodDefinition method) =>
            OnlyServesOnLoad(method.DeclaringType)
            || IsMod(method.DeclaringType) && (method.Name == "OnLoad" || method.Name == "OnDispose" || TakesUpdateSystem(method));

        static bool TakesUpdateSystem(MethodReference method) => method.Parameters.Any(p => p.ParameterType.FullName == "Game.UpdateSystem");

        static string Key(MethodDefinition method)
        {
            string generic = method.HasGenericParameters ? "`" + method.GenericParameters.Count : "";
            return $"{method.Name}({string.Join(", ", method.Parameters.Select(p => p.ParameterType.Name))}){generic}";
        }

        /// <summary>
        /// A member by the name its author knows: a property for its accessors and its hidden field, and the method around a
        /// lambda, iterator or async method for what the compiler made of it. The member is one of Describe's keys.
        /// </summary>
        static string AsWritten(TypeDefinition type, string member)
        {
            string Inside(string name) => name.StartsWith("<") && name.IndexOf('>') > 1 ? name.Substring(1, name.IndexOf('>') - 1) : null;

            for (; IsCompilerMade(type) && type.DeclaringType != null; type = type.DeclaringType)
                member = Inside(type.Name) ?? Inside(member) ?? "";
            member = Inside(member) ?? member;
            if (member.Length == 0)
                return Name(type);
            if (member.StartsWith(".ctor("))
                return $"{Name(type)}'s constructor";
            if (member.StartsWith(".cctor("))
                return $"{Name(type)}'s static data";
            foreach (string accessor in new[] { "get_", "set_", "add_", "remove_" })
                if (member.StartsWith(accessor) && member.IndexOf('(') > 0)
                    member = member.Substring(accessor.Length, member.IndexOf('(') - accessor.Length);
            return $"{Name(type)}.{member}";
        }

        /// <summary>A text per member, equal for two builds when the member is. "" is the type itself.</summary>
        static Dictionary<string, string> Describe(TypeDefinition type)
        {
            var members = new Dictionary<string, string>();
            void Add(string member, string text) => members[s_Place.Replace(member, "")] = s_Place.Replace(text, "");
            Add("", $"{type.Attributes & ~TypeAttributes.BeforeFieldInit} : {type.BaseType?.FullName} "
                + string.Join(",", type.Interfaces.Select(i => i.InterfaceType.FullName).OrderBy(n => n)));
            foreach (FieldDefinition field in type.Fields)
                Add(field.Name, $"{field.Attributes} {field.FieldType.FullName} {(field.HasConstant ? field.Constant : null)}");
            foreach (MethodDefinition method in type.Methods.Where(m => !IsForBurst(m)))
                Add(Key(method), Describe(method));
            return members;
        }

        static string Describe(MethodDefinition method)
        {
            var text = new StringBuilder().Append(method.Attributes).Append(' ').Append(method.ReturnType.FullName);
            if (method.HasBody)
            {
                MethodBody body = CompiledBody(method);
                foreach (VariableDefinition variable in body.Variables)
                    text.Append('|').Append(variable.VariableType.FullName);
                var index = new Dictionary<Instruction, int>();
                foreach (Instruction instruction in body.Instructions)
                    index[instruction] = index.Count;
                foreach (Instruction instruction in body.Instructions)
                    text.Append('\n').Append(instruction.OpCode.Code).Append(' ').Append(Operand(instruction.Operand, index));
                foreach (ExceptionHandler handler in body.ExceptionHandlers)
                    text.Append('\n').Append(handler.HandlerType).Append(handler.CatchType?.FullName)
                        .Append(index[handler.TryStart]).Append('-').Append(index[handler.HandlerStart]);
            }
            return text.ToString();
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

        static List<Scheduled> ReadSchedule(Side side, string mod)
        {
            var schedule = new List<Scheduled>();
            var seen = new HashSet<MethodDefinition>();
            (string, string) Id(TypeReference type) =>
                (side.Find(type) is TypeDefinition own ? side.DllOf(own) : type.GetElementType().Scope.Name, ReflectionName(type));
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
                        schedule.Add(new Scheduled
                        {
                            Method = call.Name,
                            System = Id(call.GenericArguments[0]),
                            Other = call.GenericArguments.Count > 1 ? Id(call.GenericArguments[1]) : ((string, string)?)null,
                            Phase = phase.Value,
                        });
                    }
                    else if (instruction.Operand is MethodReference inner && TakesUpdateSystem(inner) && side.Find(inner.DeclaringType) != null)
                        ReadMethod(inner.Resolve());
                }
            }
            foreach (TypeDefinition type in side.Types.Where(t => side.DllOf(t) == mod && IsMod(t)))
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

        // --- Taking out what stays --------------------------------------------------------------------------------------

        static void PointAtTheRightCopy(AssemblyDefinition assembly, Redirect redirect, Pins pins)
        {
            foreach (TypeDefinition type in assembly.MainModule.GetTypes().Where(t => !pins.Contains(t)).ToList())
                Walk(type, redirect);
            Attributes(assembly.CustomAttributes, redirect);
            Attributes(assembly.MainModule.CustomAttributes, redirect);
        }

        static void TakeOutPinned(HotDll hot, Side build, Pins pins)
        {
            AssemblyDefinition assembly = build[hot.Name];
            ModuleDefinition module = assembly.MainModule;
            foreach (TypeDefinition type in module.GetTypes().Where(pins.Contains).ToList())
            {
                if (type.DeclaringType == null)
                    module.Types.Remove(type);
                else if (!pins.Contains(type.DeclaringType))
                    type.DeclaringType.NestedTypes.Remove(type);
            }
            SkipAccessChecks(assembly);

            module.Name = hot.HotName + ".dll";
            using (var output = new MemoryStream())
            using (var symbolOutput = new MemoryStream())
            {
                var writer = new WriterParameters();
                if (module.HasSymbols)
                {
                    writer.WriteSymbols = true;
                    writer.SymbolWriterProvider = new PortablePdbWriterProvider();
                    writer.SymbolStream = symbolOutput;
                }
                assembly.Write(output, writer);
                hot.Image = output.ToArray();
                hot.Symbols = writer.WriteSymbols ? symbolOutput.ToArray() : null;
            }
        }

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

        static MemberUses UsesOf(TypeDefinition type, Func<MethodDefinition, bool> wanted = null)
        {
            var uses = new MemberUses();
            Walk(type, uses, wanted);
            return uses;
        }

        /// <summary>
        /// Points one DLL's references at the right copy of every type: at the startup copy for pinned ones, and at the new
        /// build for the others, also where they are in another DLL.
        /// </summary>
        sealed class Redirect : Visitor
        {
            readonly ModuleDefinition m_Module;
            readonly Side m_Startup;
            readonly Side m_Build;
            readonly Pins m_Pins;
            readonly string m_Suffix;
            readonly string[] m_NamesInText;
            readonly Dictionary<(TypeDefinition, bool), TypeReference> m_Outside = new Dictionary<(TypeDefinition, bool), TypeReference>();
            readonly Dictionary<MemberReference, MemberReference> m_Members = new Dictionary<MemberReference, MemberReference>();

            public Redirect(ModuleDefinition module, Side startup, Side build, Pins pins, string suffix)
            {
                m_Module = module;
                m_Startup = startup;
                m_Build = build;
                m_Pins = pins;
                m_Suffix = suffix;
                // How the text in an attribute names a type that moves: one of this DLL by its name, others with their DLL.
                m_NamesInText = pins.All.Select(p => p.Key).Where(t => t.Module == module).Select(ReflectionName)
                    .Concat(build.Types.Where(t => t.Module != module).Select(t => ", " + build.DllOf(t)).Distinct()).ToArray();
            }

            TypeReference Place(TypeDefinition type) =>
                m_Pins.Contains(type) ? Outside(type, true) : type.Module == m_Module ? type : Outside(type, false);

            /// <summary>The type as code in another assembly names it: in the startup copy of its DLL, or in the new build.</summary>
            TypeReference Outside(TypeDefinition type, bool startup)
            {
                if (m_Outside.TryGetValue((type, startup), out TypeReference outside))
                    return outside;
                outside = new TypeReference(type.Namespace, type.Name, m_Module, Assembly(m_Build.DllOf(type), startup), type.IsValueType);
                m_Outside[(type, startup)] = outside;
                if (type.DeclaringType != null)
                    outside.DeclaringType = Outside(type.DeclaringType, startup);
                foreach (GenericParameter parameter in type.GenericParameters)
                    outside.GenericParameters.Add(new GenericParameter(parameter.Name, outside));
                return outside;
            }

            AssemblyNameReference Assembly(string dll, bool startup)
            {
                string name = startup ? dll : dll + m_Suffix;
                Version version = (startup ? m_Startup : m_Build)[dll].Name.Version;
                AssemblyNameReference reference = m_Module.AssemblyReferences.FirstOrDefault(r => r.Name == name && r.Version == version);
                if (reference == null)
                    m_Module.AssemblyReferences.Add(reference = new AssemblyNameReference(name, version));
                return reference;
            }

            public override TypeReference Type(TypeReference type)
            {
                switch (type)
                {
                    case null:
                    case GenericParameter _:
                        return type;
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
                        return m_Build.Find(type) is TypeDefinition own ? Place(own) : type;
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
                    if (m_Pins.Contains(definition.DeclaringType))
                    {
                        result = new MethodReference(method.Name, Type(method.ReturnType), Outside(definition.DeclaringType, true))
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
                    if (m_Pins.Contains(definition.DeclaringType))
                        result = new FieldReference(field.Name, Type(field.FieldType), Outside(definition.DeclaringType, true));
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
                // Attributes store typeof(X) as text. Reading one needs its enum types resolved, so only do it when the name
                // of a type that moves is in there; otherwise the attribute is written back as it was.
                string blob = Encoding.UTF8.GetString(attribute.GetBlob());
                if (!m_NamesInText.Any(blob.Contains))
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

        // --- Visiting every reference in a type -----------------------------------------------------------------------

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
