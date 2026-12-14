// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using Colossal.Serialization.Entities;
using Colossal.UI.Binding;
using Game;
using Game.SceneFlow;
using Game.UI.InGame;
using Unity.Entities;

namespace HotReload
{
    /// <summary>
    /// Reloading an ordinary mod: one project, one DLL, loaded by the game from its Mods folder. A newer build of the
    /// same DLL in the hot folder replaces its systems; ModSplitter keeps the types that can't change where they are.
    /// The mod's IMod isn't run again. The systems that OnLoad schedules are read from its code.
    /// </summary>
    sealed partial class Reloader
    {
        /// <summary>One running version of a mod's systems.</summary>
        sealed class Build
        {
            public Assembly Assembly;
            /// <summary>The DLL as built; null for the startup copy.</summary>
            public byte[] Image;
            public byte[] Symbols;
            public List<ModSplitter.Scheduled> Schedule;
        }

        sealed class WholeMod
        {
            public string Name;
            public string Folder;
            public Assembly Startup;
            public byte[] StartupImage;
            public Build StartupBuild;
            public Build Current;
            /// <summary>Reflection names of the types that stay at the startup copy.</summary>
            public HashSet<string> Pinned = new HashSet<string>();
        }

        static readonly MethodInfo[] s_Scheduling = typeof(UpdateSystem).GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .Where(m => m.IsGenericMethodDefinition).ToArray();

        readonly Dictionary<string, WholeMod> m_WholeMods = new Dictionary<string, WholeMod>(StringComparer.OrdinalIgnoreCase);
        SavedSystems m_SavedSystems;

        /// <summary>Call every frame.</summary>
        public void Tick() => m_SavedSystems?.Refresh(false);

        void ReloadWholeMod(string path, byte[] image, byte[] symbols, string name, string loadedFrom, Stopwatch timer)
        {
            string file = Path.GetFileName(path);
            if (!m_WholeMods.TryGetValue(path, out WholeMod mod))
            {
                mod = FindStartupCopy(name, loadedFrom, out string problem);
                if (mod == null)
                {
                    Mod.Loud.ErrorFormat("Not reloading {0}: {1}. The running version is unchanged.", file, problem);
                    return;
                }
            }

            // Everything that can be checked is checked before the running version is touched.
            string newName = NextName(path);
            ModSplitter.Result split;
            try { split = Split(mod, image, symbols, newName); }
            catch (Exception e)
            {
                Mod.Loud.ErrorFormat(e, "Not reloading {0}: {1}. The running version is unchanged.", file, e.Message);
                return;
            }
            if (split.NeedsRestart.Count > 0)
            {
                Mod.Loud.ErrorFormat("{0} needs a game restart: {1}. The running version is unchanged.", file, string.Join("; ", split.NeedsRestart));
                return;
            }
            foreach (string note in split.Notes)
                Mod.Log.WarnFormat("{0}: {1}", file, note);

            World.EntityManager.CompleteAllTrackedJobs();
            m_WholeMods[path] = mod;
            Build old = mod.Current;
            mod.Pinned = new HashSet<string>(split.Pinned.Keys);
            List<ComponentSystemBase> oldSystems = RunningSystems(mod);
            var oldNames = new HashSet<string>(oldSystems.Select(s => s.GetType().FullName));
            int bindingsBefore = CountBindings();
            StateCarrier state = StateCarrier.Capture(oldSystems);
            UiHandover ui = UiHandover.Capture(SnapshotBindings());
            Stop(mod);
            ui?.OldBuildRemoved(SnapshotBindings());
            int bindingsAfterStop = CountBindings();

            var build = new Build { Image = image, Symbols = symbols, Schedule = split.Schedule };
            if (!TryStart(mod, build, split.Image, split.Symbols, old, oldNames, state, out Exception failure))
            {
                string outcome = old != null && TryGoBack(path, mod, old, oldNames, state)
                    ? "Went back to the previous version." : "The previous version failed to start again too; restart the game.";
                RefreshUi(mod.Current != null ? ui : null);
                Exception cause = Unwrap(failure);
                Mod.Log.ErrorFormat(cause, "Hot reload of {0} as {1} failed; bindings {2}", file, newName,
                    $"{bindingsBefore} -> {bindingsAfterStop} -> {CountBindings()}");
                Mod.Loud.ErrorFormat("Hot reload of {0} failed: {1}: {2}{3} {4}", file, cause.GetType().Name, cause.Message, SourceOf(cause), outcome);
                return;
            }
            string page = RefreshUi(ui);
            Mod.Log.InfoFormat("Reloaded {0} as {1} in {2} ms: destroyed {3} system(s), created {4}; bindings {5}; {6}; kept from startup: {7}",
                file, newName, timer.ElapsedMilliseconds, oldSystems.Count, RunningSystems(mod).Count,
                $"{bindingsBefore} -> {bindingsAfterStop} -> {CountBindings()}", page,
                string.Join(", ", split.Pinned.Keys.Where(k => !k.Contains("<"))));
            m_Notify($"Reloaded {name} ({timer.ElapsedMilliseconds} ms)");
        }

