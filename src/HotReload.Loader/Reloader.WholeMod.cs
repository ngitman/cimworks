// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using Colossal.IO.AssetDatabase;
using Colossal.Serialization.Entities;
using Colossal.UI.Binding;
using Game;
using Game.SceneFlow;
using Unity.Entities;

namespace HotReload
{
    /// <summary>
    /// Reloading an ordinary mod, which the game loaded from its Mods folder: its own DLL and the other DLLs it brings along.
    /// A newer build replaces its systems and everything they use; ModSplitter keeps the types that can't change where they
    /// are, and StateCarrier the data. The mod's IMod isn't run again. The systems that OnLoad schedules are read from its code.
    /// </summary>
    sealed partial class Reloader
    {
        /// <summary>One version of a mod's code.</summary>
        sealed class Build
        {
            public string Name;
            public BuildTypes Types;
            public List<ModSplitter.Scheduled> Schedule;
            /// <summary>Every DLL of the mod as it was built, by name.</summary>
            public Dictionary<string, byte[]> Images;
            /// <summary>The files it came from; none for the version from startup.</summary>
            public List<string> Files = new List<string>();
        }

        sealed class WholeMod
        {
            public string Name;
            public Dictionary<string, Assembly> Startup;
            public Dictionary<string, DllFile> StartupFiles;
            /// <summary>Every assembly of the mod so far, from any build.</summary>
            public readonly ConcurrentDictionary<Assembly, string> Assemblies = new ConcurrentDictionary<Assembly, string>();
            public Build First;
            /// <summary>What runs now. Null if nothing could be started.</summary>
            public Build Current;
            /// <summary>What was said about the last build, to say only what is new.</summary>
            public List<string> Notes = new List<string>();
        }

        static readonly MethodInfo[] s_Scheduling = typeof(UpdateSystem).GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .Where(m => m.IsGenericMethodDefinition).ToArray();

        readonly Dictionary<string, WholeMod> m_WholeMods = new Dictionary<string, WholeMod>(StringComparer.OrdinalIgnoreCase);
        SavedSystems m_SavedSystems;

        /// <summary>Call every frame.</summary>
        public void Tick()
        {
            m_SavedSystems?.Refresh(false);
            if (!(m_Ended.ClearNext(DateTime.UtcNow, out int cleared, out List<Exception> problems) is string build))
                return;
            Mod.Log.InfoFormat("Cleared the static data of {0}: {1} field(s)", build, cleared);
            Report(problems, "Clearing the static data of {0} threw", build);
        }

        /// <returns>The names of the mod's DLLs, whether or not they were reloaded.</returns>
        IEnumerable<string> ReloadWholeMod(DllFile file, IReadOnlyDictionary<string, DllFile> builds, ICollection<string> changed, bool fresh)
        {
            var timer = Stopwatch.StartNew();
            if (!m_WholeMods.TryGetValue(file.Name, out WholeMod mod))
            {
                string problem;
                try { mod = FindStartupCopy(file.Name, out problem); }
                catch (Exception e) when (e is NotSupportedException || e is IOException) { (mod, problem) = (null, e.Message); }
                if (mod == null)
                {
                    if (changed.Contains(file.FileName))
                        Problem(null, $"Not reloading {file.FileName}: {problem}. The running version is unchanged.");
                    return file.Uses;
                }
                m_WholeMods[file.Name] = mod;
            }
            List<ModSplitter.Dll> dlls = ModDlls.Choose(mod.Name, builds, mod.StartupFiles, fresh);
            List<string> names = dlls.Select(d => d.Name).ToList();
            List<string> files = names.Where(builds.ContainsKey).Select(n => builds[n].FileName).ToList();
            if (!files.Concat(mod.Current?.Files ?? new List<string>()).Any(changed.Contains))
                return names;

            // Everything that can be checked is checked before the running version is touched.
            string suffix = $".hot{++m_Generation}";
            ModSplitter.Result split;
            try { split = ModSplitter.Split(dlls, suffix, Path.GetDirectoryName(typeof(UpdateSystem).Assembly.Location)); }
            catch (Exception e)
            {
                Problem(e, $"Not reloading {mod.Name}: {e.Message}. The running version is unchanged.");
                return names;
            }
            if (split.NeedsRestart.Count > 0)
            {
                const int kShown = 4;
                string rest = split.NeedsRestart.Count > kShown ? $"; and {split.NeedsRestart.Count - kShown} more (see HotReload.log)" : "";
                Mod.Log.WarnFormat("{0} needs a game restart:\n  {1}", mod.Name, string.Join("\n  ", split.NeedsRestart));
                Problem(null, $"{mod.Name} needs a game restart: {string.Join("; ", split.NeedsRestart.Take(kShown))}{rest}. The running version is unchanged.");
                return names;
            }

            Build next = Load(mod, dlls, split, suffix, files);
            Build old = mod.Current;
            var changedInCode = new HashSet<(string, string)>();
            foreach (var dll in next.Images)
                if (old != null && old.Images.TryGetValue(dll.Key, out byte[] before) && !before.SequenceEqual(dll.Value))
                    changedInCode.UnionWith(FieldInitializers.Changed(before, dll.Value));

            Swap(mod, next, fresh, changedInCode, out Swapped swapped, out Exception failure);
            foreach (string note in split.Notes.Except(mod.Notes).Concat(swapped.Notes))
            {
                Mod.Log.WarnFormat("{0}: {1}", mod.Name, note);
                m_Outcome.Lines.Add(note);
            }
            mod.Notes = split.Notes;
            if (failure != null)
            {
                Exception cause = Unwrap(failure);
                Mod.Log.ErrorFormat(cause, "Hot reload of {0} as {1} failed; {2}", mod.Name, next.Name, swapped.Summary);
                Problem(null, $"Hot reload of {mod.Name} failed: {cause.GetType().Name}: {cause.Message}{SourceOf(cause)} "
                    + (mod.Current != null ? "Went back to the previous version." : "The previous version failed to start again too; restart the game."));
                return names;
            }
            Mod.Log.InfoFormat("Reloaded {0} as {1} in {2} ms: {3}; DLLs: {4}; kept from startup: {5}", mod.Name, next.Name, timer.ElapsedMilliseconds,
                swapped.Summary, string.Join(", ", split.Dlls.Select(d => d.Name)),
                string.Join(", ", split.Dlls.SelectMany(d => d.Pinned.Keys).Where(k => !k.Contains("<"))));
            Success($"Reloaded {mod.Name}{(fresh ? " from scratch" : "")} ({timer.ElapsedMilliseconds} ms)");
            return names;
        }

