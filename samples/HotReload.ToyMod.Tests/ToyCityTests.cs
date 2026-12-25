// Copyright (c) 2026 Nicholas Gitman
// SPDX-License-Identifier: MIT (see samples/LICENSE). Copy freely into your own mods.

using Cimworks;
using Colossal.Assertions;
using Colossal.TestFramework;

namespace HotReload.ToyMod.Tests
{
    /// <summary>Tests in a city. The game's own systems run in it, and the mod as its OnLoad sets it up. Still without the game.</summary>
    public class ToyCityTests
    {
        [Test]
        public void ClicksAreSavedWithTheCity()
        {
            TestCity city = TestCity.Empty();
            city.System<ToyDataSystem>().Click();
            city.System<ToyDataSystem>().Click();

            city = city.SaveAndLoad();

            Assert.AreEqual(2, city.System<ToyDataSystem>().Clicks);
        }
    }
}
