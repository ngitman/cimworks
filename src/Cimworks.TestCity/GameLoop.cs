// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Colossal;
using Colossal.Core;
using Game;
using Game.Common;
using Game.Input;
using Game.Simulation;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace Cimworks
{
    /// <summary>
    /// The game's frames without its screen: the same phases, with the same systems in the same order. The game's own that
    /// draw, play sounds or wait for the player are left out, and so are those that can't run here. The mod's all run.
    /// </summary>
    sealed class GameLoop
    {
        public const int kFramesPerSecond = 60;

        /// <summary>For the player. In a phase of the simulation such a system would work for the screen, too.</summary>
        static readonly string[] s_ForThePlayer =
        {
            "Game.Rendering", "Game.Effects", "Game.Audio", "Game.UI", "Game.Tutorials", "Game.Achievements", "Game.PSI", "Game.Debug", "Colossal",
        };

        static readonly SystemUpdatePhase[] s_BeforeMain = { SystemUpdatePhase.PreTool, SystemUpdatePhase.ToolUpdate, SystemUpdatePhase.PostTool };

        static readonly SystemUpdatePhase[] s_AfterMain =
        {
            SystemUpdatePhase.PreCulling, SystemUpdatePhase.UIUpdate, SystemUpdatePhase.UITooltip, SystemUpdatePhase.Rendering,
            SystemUpdatePhase.CompleteRendering, SystemUpdatePhase.Cleanup, SystemUpdatePhase.LateUpdate,
        };

        static readonly MethodInfo s_Refresh = typeof(UpdateSystem).GetMethod("Refresh", Hidden.kAny);
        static readonly MethodInfo s_SetFrame = typeof(SimulationSystem).GetProperty(nameof(SimulationSystem.frameIndex)).GetSetMethod(nonPublic: true);

        readonly World m_World;
        readonly UpdateSystem m_Update;
        readonly SimulationSystem m_Simulation;
        bool m_IsPrepared;
        int m_Frame;
        float m_Owed; // steps of the simulation, for a speed that isn't a whole number

        public GameLoop(World world)
        {
            m_World = world;
            m_Update = world.GetExistingSystemManaged<UpdateSystem>();
            m_Simulation = world.GetExistingSystemManaged<SimulationSystem>();
        }

        /// <summary>Takes the systems that don't take part out of the game's list, whenever that has changed.</summary>
        void Prepare()
        {
            if (m_IsPrepared && !(bool)Hidden.Get(m_Update, "m_IsDirty"))
                return;
            m_IsPrepared = true;
            s_Refresh.Invoke(m_Update, null);
            var updates = (IList)Hidden.Get(m_Update, "m_Updates");
            var phases = (List<int2>)Hidden.Get(m_Update, "m_UpdateRanges");
            object[] all = updates.Cast<object>().ToArray();
            updates.Clear();
            for (int phase = 0; phase < phases.Count; phase++)
            {
                int start = updates.Count;
                for (int i = phases[phase].x; i < phases[phase].y; i++)
                    if (TakesPart(((ComponentSystemBase)Hidden.Get(all[i], "m_System")).GetType()))
                        updates.Add(all[i]);
                phases[phase] = new int2(start, updates.Count);
            }
        }

        bool TakesPart(Type system)
        {
            if (system.Assembly != typeof(GameSystemBase).Assembly && !system.Assembly.GetName().Name.StartsWith("Colossal.", StringComparison.Ordinal))
                return true;
            return !GameWorld.IsStandIn(system) && !system.GetGenericArguments().Any(GameWorld.IsStandIn) // PreDeserialize<T> is about T
                && system != typeof(SimulationSystem) // Frame does its work, without looking at how fast the PC is
                && system != typeof(RaycastSystem) && system != typeof(AutoSaveSystem)
                && !s_ForThePlayer.Any(space => system.Namespace == space || system.Namespace.StartsWith(space + ".", StringComparison.Ordinal));
        }

        /// <param name="isPlaying">False for the main menu and while a city is loading: the simulation doesn't run then.</param>
        public void Frame(bool isPlaying)
        {
            Prepare();
            Host.StartFrame(++m_Frame, kFramesPerSecond);
            Do(InputManager.instance.Update);
            CORuntimeApplication.ResetUpdateAllocator(m_World);
            foreach (SystemUpdatePhase phase in s_BeforeMain)
                m_Update.Update(phase);
            m_Update.Update(SystemUpdatePhase.MainLoop);
            Do(MainThreadDispatcher.UpdateUpdaters); // what a mod or the game has put off until later
            foreach (SystemUpdatePhase phase in s_AfterMain)
                m_Update.Update(phase);
            if (isPlaying)
                Simulate();
            Host.EndFrame();
        }

        /// <summary>Unity logs an exception, and the next frame comes anyway.</summary>
        static void Do(Action action)
        {
            try
            {
                action();
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
        }

        /// <summary>In place of SimulationSystem. A mod can stop the time, or have it pass faster.</summary>
        void Simulate()
        {
            m_Update.Update(SystemUpdatePhase.PreSimulation);
            m_Owed += m_Simulation.selectedSpeed;
            for (int step = 0; m_Owed >= 1; step++, m_Owed--)
            {
                SetFrameIndex(m_Simulation.frameIndex + 1);
                m_Update.Update(SystemUpdatePhase.GameSimulation, m_Simulation.frameIndex, step);
            }
            m_Update.Update(SystemUpdatePhase.PostSimulation);
        }

        /// <summary>What SimulationSystem does when a city has loaded.</summary>
        public void StartTime()
        {
            Hidden.Set(m_Simulation, "m_IsLoading", false);
            m_Simulation.selectedSpeed = 1;
        }

        public void SetFrameIndex(uint frame) => s_SetFrame.Invoke(m_Simulation, new object[] { frame });
    }
}
