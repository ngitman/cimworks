// Copyright (c) 2026 Nicholas Gitman
// SPDX-License-Identifier: MIT (see samples/LICENSE). Copy freely into your own mods.

using System;
using System.Collections.Generic;
using Colossal.Logging;
using Colossal.Serialization.Entities;
using Colossal.UI.Binding;
using Game;
using Game.Modding;
using Game.UI;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;

namespace HotReload.ToyMod
{
    /// <summary>The only thing a mod adds for hot reload, and it is optional. The loader knows it by its name.</summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Field | AttributeTargets.Property)]
    internal sealed class KeepOnReloadAttribute : Attribute { }

    public sealed class Mod : IMod
    {
        internal static readonly ILog Log = LogManager.GetLogger("HotReload").SetShowsErrorsInUI(false);

        public void OnLoad(UpdateSystem updateSystem)
        {
            Log.Info("ToyMod: OnLoad (once per game start, also after reloads)");
            updateSystem.UpdateAt<ToyDataSystem>(SystemUpdatePhase.UIUpdate);
            updateSystem.UpdateAt<ToyStoreSystem>(SystemUpdatePhase.Deserialize);
            updateSystem.UpdateAfter<ToyPanelSystem, ToyDataSystem>(SystemUpdatePhase.UIUpdate);
#if V2
            updateSystem.UpdateAt<ToyExtraSystem>(SystemUpdatePhase.UIUpdate);
#endif
        }

        public void OnDispose() => Log.Info("ToyMod: OnDispose");
    }

    /// <summary>A component: the game remembers its layout, so it can't change without a restart. Not saved.</summary>
    public struct ToyMarker : IComponentData
    {
        public int Value;
#if COMPONENT
        public int Another;
#endif
    }

    /// <summary>Holds the mod's data. The marker carries it into a new build; the code is replaced all the same.</summary>
    [KeepOnReload]
    public sealed class ToyDataSystem : GameSystemBase
    {
        internal int Clicks;
        internal readonly List<string> History = new List<string>();
        internal int Sum { get; private set; }
        EntityQuery m_Markers;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Markers = GetEntityQuery(ComponentType.ReadOnly<ToyMarker>());
            Mod.Log.InfoFormat("ToyMod {0}: data system created in {1}; {2} marker(s) from before", Build.Name,
                GetType().Assembly.GetName().Name, m_Markers.CalculateEntityCount());
        }

        internal void Click()
        {
            Clicks++;
            History.Add(Build.Name);
            Entity entity = EntityManager.CreateEntity(ComponentType.ReadWrite<ToyMarker>());
            EntityManager.SetComponentData(entity, new ToyMarker { Value = Build.PerClick });
            Mod.Log.InfoFormat("ToyMod {0}: click {1}", Build.Name, Clicks);
        }

        protected override void OnUpdate()
        {
            // A job over a component that stayed behind in the startup DLL, scheduled by code from the reloaded one.
            var sum = new NativeArray<int>(1, Allocator.TempJob);
            new SumJob { Markers = GetComponentTypeHandle<ToyMarker>(true), Sum = sum }.Schedule(m_Markers, Dependency).Complete();
            Sum = sum[0];
            sum.Dispose();
        }

        protected override void OnDestroy()
        {
            Mod.Log.InfoFormat("ToyMod {0}: data system destroyed with {1} click(s)", Build.Name, Clicks);
            base.OnDestroy();
        }

        struct SumJob : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<ToyMarker> Markers;
            public NativeArray<int> Sum;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<ToyMarker> markers = chunk.GetNativeArray(ref Markers);
                for (int i = 0; i < markers.Length; i++)
                    Sum[0] += markers[i].Value;
            }
        }
    }

    /// <summary>Saves the clicks with the city, so a save made after a reload can be checked without the loader.</summary>
    public sealed class ToyStoreSystem : GameSystemBase, IDefaultSerializable, ISerializable
    {
        ToyDataSystem m_Data;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Data = World.GetOrCreateSystemManaged<ToyDataSystem>();
        }

        protected override void OnUpdate() { }

        public void SetDefaults(Context context)
        {
            m_Data.Clicks = 0;
            Mod.Log.InfoFormat("ToyMod {0}: nothing saved, clicks start at 0 ({1})", Build.Name, context.purpose);
        }

        public void Serialize<TWriter>(TWriter writer) where TWriter : IWriter
        {
            writer.Write(1); // format
            writer.Write(m_Data.Clicks);
            Mod.Log.InfoFormat("ToyMod {0}: saved {1} click(s) ({2})", Build.Name, m_Data.Clicks, writer.context.purpose);
        }

        public void Deserialize<TReader>(TReader reader) where TReader : IReader
        {
            reader.Read(out int _);
            reader.Read(out m_Data.Clicks);
            Mod.Log.InfoFormat("ToyMod {0}: loaded {1} click(s) ({2})", Build.Name, m_Data.Clicks, reader.context.purpose);
        }
    }

    /// <summary>What the UI sample shows.</summary>
    public sealed class ToyPanelSystem : UISystemBase
    {
        const string kGroup = "hotReloadToyMod";
        ToyDataSystem m_Data;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Data = World.GetOrCreateSystemManaged<ToyDataSystem>();
            AddUpdateBinding(new GetterValueBinding<string>(kGroup, "text", Text));
#if FAIL
            throw new InvalidOperationException("deliberate failure while starting (built with -p:Toy=FAIL)");
#else
            AddBinding(new TriggerBinding(kGroup, "click", () => m_Data.Click()));
#endif
        }

        string Text() => $"{Build.Greeting} {m_Data.Clicks} click(s), marker sum {m_Data.Sum}, clicked in: {string.Join(" ", m_Data.History)}";
    }

#if V2
    public sealed class ToyExtraSystem : GameSystemBase
    {
        protected override void OnCreate()
        {
            base.OnCreate();
            Mod.Log.Info("ToyMod V2: the new system runs");
        }

        protected override void OnUpdate() { }
    }
#endif

    static class Build
    {
#if V2
        public const string Name = "V2", Greeting = "C# V2, reloaded:";
        public const int PerClick = 10;
#else
        public const string Name = "V1", Greeting = "C# V1:";
        public const int PerClick = 1;
#endif
    }
}
