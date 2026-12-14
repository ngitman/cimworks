// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Colossal.UI.Binding;
using Unity.Entities;

namespace HotReload
{
    /// <summary>
    /// Carries a system's data from the old build's instance to the new one's. [KeepOnReload] on a system carries every
    /// field it can; on a field or property, just that one. The attribute is matched by name, so a mod declares its own
    /// and needs no Cimworks DLL.
    /// What can't be carried stays as the new system's OnCreate made it: anything tied to the old instance or the world
    /// (other systems, queries, native memory, bindings, delegates), and objects of classes that were themselves reloaded.
    /// </summary>
    sealed class StateCarrier
    {
        const BindingFlags kDeclared = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        readonly Dictionary<string, List<(string Name, Type Type, object Value)>> m_Values = new Dictionary<string, List<(string, Type, object)>>();

        /// <summary>Reads the marked data. Call before the systems are destroyed: OnDestroy may clear fields.</summary>
        public static StateCarrier Capture(IEnumerable<object> systems)
        {
            var carrier = new StateCarrier();
            foreach (object system in systems)
            {
                Type type = system.GetType();
                var values = FieldsToCarry(type).Select(f => (f.Name, f.FieldType, f.GetValue(system))).ToList();
                if (values.Count > 0)
                    carrier.m_Values[type.FullName] = values;
            }
            return carrier;
        }

        /// <summary>Writes the data into the new instances. Returns what was carried and what was left, for the log.</summary>
        public (int Carried, List<string> Left) Apply(IEnumerable<object> systems)
        {
            int carried = 0;
            var left = new List<string>();
            foreach (object system in systems)
            {
                if (!m_Values.TryGetValue(system.GetType().FullName, out var values))
                    continue;
                foreach (var (name, oldType, value) in values)
                {
                    FieldInfo field = system.GetType().GetField(name, kDeclared);
                    if (field == null)
                        continue; // the new build dropped it
                    if (field.FieldType == oldType)
                        field.SetValue(system, value);
                    else if (field.FieldType.IsEnum && oldType.IsEnum && field.FieldType.FullName == oldType.FullName)
                        field.SetValue(system, Enum.ToObject(field.FieldType, value)); // an enum of the mod: same numbers
                    else
                    {
                        left.Add($"{system.GetType().Name}.{PropertyName(name) ?? name}");
                        continue;
                    }
                    carried++;
                }
            }
            return (carried, left);
        }

        static IEnumerable<FieldInfo> FieldsToCarry(Type type)
        {
            bool whole = IsMarked(type);
            foreach (FieldInfo field in type.GetFields(kDeclared))
            {
                string property = PropertyName(field.Name);
                bool marked = IsMarked(field) || property != null && type.GetProperty(property, kDeclared) is PropertyInfo p && IsMarked(p);
                if (marked || whole && !IsTied(field.FieldType))
                    yield return field;
            }
        }

        static bool IsMarked(MemberInfo member) => member.GetCustomAttributes(false).Any(a => a.GetType().Name == ModSplitter.KeepAttribute);

        /// <summary>"Ledger" for the compiler's "&lt;Ledger&gt;k__BackingField", otherwise null.</summary>
        static string PropertyName(string field) =>
            field.StartsWith("<") && field.EndsWith(">k__BackingField") ? field.Substring(1, field.IndexOf('>') - 1) : null;

        static bool IsTied(Type type)
        {
            if (type.IsArray)
                return IsTied(type.GetElementType());
            if (type.IsPointer || typeof(Delegate).IsAssignableFrom(type) || typeof(ComponentSystemBase).IsAssignableFrom(type)
                || typeof(IBinding).IsAssignableFrom(type) || typeof(UnityEngine.Object).IsAssignableFrom(type))
                return true;
            string space = type.Namespace ?? "";
            if (type != typeof(Entity) && (space.StartsWith("Unity.Entities") || space.StartsWith("Unity.Collections") || space.StartsWith("Unity.Jobs")))
                return true;
            return type.IsGenericType && type.GetGenericArguments().Any(IsTied);
        }
    }
}
