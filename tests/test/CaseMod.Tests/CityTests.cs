// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.IO;
using System.Linq;
using Cimworks;
using Colossal.Assertions;
using Colossal.TestFramework;
using Game.Areas;
using Game.Buildings;
using Game.Citizens;
using Game.City;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;

namespace CaseMod.Tests
{
    /// <summary>Test cities, from src/Cimworks.TestCity. All of these pass, but for one that can't run.</summary>
    public class CityTests
    {
        [Test]
        public void IsAsInItsFile()
        {
            TestCity city = TestCity.Load("village");

            Assert.AreEqual(new DateTime(2030, 4, 1, 7, 0, 0), city.Date);
            Assert.AreEqual(123456, city.EntityManager.GetComponentData<PlayerMoney>(city.System<CitySystem>().City).money);
            Assert.AreEqual(30, HouseholdsIn(city, "Old Town"));
            Assert.AreEqual(10, HouseholdsIn(city, "Harbour"));
        }

        /// <summary>As its OnLoad says: a system that runs in each step of the simulation, and a key.</summary>
        [Test]
        public void RunsTheMod()
        {
            TestCity city = TestCity.Load("village");
            city.Run(3);
            Assert.AreEqual(71, city.System<CensusSystem>().Adults);
            Assert.AreEqual(3, city.System<CensusSystem>().Times);
            Assert.AreEqual("<Keyboard>/q", Mod.Settings.Key.path);
            Assert.IsTrue(Mod.Settings.GetAction(Settings.kCount).enabled);
            Assert.IsTrue(Mod.HasWaited);
        }

        [Test]
        public void SavesAndLoads()
        {
            TestCity city = TestCity.Load("village");
            city.Run(5);
            city.SkipTo(2031, 2, hour: 12);
            World before = city.World;

            city = city.SaveAndLoad();

            Assert.IsFalse(before.IsCreated);
            Assert.AreEqual(5, city.System<CensusSystem>().Times);
            Assert.AreEqual(new DateTime(2031, 2, 1, 12, 0, 0), city.Date);
            Assert.AreEqual(10, HouseholdsIn(city, "Harbour"));
            Console.WriteLine($"Harbour is {city.District("Harbour")}"); // run.sh compares two runs
        }

        /// <summary>A system that can't start has subscribed to the game's events by then, and nobody cancels that.</summary>
        [Test]
        public void ForgetsWhatFailedBefore()
        {
            Assert.Throws<NullReferenceException>(() => new World("Test").GetOrCreateSystemManaged<TimeSystem>());
            TestCity.Empty();
        }

        [Test]
        public void ExplainsAMistake()
        {
            Assert.Contains(Assert.Throws<InvalidDataException>(() => TestCity.Load("misspelled")).Message, "there is no \"housholds\". There are name, households, ");
            Assert.Contains(Assert.Throws<FileNotFoundException>(() => TestCity.Load("nowhere")).Message, "village");
        }

        [Test]
        public void IsSkippedWithoutItsSave() => TestCity.Load("elsewhere");

        /// <summary>run.sh names a city that was saved in the game on this PC, if there is one.</summary>
        [Test]
        public void LoadsAPlayersCity()
        {
            if (!(Environment.GetEnvironmentVariable("SAVE") is string save))
                return;
            File.WriteAllText("players.json", $"{{ \"save\": \"{save}\", \"money\": 5 }}");
            Environment.SetEnvironmentVariable("CIMWORKS_CITIES", Directory.GetCurrentDirectory());
            TestCity city = TestCity.Load("players");
            Assert.AreEqual(5, city.EntityManager.GetComponentData<PlayerMoney>(city.System<CitySystem>().City).money);
            city.Run(16);
            Assert.GreaterOrEqual(city.System<CensusSystem>().Adults, 1);
        }

        static int HouseholdsIn(TestCity city, string name)
        {
            Entity district = city.District(name);
            using EntityQuery households = city.EntityManager.CreateEntityQuery(typeof(Household), typeof(PropertyRenter));
            using NativeArray<PropertyRenter> homes = households.ToComponentDataArray<PropertyRenter>(Allocator.Temp);
            return homes.Count(home => city.EntityManager.GetComponentData<CurrentDistrict>(home.m_Property).m_District == district);
        }
    }
}
