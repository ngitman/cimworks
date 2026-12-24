// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Colossal.Mono.Cecil;
using Colossal.Mono.Cecil.Cil;

namespace HotReload
{
    /// <summary>
    /// Finds the fields whose first value is written differently in a new build: "float m_Speed = 0.5f" that became 0.7f.
    /// Whoever changes that wants to see it, so such a field takes the new value instead of keeping its old one.
    /// The compiler puts first values at the start of every constructor, one "store in field" after the other.
    /// </summary>
    static class FieldInitializers
    {
        const int kMaxDepth = 5;
        static readonly Regex s_Numbers = new Regex(@"(__(?:DisplayClass|\w+\|)?)\d+(?:_\d+)?");

        /// <summary>Reflection name of the class, and name of the field.</summary>
        public static HashSet<(string Type, string Field)> Changed(byte[] before, byte[] now)
        {
            var changed = new HashSet<(string, string)>();
            Dictionary<(string, string), string> was = Read(before), today = Read(now);
            foreach (var field in today)
                if (!was.TryGetValue(field.Key, out string old) || old != field.Value)
                    changed.Add(field.Key);
            changed.UnionWith(was.Keys.Where(k => !today.ContainsKey(k)));
            return changed;
        }

        static Dictionary<(string, string), string> Read(byte[] image)
        {
            var values = new Dictionary<(string, string), string>();
            using (var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(image), new ReaderParameters(ReadingMode.Deferred)))
                foreach (TypeDefinition type in assembly.MainModule.GetTypes().Where(t => !t.Name.StartsWith("<")))
                    foreach (MethodDefinition method in type.Methods.Where(m => m.IsConstructor && m.HasBody))
                        Read(type, method, values);
            return values;
        }

        static void Read(TypeDefinition type, MethodDefinition constructor, Dictionary<(string, string), string> values)
        {
            var found = new Dictionary<(string, string), string>();
            var text = new List<string>();
            int start = 0;
            Dictionary<Instruction, int> index = Index(constructor.Body);
            foreach (Instruction instruction in constructor.Body.Instructions)
            {
                if (!constructor.IsStatic && instruction.OpCode.Code == Code.Call && instruction.Operand is MethodReference called && called.Name == ".ctor"
                    && !called.DeclaringType.IsValueType)
                {
                    if (called.DeclaringType.FullName == type.FullName)
                        return; // this(...): the other constructor has them
                    break;      // base(...): the author's own code starts here
                }
                if ((instruction.OpCode.Code == Code.Stfld || instruction.OpCode.Code == Code.Stsfld) && instruction.Operand is FieldReference field
                    && field.DeclaringType.GetElementType().FullName == type.FullName)
                {
                    found[(type.FullName.Replace('/', '+'), field.Name)] = string.Join("\n", text);
                    text.Clear();
                    start = index[instruction] + 1;
                    continue;
                }
                if (instruction.OpCode.Code == Code.Nop)
                    continue; // between statements in a debug build
                text.Add(Text(instruction, target => index[target] - start, 0));
            }
            foreach (var value in found)
                values[value.Key] = value.Value;
        }

        static Dictionary<Instruction, int> Index(MethodBody body) =>
            body.Instructions.Select((instruction, i) => (instruction, i)).ToDictionary(p => p.instruction, p => p.i);

        /// <summary>
        /// The same for the same source code. The compiler numbers the lambdas of a class, so one more method in it renames
        /// them all. Their code takes the place of the number here.
        /// </summary>
        static string Text(Instruction instruction, Func<Instruction, int> position, int depth)
        {
            object operand = instruction.Operand;
            string text = operand is Instruction target ? position(target).ToString()
                : operand is MemberReference member ? s_Numbers.Replace(member.FullName, "$1")
                : Convert.ToString(operand, CultureInfo.InvariantCulture);
            if (operand is MethodReference method && method.Name.StartsWith("<") && depth < kMaxDepth && method.Resolve()?.Body is MethodBody lambda)
            {
                Dictionary<Instruction, int> index = Index(lambda);
                text += string.Concat(lambda.Instructions.Where(i => i.OpCode.Code != Code.Nop).Select(i => "\n  " + Text(i, t => index[t], depth + 1)));
            }
            return $"{instruction.OpCode.Code} {text}";
        }
    }
}
