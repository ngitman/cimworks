// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.IO;
using Colossal.Assertions;
using Colossal.Logging;
using Colossal.PSI.Environment;
using Colossal.TestFramework;
using Unity.Entities;
using UnityEngine;

namespace CaseMod.Tests
{
    /// <summary>What `cimworks test` has to do in place of Unity. All of these pass.</summary>
    public class EngineTests
    {
        readonly World m_World = new World("Test");
        EntityManager Entities => m_World.EntityManager;
        bool m_Prepared;

        [TestPrepare]
        void Prepare()
        {
            m_Prepared = true;
            foreach (int value in new[] { 1, 2, 3 })
                Entities.AddComponentData(Entities.CreateEntity(), new Number { Value = value });
        }

        [Test]
        public void Jobs()
        {
            JobsSystem system = m_World.GetOrCreateSystemManaged<JobsSystem>();
            system.Update();
            Assert.AreEqual(45, system.For, "IJobFor");
            Assert.AreEqual(45, system.Parallel, "IJobParallelFor");
            Assert.AreEqual(45, system.Deferred, "IJobParallelForDefer");
            Assert.AreEqual(3, system.Batches, "IJobParallelForBatch");
            Assert.AreEqual(6, system.Chunks, "IJobChunk");
        }

        [Test]
        public void GeneratedCode()
        {
            GeneratedSystem system = m_World.GetOrCreateSystemManaged<GeneratedSystem>();
            system.Update();
            Assert.AreEqual(306, system.Sum);
        }

        [Test]
        public void Components()
        {
            Entity entity = Entities.CreateEntity();
            Entities.AddBuffer<Item>(entity).Add(new Item { Value = 7 });
            Entities.AddSharedComponent(entity, new Group { Value = 8 });
            Entities.AddComponentObject(entity, new Text { Value = "nine" });
            Entities.AddComponentData(entity, new Number());
            Entities.SetComponentEnabled<Number>(entity, false);

            Assert.AreEqual(7, Entities.GetBuffer<Item>(entity)[0].Value);
            Assert.AreEqual(8, Entities.GetSharedComponent<Group>(entity).Value);
            Assert.AreEqual("nine", Entities.GetComponentObject<Text>(entity).Value);
            Assert.IsFalse(Entities.IsComponentEnabled<Number>(entity));
        }

        /// <summary>Wherever the game's code or a mod looks for a place to write, it is in the folder of this test run.</summary>
        [Test]
        public void Folders()
        {
            foreach (string folder in new[]
            {
                Application.persistentDataPath, Application.temporaryCachePath, Application.dataPath, Application.streamingAssetsPath,
                Application.consoleLogPath, EnvPath.kUserDataPath, Path.GetTempPath(), Directory.GetCurrentDirectory(),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetEnvironmentVariable("CSII_USERDATAPATH"),
            })
                Assert.IsTrue(folder != null && folder.Contains("cimworks-test-"), folder ?? "no folder");
        }

        [Test]
        public void OwnWorldAndPreparation()
        {
            Assert.IsTrue(m_Prepared);
            Assert.AreEqual(1, World.All.Count);
        }

        /// <summary>A mod that catches an exception and logs it goes on, and so does its test.</summary>
        [Test]
        public void HandledException() => LogManager.GetLogger("CaseMod").Error(new InvalidOperationException("handled"), "but logged");

        [Test]
        public void ReportsWhatOnlyTheGameKnows() => Assert.AreEqual(0f, Time.deltaTime);
    }
}