        /// <summary>The hot DLL is gone: run the version the game started with again. False if the path isn't a whole mod.</summary>
        bool UnloadWholeMod(string path)
        {
            if (!m_WholeMods.TryGetValue(path, out WholeMod mod))
                return false;
            if (mod.Current == null || mod.Current == mod.StartupBuild)
                return true;
            World.EntityManager.CompleteAllTrackedJobs();
            List<ComponentSystemBase> systems = RunningSystems(mod);
            StateCarrier state = StateCarrier.Capture(systems);
            UiHandover ui = UiHandover.Capture(SnapshotBindings());
            Stop(mod);
            ui?.OldBuildRemoved(SnapshotBindings());
            bool back = TryGoBack(path, mod, mod.StartupBuild, new HashSet<string>(systems.Select(s => s.GetType().FullName)), state);
            RefreshUi(back ? ui : null);
            if (back)
                m_Notify($"{mod.Name}: back to the version from startup");
            else
                Mod.Loud.ErrorFormat("{0}: the version from startup failed to start again; restart the game.", mod.Name);
            return true;
        }

        WholeMod FindStartupCopy(string name, string loadedFrom, out string problem)
        {
            problem = SavedSystems.Problem;
            if (problem != null)
                return null;
            Assembly startup = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, name, StringComparison.OrdinalIgnoreCase));
            if (startup == null || !File.Exists(loadedFrom))
            {
                problem = $"the version the game loaded at startup wasn't found at {loadedFrom}";
                return null;
            }
            byte[] image = File.ReadAllBytes(loadedFrom);
            using (var definition = Colossal.Mono.Cecil.AssemblyDefinition.ReadAssembly(new MemoryStream(image)))
            {
                if (definition.MainModule.Mvid != startup.ManifestModule.ModuleVersionId)
                {
                    problem = $"{loadedFrom} was replaced while the game was running, so there is nothing to compare the new build with. Restart the game";
                    return null;
                }
            }
            m_SavedSystems = m_SavedSystems ?? new SavedSystems(World);
            // References from a reloaded build to the mod's own name mean the startup copy.
            m_LatestByOriginalName[name] = startup;
            var first = new Build { Assembly = startup, Schedule = ModSplitter.ScheduleOf(image) };
            return new WholeMod
            {
                Name = name,
                Folder = Path.GetDirectoryName(loadedFrom),
                Startup = startup,
                StartupImage = image,
                StartupBuild = first,
                Current = first,
            };
        }

        static ModSplitter.Result Split(WholeMod mod, byte[] image, byte[] symbols, string newName)
        {
            string managed = Path.GetDirectoryName(typeof(UpdateSystem).Assembly.Location);
            if (symbols != null)
            {
                try { return ModSplitter.Split(image, symbols, mod.StartupImage, newName, managed, mod.Folder); }
                catch (Exception e) when (e is Colossal.Mono.Cecil.Cil.SymbolsNotMatchingException || e is Colossal.Mono.Cecil.Cil.SymbolsNotFoundException
                    || e is BadImageFormatException)
                {
                    Mod.Log.WarnFormat("No line numbers for {0}: its .pdb can't be used ({1})", newName, e.Message);
                }
            }
            return ModSplitter.Split(image, null, mod.StartupImage, newName, managed, mod.Folder);
        }

        List<ComponentSystemBase> RunningSystems(WholeMod mod) =>
            mod.Current == null ? new List<ComponentSystemBase>()
                : SystemsOf(mod.Current.Assembly).Where(s => !mod.Pinned.Contains(s.GetType().FullName)).ToList();

        void Stop(WholeMod mod)
        {
            if (mod.Current == null)
                return;
            InfoPanel.RemoveSectionsOf(World.GetExistingSystemManaged<SelectedInfoUISystem>(), mod.Current.Assembly);
            Destroy(RunningSystems(mod));
            // The IMod and other pinned classes keep running, and so do their subscriptions.
            RemoveGameEvents(mod.Current.Assembly, type => !mod.Pinned.Contains(type.FullName));
            m_SavedSystems.Stopped(mod.Current.Assembly);
            mod.Current = null;
        }

        bool TryGoBack(string path, WholeMod mod, Build to, HashSet<string> systems, StateCarrier state)
        {
            try
            {
                byte[] image = null, symbols = null;
                if (to != mod.StartupBuild)
                {
                    ModSplitter.Result split = Split(mod, to.Image, to.Symbols, NextName(path));
                    (image, symbols) = (split.Image, split.Symbols);
                }
                if (TryStart(mod, to, image, symbols, to, systems, state, out Exception failure))
                    return true;
                Mod.Log.ErrorFormat(Unwrap(failure), "Going back to the previous version of {0} failed", mod.Name);
            }
            catch (Exception e)
            {
                Mod.Log.ErrorFormat(e, "Going back to the previous version of {0} failed", mod.Name);
            }
            return false;
        }

        /// <summary>Starts a build's systems; image is null for the startup copy. On an exception, removes what it had started.</summary>
        /// <param name="wanted">The systems that ran before, so that ones OnLoad had skipped stay skipped.</param>
        bool TryStart(WholeMod mod, Build build, byte[] image, byte[] symbols, Build previous, HashSet<string> wanted, StateCarrier state, out Exception failure)
        {
            failure = null;
            List<IBinding> bindingsBefore = SnapshotBindings();
            mod.Current = build;
            try
            {
                if (image != null)
                {
                    build.Assembly = symbols != null ? Assembly.Load(image, symbols) : Assembly.Load(image);
                    m_SavedSystems.Running(build.Assembly, mod.Startup);
                }
                var known = new HashSet<string>(previous?.Schedule.Select(s => s.System) ?? Enumerable.Empty<string>());
                foreach (ModSplitter.Scheduled scheduled in build.Schedule)
                {
                    // Systems behind an "if" in OnLoad: only those that ran before, or that are new in this build.
                    bool skipped = known.Contains(scheduled.System) && !wanted.Contains(scheduled.System);
                    if (!skipped && !mod.Pinned.Contains(scheduled.System))
                        Schedule(mod, build, scheduled);
                }
                // Systems that nothing schedules, created by other code of the mod.
                foreach (string name in wanted)
                    if (build.Assembly.GetType(name) is Type type && !mod.Pinned.Contains(name))
                        World.GetOrCreateSystemManaged(type);

                // Once before the replay, because a system may set up others from its data there, and once after it, because
                // a system may also start empty there, as for a freshly loaded city.
                List<ComponentSystemBase> systems = RunningSystems(mod);
                state.Apply(systems);
                GameManager gameManager = GameManager.instance;
                if (gameManager != null && gameManager.gameMode.IsGameOrEditor() && s_OnGameLoadingComplete != null)
                {
                    Purpose purpose = gameManager.gameMode.IsEditor() ? Purpose.LoadMap : Purpose.LoadGame;
                    foreach (GameSystemBase system in systems.OfType<GameSystemBase>())
                        s_OnGameLoadingComplete.Invoke(system, new object[] { purpose, gameManager.gameMode });
                }
                (int carried, List<string> left) = state.Apply(systems);
                if (carried > 0 || left.Count > 0)
                    Mod.Log.InfoFormat("{0}: carried {1} value(s) over{2}", mod.Name, carried,
                        left.Count > 0 ? $"; not {string.Join(", ", left)}, whose types were reloaded too" : "");
                m_SavedSystems.Refresh(true);
                return true;
            }
            catch (Exception e)
            {
                failure = e;
                if (build.Assembly != null)
                    Stop(mod);
                mod.Current = null;
                RemoveBindingsAddedSince(bindingsBefore);
                return false;
            }
        }

        void Schedule(WholeMod mod, Build build, ModSplitter.Scheduled scheduled)
        {
            Type Own(string name) => mod.Pinned.Contains(name) ? mod.Startup.GetType(name, true) : build.Assembly.GetType(name, true);
            var types = new List<Type> { Own(scheduled.System) };
            if (scheduled.Other != null)
                types.Add(scheduled.OtherAssembly == null ? Own(scheduled.Other) : Type.GetType($"{scheduled.Other}, {scheduled.OtherAssembly}", true));
            object[] arguments = scheduled.Phase >= 0 ? new object[] { (SystemUpdatePhase)scheduled.Phase } : new object[0];
            MethodInfo method = s_Scheduling.First(m => m.Name == scheduled.Method && m.GetGenericArguments().Length == types.Count
                && m.GetParameters().Length == arguments.Length);
            method.MakeGenericMethod(types.ToArray()).Invoke(m_UpdateSystem, arguments);
        }
    }
}
