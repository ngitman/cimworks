// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Game;
using Game.Common;
using Game.Prefabs;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace Cimworks
{
    /// <summary>
    /// The game's own world: its prefabs, then its systems in its own order. About one in forty can't start without Unity's
    /// engine. An empty object of the same type stands in for it, so that other systems can still ask for it.
    /// </summary>
    static class GameWorld
    {
        /// <summary>Found by trying, once in a run.</summary>
        static readonly HashSet<Type> s_StandIns = new HashSet<Type>();

        public static bool IsStandIn(Type system) => s_StandIns.Contains(system);

        /// <param name="allPrefabs">See <see cref="GamePrefabs.AddTo"/>.</param>
        public static World Create(bool allPrefabs)
        {
            if (s_StandIns.Count == 0)
                FindStandIns(allPrefabs);
            for (;;)
            {
                World world = NewWorld(allPrefabs);
                try
                {
                    SystemOrder.Initialize(world.GetOrCreateSystemManaged<UpdateSystem>());
                    return world;
                }
                catch (Exception e) when (Culprit(e) is Type system && s_StandIns.Add(system))
                {
                    Dispose(world);
                }
            }
        }

        /// <summary>The stand-ins go last. Until then, other systems can ask for them.</summary>
        public static void Dispose(World world)
        {
            ComponentSystemBase[] standIns = s_StandIns.Select(world.GetExistingSystemManaged).Where(system => system != null).ToArray();
            world.DestroyAllSystemsAndLogException(out _);
            foreach (ComponentSystemBase standIn in standIns)
                Hidden.Call(standIn, "OnAfterDestroyInternal");
            world.Dispose();
            StandInManager.ForgetWorld();
        }

        /// <summary>Tries every system of the game in a first world. That one isn't used: some of its systems have failed half way.</summary>
        static void FindStandIns(bool allPrefabs)
        {
            World world = NewWorld(allPrefabs);
            foreach (Type system in typeof(GameSystemBase).Assembly.GetTypes().Where(IsSystem))
                while (!s_StandIns.Contains(system))
                    try
                    {
                        world.GetOrCreateSystemManaged(system);
                        break;
                    }
                    catch (Exception e)
                    {
                        Type culprit = Culprit(e);
                        if (culprit == null || !s_StandIns.Add(culprit))
                            s_StandIns.Add(culprit = system);
                        AddStandIn(world, culprit);
                    }
            Dispose(world);
        }

        static World NewWorld(bool allPrefabs)
        {
            StandInManager.Install(); // the systems of the world before still listen to the last one
            var world = new World("City", WorldFlags.Simulation); // as in GameManager.CreateWorld
            World.DefaultGameObjectInjectionWorld = world; // the game's systems only take part in this one
            foreach (Type system in s_StandIns)
                AddStandIn(world, system);
            if (IsStandIn(typeof(TerrainSystem)))
                AddLand(world.GetExistingSystemManaged<TerrainSystem>());
            if (IsStandIn(typeof(WaterSystem)))
                AddWater(world.GetExistingSystemManaged<WaterSystem>());
            // Some of the other systems look for their prefabs as soon as they are created.
            world.GetOrCreateSystemManaged<PrefabSystem>();
            GamePrefabs.AddTo(world, allPrefabs);
            return world;
        }

        static bool IsSystem(Type type) =>
            typeof(ComponentSystemBase).IsAssignableFrom(type) && !type.IsAbstract && !type.ContainsGenericParameters;

        /// <summary>
        /// The system that couldn't start. Others may have been waiting for it, so it's the innermost of those that were being
        /// created, and not one that was merely called.
        /// </summary>
        static Type Culprit(Exception problem)
        {
            foreach (StackFrame frame in new StackTrace(problem.GetBaseException()).GetFrames() ?? Array.Empty<StackFrame>())
                if (frame.GetMethod() is MethodBase method && (method.Name == "OnCreate" || method.IsConstructor)
                    && method.DeclaringType is Type type && IsSystem(type))
                    return type;
            return null;
        }

        /// <summary>
        /// Neither its constructor nor its OnCreate ran, and nobody updates it. But it belongs to the world, like any system,
        /// and its lists and tables are there, empty.
        /// </summary>
        static void AddStandIn(World world, Type system)
        {
            var standIn = (ComponentSystemBase)FormatterServices.GetUninitializedObject(system);
            for (Type type = system; type != typeof(ComponentSystemBase); type = type.BaseType)
                foreach (FieldInfo field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    if (Empty(field.FieldType) is object empty)
                        field.SetValue(standIn, empty);
            // What the world does for a new system before it calls OnCreate. Then it forgets the system again, or it would call
            // OnDestroy at the end, and only the table in which others look for it still has it.
            Hidden.Call(world, "AddSystem_Add_Internal", standIn);
            Hidden.Call(standIn, "OnCreateForCompiler");
            Hidden.Call(world, "RemoveSystemInternal", standIn);
            ((Dictionary<Type, ComponentSystemBase>)Hidden.Get(world, "m_SystemLookup"))[system] = standIn;
        }

        const int kPoints = 2; // along each side of the map: enough for land that is the same everywhere

        /// <summary>
        /// Flat land of the usual size. The game keeps the land and the water on the graphics card, but about 150 of its systems
        /// ask for one or the other, and so may a mod.
        /// </summary>
        static void AddLand(TerrainSystem land)
        {
            Hidden.Set(land, "m_CPUHeights", new NativeArray<ushort>(kPoints * kPoints, Allocator.Persistent));
            foreach ((string property, string usual) in new[]
                     {
                         (nameof(land.playableArea), "kDefaultMapSize"), (nameof(land.playableOffset), "kDefaultMapOffset"),
                         (nameof(land.worldSize), "kDefaultWorldSize"), (nameof(land.worldOffset), "kDefaultWorldOffset"),
                         (nameof(land.heightScaleOffset), "kDefaultHeightScaleOffset"),
                     })
                Hidden.Set(land, Hidden.Behind(property), Hidden.Get(land, usual));
        }

        /// <summary>None anywhere.</summary>
        static void AddWater(WaterSystem water)
        {
            foreach (FieldInfo field in typeof(WaterSystem).GetFields(Hidden.kAny).Where(f => f.FieldType.BaseType?.Name == "BaseDataReader`2"))
            {
                object map = FormatterServices.GetUninitializedObject(field.FieldType);
                Type points = Hidden.Field(field.FieldType, "m_CPU").FieldType;
                Hidden.Set(map, "m_CPU", Activator.CreateInstance(points, kPoints * kPoints, Allocator.Persistent, NativeArrayOptions.ClearMemory));
                Hidden.Set(map, "m_TexSize", new int2(kPoints));
                Hidden.Set(map, "m_mapSize", WaterSystem.kMapSize);
                field.SetValue(water, map);
            }
        }

        static object Empty(Type type)
        {
            if (type.Namespace == "System.Collections.Generic" && !type.IsAbstract)
                return Activator.CreateInstance(type);
            if (type.Namespace != "Unity.Collections" || !type.Name.StartsWith("Native", StringComparison.Ordinal))
                return null;
            AllocatorManager.AllocatorHandle memory = Allocator.Persistent;
            if (type.GetConstructor(new[] { typeof(int), memory.GetType() }) is ConstructorInfo sized)
                return sized.Invoke(new object[] { 1, memory });
            return type.GetConstructor(new[] { memory.GetType() })?.Invoke(new object[] { memory });
        }
    }
}
