// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using Colossal.Assertions;
using Colossal.TestFramework;
using Unity.Collections.LowLevel.Unsafe;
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

        [Test]
        public unsafe void Crash()
        {
            if (s_Case == "crash")
                UnsafeUtility.MemClear((void*)0x7000000000, 1000);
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
