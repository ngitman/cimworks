// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using Colossal.IO.AssetDatabase;
using Colossal.Serialization.Entities;
using Game;
using Game.Areas;
using Game.Common;
using Game.Modding;
using Game.Serialization;
using Game.Simulation;
using Game.UI;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Purpose = Colossal.Serialization.Entities.Purpose;

namespace Cimworks
{
    /// <summary>
    /// A city for a test: the game's own systems, and the mod as its OnLoad sets it up, without the game itself.
    /// <c>cimworks test</c> adds this class to every test project. A test has one city at a time.
    /// </summary>
    public sealed class TestCity
    {
        const int kMonths = 12; // a year in the game has twelve days, one for each month

        static readonly Colossal.Hash128 s_Id = new Colossal.Hash128(1, 2, 3, 4); // without one, a mod may take the city for no city
        static TestCity s_Last;

        readonly bool m_HasAllPrefabs;
        readonly GameLoop m_Loop;
        readonly List<IMod> m_Mods = new List<IMod>();
        readonly bool m_IsReady;

        /// <summary>The world with the game's systems and the mod's.</summary>
        public World World { get; }

        /// <summary>For the city's entities and their components.</summary>
        public EntityManager EntityManager => World.EntityManager;

        /// <summary>The year, the month and the time of day in the city. The day is always the first of the month.</summary>
        public DateTime Date
        {
            get
            {
                DateTime now = System<TimeSystem>().GetCurrentDateTime();
                return new DateTime(now.Year, now.DayOfYear, 1, now.Hour, now.Minute, 0);
            }
        }

        /// <summary>A new city, where nobody lives yet. It is June 2021, 7:00.</summary>
        public static TestCity Empty() => new TestCity(new CityFile(), null);

        /// <summary>The city from <c>Cities/(name).json</c>, or a saved one, <c>Cities/(name).cok</c>, next to the tests' project file.</summary>
        public static TestCity Load(string name)
        {
            string folder = Environment.GetEnvironmentVariable("CIMWORKS_CITIES"), path = Path.Combine(folder, name);
            if (File.Exists(path + ".json"))
            {
                CityFile file = CityFile.Read(path + ".json");
                file.AllPrefabs |= file.Save != null; // a player builds with all of them
                return new TestCity(file, file.Save == null ? null : SavedCity.Find(file.Save, folder));
            }
            if (File.Exists(path + SavedCity.Extension))
                return new TestCity(new CityFile { AllPrefabs = true }, path + SavedCity.Extension);
            string[] there = !Directory.Exists(folder) ? Array.Empty<string>()
                : Directory.GetFiles(folder).Where(f => Path.GetExtension(f) == ".json" || Path.GetExtension(f) == SavedCity.Extension).Select(Path.GetFileNameWithoutExtension).ToArray();
            throw new FileNotFoundException($"There is no city \"{name}\". It would be {path}.json." + (there.Length == 0 ? "" : $" There are {string.Join(", ", there)}."));
        }

        /// <param name="file">What to add to the city.</param>
        /// <param name="save">The file of a saved city, or null for a new one.</param>
        TestCity(CityFile file, string save)
        {
            End();
            s_Last = this;
            m_HasAllPrefabs = file.AllPrefabs;
            Host.StartFrame(0, GameLoop.kFramesPerSecond);
            Hidden.Field(typeof(RandomSeed), "m_Random").SetValue(null, new Unity.Mathematics.Random(1)); // the game takes the time of day
            Host.SettingUp(true);
            StandInInput.Install();
            World = GameWorld.Create(file.AllPrefabs);
            m_Loop = new GameLoop(World);

            var builder = World.GetOrCreateSystemManaged<CityBuilder>();
            builder.Plan(file);
            Host.SettingUp(false);
            foreach (Type type in ModTypes())
            {
                var mod = (IMod)FormatterServices.GetUninitializedObject(type); // as the game does it
                m_Mods.Add(mod);
                mod.OnLoad(System<UpdateSystem>());
            }
            Host.SettingUp(true);
            m_Loop.Frame(isPlaying: false); // the main menu, where the game prepares the prefabs
            StandInManager.Raise("onWorldReady");

            Purpose purpose = save == null ? Purpose.NewGame : Purpose.LoadGame;
            System<TimeSystem>().startingYear = TimeData.kDefaultStartingYear; // from the menu, in the game
            StandInManager.EnterGame();
            StandInManager.Raise("onGamePreload", purpose, GameMode.Game);
            var load = System<LoadGameSystem>();
            load.dataDescriptor = save == null ? AsyncReadDescriptor.Invalid : SavedCity.Open(save);
            load.context = new Context(purpose, Game.Version.current, s_Id);
            Finish(load.RunOnce());
            if (builder.Problem != null)
                ExceptionDispatchInfo.Capture(builder.Problem).Throw();
            StandInManager.Raise("onGameLoadingComplete", purpose, GameMode.Game);
            m_Loop.StartTime();
            m_IsReady = true;
            Host.SettingUp(false);
        }