        /// <summary>The hot DLL is gone: run the version the game started with again. False if it wasn't an ordinary mod's.</summary>
        bool UnloadWholeMod(string file)
        {
            WholeMod mod = m_WholeMods.Values.FirstOrDefault(m => string.Equals(m.Name + ".dll", file, StringComparison.OrdinalIgnoreCase));
            if (mod == null)
                return false;
            if (mod.Current == mod.First || mod.Current == null || !mod.Current.Files.Contains(file, StringComparer.OrdinalIgnoreCase))
                return true;
            Swap(mod, mod.First, false, new HashSet<(string, string)>(), out Swapped swapped, out Exception failure);
            foreach (string note in swapped.Notes)
                Mod.Log.WarnFormat("{0}: {1}", mod.Name, note);
            if (failure == null)
            {
                Mod.Log.InfoFormat("{0} is back to the version from startup: {1}", mod.Name, swapped.Summary);
                m_Notify($"{mod.Name}: back to the version from startup");
            }
            else
                Mod.Loud.ErrorFormat(Unwrap(failure), "{0}: the version from startup failed to start again; restart the game.", mod.Name);
            return true;
        }

        WholeMod FindStartupCopy(string name, out string problem)
        {
            problem = SavedSystems.Problem;
            if (problem != null)
                return null;
            var mod = new WholeMod { Name = name, Startup = new Dictionary<string, Assembly>(), StartupFiles = new Dictionary<string, DllFile>() };
            string wrong = null;
            void Add(ExecutableAsset asset, bool isMain)
            {
                // Of a library that several mods bring along, the game loads one copy for all.
                asset = isMain ? asset : asset?.GetUniqueVersionAsset();
                if (asset?.assembly == null || !isMain && asset.isMod || mod.Startup.ContainsKey(asset.name))
                    return;
                if (!File.Exists(asset.path))
                    wrong = $"the version the game loaded at startup wasn't found at {asset.path}";
                else
                {
                    DllFile file = DllFile.Read(asset.path);
                    if (file.Id != asset.assembly.ManifestModule.ModuleVersionId)
                        wrong = $"{asset.path} was replaced while the game was running, so there is nothing to compare the new build with. Restart the game";
                    mod.Startup[asset.name] = asset.assembly;
                    mod.StartupFiles[asset.name] = file;
                    foreach (ExecutableAsset used in asset.references.Values)
                        Add(used, false);
                }
            }
            Add(AssetOf(name), true);
            problem = wrong;
            if (wrong != null)
                return null;

            m_SavedSystems = m_SavedSystems ?? new SavedSystems(World);
            foreach (var dll in mod.Startup)
                m_LatestByOriginalName[dll.Key] = dll.Value; // in a reloaded build, these names mean the startup copies
            Dictionary<string, byte[]> images = mod.StartupFiles.ToDictionary(f => f.Key, f => f.Value.Image);
            mod.Current = mod.First = new Build
            {
                Name = name,
                Types = new BuildTypes(mod.Assemblies, mod.Startup),
                Schedule = ModSplitter.ScheduleOf(name, images),
                Images = images,
            };
            return mod;
        }

