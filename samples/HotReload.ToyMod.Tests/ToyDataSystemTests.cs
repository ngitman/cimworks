// Copyright (c) 2026 Nicholas Gitman
// SPDX-License-Identifier: MIT (see samples/LICENSE). Copy freely into your own mods.

using Colossal.Assertions;
using Colossal.TestFramework;
using Unity.Entities;

namespace HotReload.ToyMod.Tests
{
    /// <summary>Tests of the sample mod's logic. `cimworks test` runs them without the game.</summary>
    public class ToyDataSystemTests
    {
        // Every test gets a new object of this class, and with it an empty world. Cimworks disposes the world afterwards.
        readonly World m_World = new World("Test");

        [Test]
        public void SumsAllMarkers()
        {
            ToyDataSystem system = m_World.GetOrCreateSystemManaged<ToyDataSystem>();
            AddMarker(2);
            AddMarker(3);

            system.Update();

            Assert.AreEqual(5, system.Sum);
        }

        [Test]
        public void EveryClickAddsAMarker()
        {
            ToyDataSystem system = m_World.GetOrCreateSystemManaged<ToyDataSystem>();

            system.Click();
            system.Click();
            system.Update();

            Assert.AreEqual(2, system.Clicks);
            Assert.AreEqual(2, system.Sum);
        }

        void AddMarker(int value)
        {
            Entity entity = m_World.EntityManager.CreateEntity(typeof(ToyMarker));
            m_World.EntityManager.SetComponentData(entity, new ToyMarker { Value = value });
        }
    }
}
