// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections.Generic;
using System.Reflection;
using Unity.Collections;
using Unity.Entities;

namespace HotReload
{
    /// <summary>
    /// Finds what an OnDestroy forgot to dispose. Nobody notices when the system lives as long as the game, but with hot
    /// reload it adds up. It can only be reported: the system may have got it from another one that still uses it.
    /// </summary>
    static class NativeMemory
    {
        const BindingFlags kInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        /// <summary>The fields of a destroyed system that still have a NativeArray, NativeList and so on.</summary>
        public static IEnumerable<string> LeftIn(object system)
        {
            for (Type type = system.GetType(); type.Assembly != typeof(Game.GameSystemBase).Assembly && type.Assembly != typeof(ComponentSystemBase).Assembly; type = type.BaseType)
                foreach (FieldInfo field in type.GetFields(kInstance))
                    // Dispose can't mark a readonly field as empty, so nothing can be said about those.
                    if (!field.IsInitOnly && field.FieldType.IsValueType && (field.FieldType.Namespace ?? "").StartsWith("Unity.Collections") && IsLeft(field.GetValue(system)))
                        yield return $"{type.Name}.{DataCopier.NameOf(field)}";
        }

        static bool IsLeft(object memory)
        {
            Type type = memory.GetType();
            // Shorter-lived memory is given back by Unity itself.
            if (type.GetField("m_AllocatorLabel", kInstance)?.GetValue(memory) is Allocator allocator && allocator != Allocator.Persistent)
                return false;
            try { return type.GetMethod("Dispose", Type.EmptyTypes) != null && type.GetProperty("IsCreated")?.GetValue(memory, null) is true; }
            catch (TargetInvocationException) { return false; } // this is only a hint, so it must not stop a reload
        }
    }
}
