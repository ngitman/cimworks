// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Reflection;

namespace Cimworks
{
    /// <summary>What is private in the game, as far as a world without the game needs it.</summary>
    static class Hidden
    {
        public const BindingFlags kAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        public static object Get(object target, string name) => Field(target.GetType(), name).GetValue(target);

        public static void Set(object target, string name, object value) => Field(target.GetType(), name).SetValue(target, value);

        public static FieldInfo Field(Type type, string name)
        {
            for (Type t = type; t != null; t = t.BaseType)
                if (t.GetField(name, kAny | BindingFlags.DeclaredOnly) is FieldInfo field)
                    return field;
            throw new MissingFieldException(type.FullName, name);
        }

        /// <summary>A method that has no overloads.</summary>
        public static object Call(object target, string name, params object[] args)
        {
            for (Type t = target.GetType(); t != null; t = t.BaseType)
                if (t.GetMethod(name, kAny | BindingFlags.DeclaredOnly) is MethodInfo method)
                    return method.Invoke(target, args);
            throw new MissingMethodException(target.GetType().FullName, name);
        }

        /// <summary>The field behind a property with { get; private set; }.</summary>
        public static string Behind(string property) => $"<{property}>k__BackingField";
    }
}
