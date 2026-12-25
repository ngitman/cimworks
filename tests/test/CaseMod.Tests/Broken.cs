// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using Cimworks;
using Colossal.Assertions;
using Colossal.TestFramework;
using Game;
using Game.Citizens;
using Unity.Collections;
using Unity.Entities;

namespace CaseMod.Tests
{
    /// <summary>What can go wrong in a test. Only run.sh asks for it, through the variable CASE.</summary>
    public class Broken
    {
        static readonly string s_Case = Environment.GetEnvironmentVariable("CASE");

        readonly World m_World = new World("Test");

        [Test]
        public void Assertion()
        {
            if (s_Case == "fail")
                Assert.AreEqual(2, 1 + 2); // fails in an assertion
        }

        [Test]
        public void System()
        {
            if (s_Case == "fail")
                m_World.GetOrCreateSystemManaged<BrokenSystem>().Update();
        }

        [Test]
        public void Job()
        {
            BrokenSystem system = m_World.GetOrCreateSystemManaged<BrokenSystem>();
            system.InJob = true;
            if (s_Case == "fail")
                system.Update();
        }

        /// <summary>A group goes on after an exception in one of its systems, so it never gets back to the test.</summary>
        [Test]
        public void SystemInGroup()
        {
            var group = m_World.GetOrCreateSystemManaged<SimulationSystemGroup>();
            group.AddSystemToUpdateList(m_World.GetOrCreateSystemManaged<BrokenSystem>());
            if (s_Case == "fail")
                group.Update();
        }

        /// <summary>The same in the game's own loop.</summary>
        [Test]
        public void SystemInCity()
        {
            if (s_Case != "fail")
                return;
            TestCity city = TestCity.Empty();
            city.System<UpdateSystem>().UpdateAt<BrokenSystem>(SystemUpdatePhase.GameSimulation);
            city.Run(3);
        }

        [Test]
        public void Crash()
        {
            if (s_Case == "crash")
                BrokenSystem.WriteTooFar();
        }

        /// <summary>A job of the game can't find what the mod has made up.</summary>
        [Test]
        public void CrashInGame()
        {
            if (s_Case != "nonsense")
                return;
            TestCity city = TestCity.Load("village");
            foreach (Entity household in city.EntityManager.CreateEntityQuery(typeof(HouseholdCitizen)).ToEntityArray(Allocator.Temp))
                city.EntityManager.GetBuffer<HouseholdCitizen>(household).Add(new HouseholdCitizen(new Entity { Index = 100_000_000, Version = 1 }));
            city.Run(300);
        }

        [Test]
        public void Exit()
        {
            if (s_Case == "exit")
                Environment.Exit(0);
        }

#if BROKEN_BUILD
        int m_Number = "text";
#endif
    }
}