        Build Load(WholeMod mod, List<ModSplitter.Dll> dlls, ModSplitter.Result split, string suffix, List<string> files)
        {
            var types = new BuildTypes(mod.Assemblies, mod.Startup);
            foreach (ModSplitter.HotDll dll in split.Dlls)
            {
                Assembly assembly = dll.Symbols != null ? Assembly.Load(dll.Image, dll.Symbols) : Assembly.Load(dll.Image);
                m_LatestByOriginalName[dll.HotName] = assembly;
                types.Replace(dll.Name, assembly, new HashSet<string>(dll.Pinned.Keys));
            }
            return new Build { Name = mod.Name + suffix, Types = types, Schedule = split.Schedule, Images = dlls.ToDictionary(d => d.Name, d => d.Image), Files = files };
        }

        struct Swapped
        {
            public string Summary;
            public List<string> Notes;
        }

        /// <summary>Stops the running version and starts another. If that one throws, the running version is started again.</summary>
        void Swap(WholeMod mod, Build next, bool fresh, HashSet<(string, string)> changedInCode, out Swapped swapped, out Exception failure)
        {
            World.EntityManager.CompleteAllTrackedJobs();
            Build old = mod.Current;
            BuildTypes before = (old ?? mod.First).Types;
            List<ComponentSystemBase> systems = SystemsOf(mod);
            var ran = new HashSet<(string, string)>(systems.Select(s => (before.DllOf(s.GetType()), s.GetType().FullName)));
            int bindingsBefore = CountBindings();
            StateCarrier state = fresh ? new StateCarrier(before) : new StateCarrier(before, systems.Where(s => !next.Types.Runs(s.GetType())),
                before.Assemblies.SelectMany(BuildTypes.In).Where(t => before.Runs(t) && !next.Types.Runs(t)));
            UiHandover ui = UiHandover.Capture(SnapshotBindings());
            Type tool = PutToolAway(type => Ends(mod, type, next));
            int stopped = Stop(mod, next);
            Report(state.PutBack(), "Putting back data that {0} had cleared at the end threw", mod.Name);
            ui?.OldBuildRemoved(SnapshotBindings());
            int bindingsAfterStop = CountBindings();

            bool runs = TryStart(mod, next, old, ran, state, changedInCode, out StateCarrier.Writer data, out failure);
            if (!runs && old != null)
            {
                Report(state.PutBack(), "Putting back data of {0} for the previous version threw", mod.Name);
                runs = TryStart(mod, old, old, ran, state, new HashSet<(string, string)>(), out data, out Exception again);
                if (!runs)
                    Mod.Log.ErrorFormat(Unwrap(again), "Going back to the previous version of {0} failed", mod.Name);
            }
            if (runs)
                TakeTool(tool, mod.Current.Types.Now);
            foreach (Build build in new[] { old, next })
                if (build != null && build != mod.Current && build != mod.First)
                    m_Ended.Add(build.Types.Replaced.Select(r => r.Hot), type => mod.Current?.Types.Now(type));
            string page = RefreshUi(runs ? ui : null);
            swapped = new Swapped
            {
                Summary = $"stopped {stopped} system(s), {SystemsOf(mod).Count} running; bindings {bindingsBefore} -> {bindingsAfterStop} -> {CountBindings()}; "
                    + $"{page}; {data.Carried} value(s) kept",
                Notes = failure == null ? data.Notes.ToList() : new List<string>(),
            };
        }

        List<ComponentSystemBase> SystemsOf(WholeMod mod)
        {
            var result = new List<ComponentSystemBase>();
            foreach (ComponentSystemBase system in World.Systems)
                if (mod.Assemblies.ContainsKey(system.GetType().Assembly))
                    result.Add(system);
            return result;
        }

        static bool Ends(WholeMod mod, Type type, Build next) => mod.Assemblies.ContainsKey(type.Assembly) && !next.Types.Runs(type);

