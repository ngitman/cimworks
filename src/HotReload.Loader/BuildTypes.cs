// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace HotReload
{
    /// <summary>
    /// The mod's types as one build has them. A mod has several copies of a class in memory after a reload: one from
    /// startup and one per build since. This says which of them counts while this build runs.
    /// </summary>
    sealed class BuildTypes
    {
        sealed class Dll
        {
            public Assembly Startup;
            public Assembly Hot;
            public ICollection<string> Pinned;
        }

        /// <summary>Every assembly the mod has had so far, with the name of its DLL. Shared by all builds of the mod.</summary>
        readonly ConcurrentDictionary<Assembly, string> m_DllOf; // DataCopier also reads it when a task ends, on another thread
        readonly Dictionary<string, Dll> m_Dlls = new Dictionary<string, Dll>();

        /// <param name="startup">The mod's DLLs as the game loaded them, by name.</param>
        public BuildTypes(ConcurrentDictionary<Assembly, string> dllOf, IEnumerable<KeyValuePair<string, Assembly>> startup)
        {
            m_DllOf = dllOf;
            foreach (var dll in startup)
            {
                m_DllOf[dll.Value] = dll.Key;
                m_Dlls[dll.Key] = new Dll { Startup = dll.Value };
            }
        }

        /// <summary>This build brings its own copy of a DLL.</summary>
        /// <param name="pinned">Reflection names of the types that stay the ones from startup.</param>
        public void Replace(string name, Assembly hot, ICollection<string> pinned)
        {
            m_DllOf[hot] = name;
            if (!m_Dlls.TryGetValue(name, out Dll dll))
                m_Dlls[name] = dll = new Dll();
            (dll.Hot, dll.Pinned) = (hot, pinned);
        }

        /// <summary>The assemblies that this build brings, each with its startup counterpart, or null if that DLL is new.</summary>
        public IEnumerable<(Assembly Hot, Assembly Startup)> Replaced => m_Dlls.Values.Where(d => d.Hot != null).Select(d => (d.Hot, d.Startup));

        /// <summary>Every assembly with types of the mod that are in use while this build runs.</summary>
        public IEnumerable<Assembly> Assemblies => m_Dlls.Values.SelectMany(d => new[] { d.Startup, d.Hot }).Where(a => a != null);

        /// <summary>Every type in an assembly, without those that need a DLL that isn't there.</summary>
        public static IEnumerable<Type> In(Assembly assembly)
        {
            try { return assembly.GetTypes(); }
            catch (ReflectionTypeLoadException e) { return e.Types.Where(t => t != null); }
        }

        public bool Has(string dll) => m_Dlls.ContainsKey(dll);

        /// <summary>Null if this build doesn't have it.</summary>
        public Type Find(string dll, string name)
        {
            if (!m_Dlls.TryGetValue(dll, out Dll found))
                return null;
            return found.Hot == null || found.Pinned.Contains(name) ? found.Startup?.GetType(name) : found.Hot.GetType(name);
        }

        public bool IsMods(Type type) => IsMods(type.Assembly);

        public bool IsMods(Assembly assembly) => m_DllOf.ContainsKey(assembly);

        public string DllOf(Type type) => m_DllOf[type.Assembly];

        /// <summary>Whether this copy of a class of the mod is the one in use.</summary>
        public bool Runs(Type type) => IsMods(type) && Now(type) == type;

        /// <summary>
        /// The type that this build has for one from any build, also as an array or in a generic type. Types that aren't the
        /// mod's stay what they are. Null if this build doesn't have it any more.
        /// </summary>
        public Type Now(Type type)
        {
            if (type.IsArray)
            {
                Type was = type.GetElementType(), now = Now(was);
                return now == null ? null : now == was ? type : type.GetArrayRank() == 1 ? now.MakeArrayType() : now.MakeArrayType(type.GetArrayRank());
            }
            if (type.IsGenericType && !type.IsGenericTypeDefinition)
            {
                Type open = type.GetGenericTypeDefinition(), nowOpen = Now(open);
                Type[] was = type.GetGenericArguments(), now = was.Select(Now).ToArray();
                if (nowOpen == null || now.Contains(null))
                    return null;
                return nowOpen == open && now.SequenceEqual(was) ? type : nowOpen.MakeGenericType(now);
            }
            return !type.IsGenericParameter && m_DllOf.TryGetValue(type.Assembly, out string dll) ? Find(dll, type.FullName) : type;
        }
    }
}
