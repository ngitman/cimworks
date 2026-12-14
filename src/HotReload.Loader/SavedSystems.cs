// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections.Generic;
using System.Reflection;
using Colossal.Serialization.Entities;
using Game.Serialization;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;

namespace HotReload
{
    /// <summary>
    /// Keeps save files normal while a reloaded system is running. A save names each saved system by type and assembly,
    /// so a system from "MyMod.hot3" would write a name that no later game can find. The game asks each entry in its
    /// list of saved systems for that type; here the entry answers with the mod's own type from startup. On loading, the
    /// game looks the startup type up in the same list, and finds the reloaded system.
    /// </summary>
    sealed class SavedSystems
    {
        const BindingFlags kPrivate = BindingFlags.Instance | BindingFlags.NonPublic;
        static readonly FieldInfo s_Library = typeof(SerializerSystem).GetField("m_SystemSerializerLibrary", kPrivate);
        static readonly FieldInfo s_Map = typeof(SystemSerializerLibrary).GetField("m_SerializerMap", kPrivate);
        static readonly FieldInfo s_Serializers = typeof(SystemSerializerLibrary).GetField("m_Serializers", kPrivate);

        readonly World m_World;
        /// <summary>Each reloaded assembly that is running now, and the startup assembly it stands in for.</summary>
        readonly Dictionary<Assembly, Assembly> m_StartupOf = new Dictionary<Assembly, Assembly>();

        public SavedSystems(World world) => m_World = world;

        /// <summary>Null if reloading systems that are saved is possible with this game version.</summary>
        public static string Problem => s_Library == null || s_Map == null || s_Serializers == null
            ? "the game's list of saved systems changed; the loader needs an update" : null;

        public void Running(Assembly reloaded, Assembly startup) => m_StartupOf[reloaded] = startup;

        public void Stopped(Assembly reloaded) => m_StartupOf.Remove(reloaded);

        /// <summary>
        /// Rebuilds the list now rather than leaving it to the next save, which would use it at once. Call after every
        /// swap, and every frame: the game also marks the list as outdated when a mod is switched on.
        /// </summary>
        public void Refresh(bool force)
        {
            var serializer = m_World.GetExistingSystemManaged<SerializerSystem>();
            if (serializer == null || !force && (m_StartupOf.Count == 0 || serializer.systemLibrary?.isDirty == false))
                return;
            SystemSerializerLibrary library = serializer.systemLibrary;
            if (library == null)
                s_Library.SetValue(serializer, library = new SystemSerializerLibrary()); // nothing was saved or loaded yet
            library.Initialize(m_World);

            var map = (Dictionary<Type, int>)s_Map.GetValue(library);
            var serializers = (List<SystemSerializer>)s_Serializers.GetValue(library);
            for (int i = 0; i < serializers.Count; i++)
            {
                Type type = serializers[i].GetSystemType();
                if (!m_StartupOf.TryGetValue(type.Assembly, out Assembly startup))
                    continue;
                // ModSplitter refuses a build that adds a saved system, so the startup copy always has it.
                Type original = startup.GetType(type.FullName, true);
                serializers[i] = new StandIn(serializers[i], original);
                map[original] = i;
            }
        }

        sealed class StandIn : SystemSerializer
        {
            readonly SystemSerializer m_Real;
            readonly Type m_Type;

            public StandIn(SystemSerializer real, Type type)
            {
                m_Real = real;
                m_Type = type;
            }

            public override Type GetSystemType() => m_Type;
            public override void Initialize(NativeArray<int> dataSizes, int sizeIndex) => m_Real.Initialize(dataSizes, sizeIndex);
            public override JobHandle SerializeSystem<TWriter>(EntityWriterData writerData, JobHandle inputDeps) =>
                m_Real.SerializeSystem<TWriter>(writerData, inputDeps);
            public override JobHandle DeserializeSystem<TReader>(EntityReaderData readerData, JobHandle inputDeps) =>
                m_Real.DeserializeSystem<TReader>(readerData, inputDeps);
            public override JobHandle SetDefaults(Context context, JobHandle inputDeps) => m_Real.SetDefaults(context, inputDeps);
        }
    }
}