        /// <summary>Stops everything of the mod that isn't part of the next build. The IMod and other classes that stay go on.</summary>
        int Stop(WholeMod mod, Build next)
        {
            List<ComponentSystemBase> systems = SystemsOf(mod).Where(s => Ends(mod, s.GetType(), next)).ToList();
            Destroy(systems);
            // Objects of the version from startup may have been made by OnLoad, which isn't run again.
            var left = new LeftBehind(type => Ends(mod, type, next), type => mod.Startup.ContainsValue(type.Assembly));
            IEnumerable<Type> staying = mod.Startup.Values.SelectMany(BuildTypes.In).Where(t => !t.ContainsGenericParameters && next.Types.Runs(t));
            CleanUp(mod.Current?.Name ?? mod.Name, left, LeftBehind.Places(World).Concat(staying));
            if (mod.Current != null)
                foreach ((Assembly hot, _) in mod.Current.Types.Replaced)
                    m_SavedSystems.Stopped(hot);
            mod.Current = null;
            return systems.Count;
        }

        /// <summary>Starts a build's systems. On an exception, removes what it had started.</summary>
        /// <param name="before">The build that ran before.</param>
        /// <param name="ran">The systems that ran in it, so that ones OnLoad had skipped stay skipped.</param>
        bool TryStart(WholeMod mod, Build build, Build before, HashSet<(string, string)> ran, StateCarrier state, HashSet<(string, string)> changedInCode,
            out StateCarrier.Writer data, out Exception failure)
        {
            failure = null;
            List<IBinding> bindingsBefore = SnapshotBindings();
            mod.Current = build;
            data = state.For(build.Types, changedInCode);
            try
            {
                foreach ((Assembly hot, Assembly startup) in build.Types.Replaced)
                    if (startup != null)
                        m_SavedSystems.Running(hot, startup);
                data.WriteStatics();

                List<ComponentSystemBase> running = SystemsOf(mod);
                var runningTypes = new HashSet<Type>(running.Select(s => s.GetType()));
                var known = new HashSet<(string, string)>(before?.Schedule.Select(s => s.System) ?? Enumerable.Empty<(string, string)>());
                foreach (ModSplitter.Scheduled scheduled in build.Schedule)
                {
                    // A system of the game that OnLoad had put into another phase is still there.
                    if (!build.Types.Has(scheduled.System.Dll) || runningTypes.Contains(build.Types.Find(scheduled.System.Dll, scheduled.System.Name)))
                        continue;
                    // Systems behind an "if" in OnLoad: only those that ran before, or that are new in this build.
                    if (!known.Contains(scheduled.System) || ran.Contains(scheduled.System))
                        Schedule(build, scheduled);
                }
                // Systems that nothing schedules, created by other code of the mod.
                foreach ((string dll, string name) in ran.Where(s => !known.Contains(s)))
                    if (build.Types.Find(dll, name) is Type type)
                        World.GetOrCreateSystemManaged(type);

                List<ComponentSystemBase> started = SystemsOf(mod).Except(running).ToList();
                data.WriteSystems(started);
                GameManager gameManager = GameManager.instance;
                if (gameManager != null && gameManager.gameMode.IsGameOrEditor() && s_OnGameLoadingComplete != null)
                {
                    Purpose purpose = gameManager.gameMode.IsEditor() ? Purpose.LoadMap : Purpose.LoadGame;
                    data.KeepThrough(() =>
                    {
                        foreach (GameSystemBase system in started.OfType<GameSystemBase>())
                            s_OnGameLoadingComplete.Invoke(system, new object[] { purpose, gameManager.gameMode });
                    });
                    data.WriteSystems(started);
                }
                m_SavedSystems.Refresh(true);
                return true;
            }
            catch (Exception e)
            {
                failure = e;
                Stop(mod, before ?? mod.First);
                RemoveBindingsAddedSince(bindingsBefore);
                return false;
            }
        }

        void Schedule(Build build, ModSplitter.Scheduled scheduled)
        {
            Type Find((string Dll, string Name) type) => build.Types.Has(type.Dll)
                ? build.Types.Find(type.Dll, type.Name) ?? throw new TypeLoadException($"{type.Name} isn't in {type.Dll}")
                : Type.GetType($"{type.Name}, {type.Dll}", true);
            var types = new List<Type> { Find(scheduled.System) };
            if (scheduled.Other != null)
                types.Add(Find(scheduled.Other.Value));
            object[] arguments = scheduled.Phase >= 0 ? new object[] { (SystemUpdatePhase)scheduled.Phase } : new object[0];
            MethodInfo method = s_Scheduling.First(m => m.Name == scheduled.Method && m.GetGenericArguments().Length == types.Count
                && m.GetParameters().Length == arguments.Length);
            method.MakeGenericMethod(types.ToArray()).Invoke(m_UpdateSystem, arguments);
        }
    }
}
