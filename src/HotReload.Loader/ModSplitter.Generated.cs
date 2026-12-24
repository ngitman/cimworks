// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Colossal.Mono.Cecil;
using Colossal.Mono.Cecil.Cil;

namespace HotReload
{
    // Code in a mod that its author didn't write. Unity's source generators add some while it is compiled. A normal build then
    // ends with a step of the toolchain that changes the DLL once more; the copy that the game loaded went through it. Hot
    // builds are made without that step, because it takes longer than the rest of the build.
    static partial class ModSplitter
    {
        const string kPatched = "Unity.Entities.DOTSCompilerPatched";
        const string kManaged = "$BurstManaged";

        /// <summary>A number that the generators work out from where the code is in its file.</summary>
        static readonly Regex s_Place = new Regex(@"(?<=(__query|IFE)_)\d+(?=_)");

        /// <summary>
        /// Does the part of the toolchain's step that the code can't run without. A generator can't change a method that uses
        /// SystemAPI, IJobEntity or Entities.ForEach. It writes a second one, with an attribute that names the first, and the
        /// step moves the code from there into the method it is for.
        /// </summary>
        static void PutGeneratedCodeInPlace(TypeDefinition type)
        {
            string Target(ICustomAttributeProvider member) =>
                member.CustomAttributes.FirstOrDefault(a => a.AttributeType.FullName.StartsWith(kPatched))?.ConstructorArguments[0].Value as string;
            T Find<T>(IEnumerable<T> members, Func<T, string> id, string wanted) where T : class =>
                members.FirstOrDefault(m => id(m) == wanted) ?? throw new InvalidOperationException($"{Name(type)} has generated code for {wanted}, which it doesn't have");

            foreach (MethodDefinition generated in type.Methods.Where(m => Target(m) != null).ToList())
                Move(generated, Find(type.Methods, GeneratorsName, Target(generated)));
            foreach (PropertyDefinition generated in type.Properties.Where(p => Target(p) != null).ToList())
            {
                PropertyDefinition property = Find(type.Properties, p => $"{type.FullName.Replace('/', '.')}.{p.Name}", Target(generated));
                Move(generated.GetMethod, property.GetMethod);
                Move(generated.SetMethod, property.SetMethod);
                type.Properties.Remove(generated);
            }
        }

        /// <summary>What the attribute calls a method, e.g. Count_T1_ref_System.Int32&amp;.</summary>
        static string GeneratorsName(MethodDefinition method) => $"{method.Name}_T{method.GenericParameters.Count}" + string.Concat(method.Parameters.Select(p =>
            $"{(!p.ParameterType.IsByReference ? "" : p.IsIn ? "_in" : p.IsOut ? "_out" : "_ref")}_{p.ParameterType}"));

        static void Move(MethodDefinition generated, MethodDefinition method)
        {
            if (generated == null || method == null)
                return;
            method.Body = generated.Body;
            MethodDebugInformation from = generated.DebugInformation, to = method.DebugInformation;
            to.SequencePoints.Clear();
            foreach (SequencePoint point in from.SequencePoints)
                to.SequencePoints.Add(point);
            to.Scope = from.Scope;
            generated.DeclaringType.Methods.Remove(generated);
        }

        /// <summary>Whether the toolchain's step adds this method, for Burst.</summary>
        static bool IsForBurst(MethodDefinition method) => method.Name.StartsWith("__codegen__") || method.Name.EndsWith(kManaged);

        /// <summary>The code as it was compiled. The step moves that of a [BurstCompile] method, and leaves a call to Burst's version.</summary>
        static MethodBody CompiledBody(MethodDefinition method)
        {
            string moved = Key(method).Replace("(", kManaged + "(");
            return (method.DeclaringType.Methods.FirstOrDefault(m => m.Name == method.Name + kManaged && Key(m) == moved) ?? method).Body;
        }

        /// <summary>The type that its author knows: for a helper that a generator put into a system, the system.</summary>
        static TypeDefinition WrittenBy(TypeDefinition type)
        {
            for (TypeDefinition t = type; t.DeclaringType != null; t = t.DeclaringType)
                if (t.Name == "TypeHandle" || t.Name.StartsWith("IFE_"))
                    type = t.DeclaringType;
            return type;
        }

        static bool IsGenerated(string member) => member.StartsWith("__") || member.StartsWith("OnCreateForCompiler(");
    }
}