        /// <summary>The mods in this run.</summary>
        static IEnumerable<Type> ModTypes()
        {
            string game = Path.GetDirectoryName(typeof(GameSystemBase).Assembly.Location);
            return AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && a.GetReferencedAssemblies().Any(r => r.Name == "Game") && Path.GetDirectoryName(a.Location) != game)
                .SelectMany(a => a.GetTypes()).Where(t => typeof(IMod).IsAssignableFrom(t) && !t.IsAbstract);
        }

        /// <summary>The game saves and loads in a frame, and says so when it's done.</summary>
        void Finish(Task task)
        {
            for (int i = 0; i < 10 && !task.IsCompleted; i++)
                m_Loop.Frame(isPlaying: false);
            if (!task.IsCompleted)
                throw new InvalidOperationException("The game's code couldn't load or save this city.");
            task.GetAwaiter().GetResult();
        }

        /// <summary>Lets time pass: so many frames of the game, of which a second has 60. All systems run, the mod's and the game's.</summary>
        public void Run(int frames = 1)
        {
            for (; frames > 0; frames--)
                m_Loop.Frame(isPlaying: true);
        }

        /// <summary>
        /// Moves the clock forward. Nothing happens in the time between, and systems see the new date when the city runs again.
        /// </summary>
        public void SkipTo(int year, int month, int hour = 0)
        {
            var simulation = System<SimulationSystem>();
            using EntityQuery query = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<TimeData>());
            TimeData time = TimeData.GetSingleton(query);
            double perDay = TimeSystem.kTicksPerDay, aBit = 1e-5; // the game's own, against rounding down to the hour before
            double now = (simulation.frameIndex - time.m_FirstFrame) / perDay + time.TimeOffset;
            double then = (year - time.m_StartingYear) * kMonths + month - 1 - time.m_StartingMonth + hour / 24.0 + aBit;
            if (then < now - aBit)
                throw new ArgumentException($"It is {Date:yyyy-MM, H:mm} in the city already, and time only goes forward.");
            m_Loop.SetFrameIndex(simulation.frameIndex + (uint)Math.Ceiling(Math.Max(0, then - now) * perDay));
            System<TimeSystem>().Update();
        }

        /// <summary>One of the mod's systems, or of the game's.</summary>
        public T System<T>() where T : ComponentSystemBase
        {
            string name = typeof(T).Name;
            return GameWorld.IsStandIn(typeof(T)) ? throw new InvalidOperationException($"{name} can't work without the running game. Other systems only find an empty stand-in for it.")
                : World.GetExistingSystemManaged<T>() ?? throw new InvalidOperationException($"{name} isn't in the city. Neither the game nor the mod's OnLoad has added it.");
        }

        /// <summary>The district with the name that the city file, or the player, has given it.</summary>
        public Entity District(string name)
        {
            var names = System<NameSystem>();
            using EntityQuery query = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<District>());
            using NativeArray<Entity> districts = query.ToEntityArray(Allocator.Temp);
            var known = new List<string>();
            foreach (Entity district in districts)
                if (names.TryGetCustomName(district, out string found))
                    if (found == name)
                        return district;
                    else
                        known.Add(found);
            throw new KeyNotFoundException($"There is no district \"{name}\"." + (known.Count == 0 ? "" : $" There are {string.Join(", ", known)}."));
        }

        /// <summary>
        /// Saves the city and loads it again, as if the game had been closed in between: with a new world and a new mod. Go on
        /// with the city that this returns.
        /// </summary>
        public TestCity SaveAndLoad()
        {
            string path = Path.GetTempFileName();
            using (FileStream file = File.Create(path))
            {
                var save = System<SaveGameSystem>();
                save.stream = file;
                save.context = new Context(Purpose.SaveGame, Game.Version.current, s_Id);
                Finish(save.RunOnce());
            }
            return new TestCity(new CityFile { AllPrefabs = m_HasAllPrefabs }, path);
        }

        internal static bool IsInUse() => s_Last != null;

        /// <summary>Also after a test, by src/Cimworks.TestRunner. The mods go first, as when the game is closed.</summary>
        internal static void End()
        {
            TestCity city = s_Last;
            if (city == null)
                return;
            s_Last = null;
            try
            {
                foreach (IMod mod in Enumerable.Reverse(city.m_Mods))
                    mod.OnDispose();
            }
            finally
            {
                Host.SettingUp(true); // or rather down, but what the game logs matters as little
                if (city.World?.IsCreated == true)
                    GameWorld.Dispose(city.World);
                StandInInput.Remove();
                StandInManager.Remove();
                Host.SettingUp(!city.m_IsReady);
            }
        }
    }
}
