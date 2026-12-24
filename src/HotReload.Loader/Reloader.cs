// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Colossal.IO.AssetDatabase;
using Colossal.Mono.Cecil;
using Colossal.Mono.Cecil.Cil;
using Colossal.Serialization.Entities;
using Colossal.UI.Binding;
using Game;
using Game.Modding;
using Game.SceneFlow;
using Game.Simulation;
using Game.Tools;
using Game.UI.InGame;
using Unity.Entities;

namespace HotReload
{
    /// <summary>
    /// Swaps new builds in without restarting the game. An ordinary mod, which the game loaded from its Mods folder, is in
    /// Reloader.WholeMod.cs. Here: separate hot modules (a DLL holding IMod + systems + UI systems, but no component types
    /// and no serialized systems) that only the loader loads. Order for one:
    /// 1 pause, 2 tear down old systems and bindings, 3 load the renamed assembly,
    /// 4 create the new systems via the module's own IMod.OnLoad, 5 reload the UI page, 6 resume.
    /// </summary>
    internal sealed partial class Reloader
    {
        /// <summary>What a reload did, for whoever sent the build.</summary>
        public sealed class Outcome
        {
            public bool Worked = true;
            public readonly List<string> Lines = new List<string>();
        }

        sealed class HotModule
        {
            /// <summary>Its file name.</summary>
            public string Key;
            public string OriginalName;
            /// <summary>The generation's assembly name, e.g. ElectionAtlas.Hot.hot3.</summary>
            public string Name;
            public Assembly Assembly;
            /// <summary>The DLL as built (not renamed). Kept so a failed reload can bring this build back.</summary>
            public byte[] Image;
            /// <summary>The .pdb as built, or null if there was none.</summary>
            public byte[] Symbols;
            public readonly List<IMod> Mods = new List<IMod>();
        }

        // Types that must never live in a hot module (see docs/spike-findings.md):
        // component types get a new TypeIndex per load and orphan existing entity data;
        // serialized types are written to saves by assembly-qualified name.
        static readonly string[] s_ForbiddenInterfaces =
        {
            "Unity.Entities.IComponentData",
            "Unity.Entities.IBufferElementData",
            "Unity.Entities.ISharedComponentData",
            "Unity.Entities.ICleanupComponentData",
            "Unity.Entities.ICleanupBufferElementData",
            "Unity.Entities.ICleanupSharedComponentData",
            "Unity.Entities.ISystem",
            "Colossal.Serialization.Entities.ISerializable",
            "Colossal.Serialization.Entities.IDefaultSerializable",
            "Colossal.Serialization.Entities.IJobSerializable",
        };

        // UpdateSystem has no public way to unschedule a system; these are its private lists.
        static readonly FieldInfo s_Systems = typeof(UpdateSystem).GetField("m_Systems", BindingFlags.Instance | BindingFlags.NonPublic);
        static readonly FieldInfo s_RefMap = typeof(UpdateSystem).GetField("m_RefMap", BindingFlags.Instance | BindingFlags.NonPublic);
        static readonly FieldInfo s_GpuSystems = typeof(UpdateSystem).GetField("m_GPUSystems", BindingFlags.Instance | BindingFlags.NonPublic);
        static readonly FieldInfo s_IsDirty = typeof(UpdateSystem).GetField("m_IsDirty", BindingFlags.Instance | BindingFlags.NonPublic);
        static readonly FieldInfo s_DataSystem = typeof(UpdateSystem).GetNestedType("SystemData", BindingFlags.NonPublic)
            ?.GetField("m_System", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        static readonly MethodInfo s_OnGameLoadingComplete = typeof(GameSystemBase).GetMethod(
            "OnGameLoadingComplete", BindingFlags.Instance | BindingFlags.NonPublic);

        readonly UpdateSystem m_UpdateSystem;
        readonly Dictionary<string, HotModule> m_Modules = new Dictionary<string, HotModule>(StringComparer.OrdinalIgnoreCase);
        /// <summary>What a reference to each of these names means: the newest hot module, or a mod's DLL from startup.</summary>
        readonly Dictionary<string, Assembly> m_LatestByOriginalName = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);
        readonly Action<string> m_Notify;
        readonly EndedBuilds m_Ended = new EndedBuilds();
        readonly HashSet<string> m_NotDisposed = new HashSet<string>();
        int m_Generation;
        Outcome m_Outcome = new Outcome();

        public Reloader(UpdateSystem updateSystem, Action<string> notify)
        {
            if (s_Systems == null || s_RefMap == null || s_IsDirty == null || s_DataSystem == null)
                throw new InvalidOperationException("Game.UpdateSystem's private layout changed; this loader needs updating for this game version.");
            m_UpdateSystem = updateSystem;
            m_Notify = notify;
            AppDomain.CurrentDomain.AssemblyResolve += ResolveHotReference;
        }

        World World => m_UpdateSystem.World;

        /// <summary>Swaps in a build of a mod that the game has loaded, sent by `cimworks dev`.</summary>
        /// <param name="files">The mod's own DLL and the others that were built with it.</param>
        /// <param name="unreadable">Names of files that aren't .NET assemblies.</param>
        /// <param name="fresh">Don't keep the mod's data.</param>
        public Outcome ReloadMod(IReadOnlyList<DllFile> files, IReadOnlyCollection<string> unreadable, bool fresh) => WhilePaused(() =>
        {
            foreach (string file in unreadable)
                Problem(null, $"Not loading {file}: it isn't a .NET assembly. The running version is unchanged.");
            Dictionary<string, DllFile> builds = ByName(files);
            List<DllFile> mods = builds.Values.Where(f => AssetOf(f.Name) != null).ToList();
            if (mods.Count == 0 && unreadable.Count == 0)
                Problem(null, $"The game hasn't loaded this mod ({string.Join(", ", builds.Keys)}), so there is nothing to replace. Quit the game, build the mod and start again.");
            foreach (DllFile file in mods)
                Guarded(file, () => ReloadWholeMod(file, builds, files.Select(f => f.FileName).ToList(), fresh));
        });

        /// <summary>Swaps in every build among the files that changed in the hot folder.</summary>
        /// <param name="files">All DLLs that are there, so that a mod can be put together from several.</param>
        /// <param name="unreadable">Names of files that aren't .NET assemblies.</param>
        /// <param name="changed">Names of the files that are new, different or gone.</param>
        /// <param name="leftovers">
        /// Names of files from before the game started. Separate hot modules are only ever loaded from the hot folder, but of an
        /// ordinary mod, the copy that the game has just loaded from Mods is the newer one.
        /// </param>
        public Outcome Reload(IReadOnlyList<DllFile> files, IEnumerable<string> unreadable, ICollection<string> changed, ICollection<string> leftovers) => WhilePaused(() =>
        {
            foreach (string file in unreadable.Where(changed.Contains))
                Problem(null, $"Not loading {file}: it isn't a .NET assembly. The running version is unchanged.");
            Dictionary<string, DllFile> builds = ByName(files);
            List<DllFile> mods = files.Where(f => AssetOf(f.Name) != null).ToList();
            var done = new HashSet<string>(mods.Select(f => f.Name), StringComparer.OrdinalIgnoreCase);
            foreach (DllFile file in mods.Where(f => changed.Contains(f.FileName) && leftovers.Contains(f.FileName)))
                Mod.Log.InfoFormat("Ignoring {0} in the hot folder: it is from before the game started, which loaded that mod from Mods", file.FileName);
            foreach (DllFile file in mods)
                Guarded(file, () => done.UnionWith(ReloadWholeMod(file, builds, changed.Except(leftovers).ToList(), false)));
            foreach (DllFile file in files.Where(f => changed.Contains(f.FileName) && !done.Contains(f.Name)))
            {
                if (IsLoadedLibrary(file.Name))
                    Mod.Log.InfoFormat("Leaving {0} alone: it belongs to a mod, and that mod's own DLL isn't there with it", file.FileName);
                else
                    Guarded(file, () => ReloadModule(file));
            }
        });

        static Dictionary<string, DllFile> ByName(IEnumerable<DllFile> files)
        {
            var builds = new Dictionary<string, DllFile>(StringComparer.OrdinalIgnoreCase);
            foreach (DllFile file in files.OrderBy(f => Path.GetFileNameWithoutExtension(f.FileName) == f.Name ? 0 : 1)) // before "MyMod - Copy.dll"
                if (!builds.ContainsKey(file.Name))
                    builds.Add(file.Name, file);
            return builds;
        }

        Outcome WhilePaused(Action reload)
        {
            m_Outcome = new Outcome();
            var simulation = World.GetExistingSystemManaged<SimulationSystem>();
            float speed = simulation != null ? simulation.selectedSpeed : 0f;
            if (simulation != null)
                simulation.selectedSpeed = 0f; // 1. pause
            try { reload(); }
            finally
            {
                if (simulation != null)
                    simulation.selectedSpeed = speed; // 6. resume
            }
            return m_Outcome;
        }

        void Guarded(DllFile file, Action reload)
        {
            try { reload(); }
            catch (Exception e) { Problem(e, $"Hot reload of {file.FileName} failed unexpectedly: {e.Message}"); }
        }

        /// <summary>Tells the developer right away, in the game and wherever the build came from.</summary>
        void Problem(Exception e, string text)
        {
            if (e != null)
                Mod.Loud.ErrorFormat(e, "{0}", text);
            else
                Mod.Loud.ErrorFormat("{0}", text);
            m_Outcome.Worked = false;
            m_Outcome.Lines.Add(text);
        }

        void Success(string text)
        {
            m_Notify(text);
            m_Outcome.Lines.Insert(0, text);
        }

        void ReloadModule(DllFile dll)
        {
            var timer = Stopwatch.StartNew();
            string path = dll.FileName, file = dll.FileName;
            (byte[] image, byte[] symbols) = (dll.Image, dll.Symbols);
            // Validate and rename before touching the running module, so a bad build leaves it working.
            string newName = NextName(path);
            RenamedModule renamed = Rename(image, symbols, newName, out string originalName, out List<string> problems);
            if (problems.Count > 0)
            {
                Problem(null, $"Not loading {file}: {string.Join("; ", problems)}. The running version is unchanged.");
                return;
            }

            World.EntityManager.CompleteAllTrackedJobs();
            int bindingsBefore = CountBindings();
            m_Modules.TryGetValue(path, out HotModule old);
            UiHandover ui = old != null ? UiHandover.Capture(SnapshotBindings()) : null;
            Type tool = old != null ? PutToolAway(type => type.Assembly == old.Assembly) : null;
            int destroyed = old != null ? Teardown(old) : 0; // 2.
            ui?.OldBuildRemoved(SnapshotBindings());
            int bindingsAfterTeardown = CountBindings();

            HotModule module = TryLoad(path, originalName, newName, renamed, image, symbols, out Exception failure); // 3. + 4.
            if (module == null)
            {
                // The new build threw while loading and has been torn down. Bring the last good build back.
                string outcome = "Nothing is loaded for it now.";
                if (old != null)
                {
                    string backName = NextName(path);
                    HotModule back = TryLoad(path, old.OriginalName, backName, Rename(old.Image, old.Symbols, backName, out _, out _),
                        old.Image, old.Symbols, out Exception backFailure);
                    if (back != null)
                    {
                        outcome = $"Rolled back to the previous build ({old.Name}, now loaded as {backName}).";
                        TakeTool(tool, type => back.Assembly.GetType(type.FullName));
                    }
                    else
                    {
                        ui = null;
                        outcome = "The previous build failed to load again too, so nothing is loaded for it now.";
                        Mod.Log.ErrorFormat(Unwrap(backFailure), "Rolling {0} back to {1} failed", file, old.Name);
                    }
                }
                RefreshUi(ui);
                Exception cause = Unwrap(failure);
                Mod.Log.ErrorFormat(cause, "Hot reload of {0} as {1} failed; bindings {2}", file, newName,
                    $"{bindingsBefore} -> {bindingsAfterTeardown} -> {CountBindings()}");
                Problem(null, $"Hot reload of {file} failed: {cause.GetType().Name}: {cause.Message}{SourceOf(cause)} {outcome}");
                return;
            }
            int created = SystemsOf(module.Assembly).Count;
            TakeTool(tool, type => module.Assembly.GetType(type.FullName));

            string page = RefreshUi(ui); // 5.

            Mod.Log.InfoFormat("Reloaded {0} as {1} in {2} ms: destroyed {3} system(s), created {4}; bindings {5}; {6}",
                file, newName, timer.ElapsedMilliseconds, destroyed, created,
                $"{bindingsBefore} -> {bindingsAfterTeardown} -> {CountBindings()}", page);
            Success(old != null ? $"Reloaded {originalName} ({timer.ElapsedMilliseconds} ms)" : $"Loaded {originalName}");
        }

        /// <summary>
        /// Loads one generation. If anything throws (Assembly.Load, an IMod.OnLoad, a system's OnCreate, or the
        /// OnGameLoadingComplete replay), tears down whatever it had created and returns null.
        /// </summary>
        HotModule TryLoad(string path, string originalName, string name, RenamedModule renamed, byte[] image, byte[] symbols,
            out Exception failure)
        {
            failure = null;
            m_LatestByOriginalName.TryGetValue(originalName, out Assembly previousLatest);
            List<IBinding> bindingsBefore = SnapshotBindings();
            try
            {
                HotModule module = Load(path, originalName, renamed);
                module.Name = name;
                module.Image = image;
                module.Symbols = symbols;
                return module;
            }
            catch (Exception e)
            {
                failure = e;
                if (m_Modules.TryGetValue(path, out HotModule partial))
                    Teardown(partial);
                // A system whose OnCreate threw is dropped by Entities without OnDestroy, so a UI system that had
                // already added bindings never removes them. Remove whatever this load added and left behind.
                int stray = RemoveBindingsAddedSince(bindingsBefore);
                if (stray > 0)
                    Mod.Log.WarnFormat("Removed {0} binding(s) that the failed load of {1} left registered", stray, name);
                // Other hot modules must not resolve their references to the broken generation.
                if (previousLatest != null)
                    m_LatestByOriginalName[originalName] = previousLatest;
                else
                    m_LatestByOriginalName.Remove(originalName);
                return null;
            }
        }

        /// <summary>The mod of this name, if the game itself loaded it at startup. Its list also has the other DLLs that mods bring along.</summary>
        static ExecutableAsset AssetOf(string assemblyName)
        {
            var manager = GameManager.instance?.modManager;
            if (manager == null)
                return null;
            foreach (var mod in manager)
                if (mod.isLoaded && mod.asset != null && mod.asset.isMod && string.Equals(mod.asset.name, assemblyName, StringComparison.OrdinalIgnoreCase))
                    return mod.asset;
            return null;
        }

        static bool IsLoadedLibrary(string assemblyName) =>
            AppDomain.CurrentDomain.GetAssemblies().Any(a => string.Equals(a.GetName().Name, assemblyName, StringComparison.OrdinalIgnoreCase));

        string NextName(string path) => $"{Path.GetFileNameWithoutExtension(path)}.hot{++m_Generation}";

        /// <summary>" (File.cs:12)" for the innermost frame with line numbers, or an empty string.</summary>
        static string SourceOf(Exception e)
        {
            foreach (StackFrame frame in new StackTrace(e, true).GetFrames() ?? new StackFrame[0])
                if (!string.IsNullOrEmpty(frame.GetFileName()))
                    return $" ({Path.GetFileName(frame.GetFileName())}:{frame.GetFileLineNumber()})";
            return "";
        }

        static Exception Unwrap(Exception e) => e is TargetInvocationException t && t.InnerException != null ? t.InnerException : e;

        /// <summary>A DLL was taken out of the hot folder.</summary>
        public void Unload(string path)
        {
            if (UnloadWholeMod(path) || !m_Modules.TryGetValue(path, out HotModule module))
                return;
            World.EntityManager.CompleteAllTrackedJobs();
            int bindingsBefore = CountBindings();
            int destroyed = Teardown(module);
            RefreshUi(null);
            Mod.Log.InfoFormat("Unloaded {0}: destroyed {1} system(s); bindings {2} -> {3}",
                Path.GetFileName(path), destroyed, bindingsBefore, CountBindings());
            m_Notify($"Unloaded {module.OriginalName}");
        }

        public void UnloadAll()
        {
            foreach (string key in m_Modules.Keys.ToList())
                Teardown(m_Modules[key]);
        }

        HotModule Load(string path, string originalName, RenamedModule renamed)
        {
            // Same call the game uses for every mod (ExecutableAsset.LoadAssemblyImpl). The old
            // assembly stays in memory: Mono cannot unload it.
            Assembly assembly = renamed.Symbols != null ? Assembly.Load(renamed.Image, renamed.Symbols) : Assembly.Load(renamed.Image);
            m_LatestByOriginalName[originalName] = assembly;
            var module = new HotModule { Key = path, OriginalName = originalName, Assembly = assembly };
            m_Modules[path] = module; // tracked before OnLoad, so a throw there is still torn down next time

            foreach (Type type in BuildTypes.In(assembly))
            {
                if (!type.IsClass || type.IsAbstract || !typeof(IMod).IsAssignableFrom(type))
                    continue;
                // Same construction as Game.Modding.ModManager.ModInfo.Load: no constructor call.
                var mod = (IMod)FormatterServices.GetUninitializedObject(type);
                module.Mods.Add(mod);
                mod.OnLoad(m_UpdateSystem);
            }

            // Systems created mid-game missed this session's load events. Replay the one most mods
            // use to initialise. OnGameLoaded needs the save's serialization context, so it is not replayed.
            GameManager gameManager = GameManager.instance;
            if (gameManager != null && gameManager.gameMode.IsGameOrEditor() && s_OnGameLoadingComplete != null)
            {
                Purpose purpose = gameManager.gameMode.IsEditor() ? Purpose.LoadMap : Purpose.LoadGame;
                foreach (GameSystemBase system in SystemsOf(assembly).OfType<GameSystemBase>())
                    s_OnGameLoadingComplete.Invoke(system, new object[] { purpose, gameManager.gameMode });
            }
            return module;
        }

        int Teardown(HotModule module)
        {
            foreach (IMod mod in module.Mods)
            {
                try { mod.OnDispose(); }
                catch (Exception e) { Mod.Log.ErrorFormat(e, "OnDispose of {0} threw", mod.GetType().FullName); }
            }

            // At quit the world may already be gone (the game destroys it after disposing mods); its systems
            // went with it, so there is nothing left to unschedule or destroy.
            World world = m_UpdateSystem.World;
            if (world == null || !world.IsCreated)
            {
                m_Modules.Remove(module.Key);
                return 0;
            }

            // Every system whose type comes from this module's assembly, including ones created lazily.
            List<ComponentSystemBase> doomed = SystemsOf(module.Assembly);
            Destroy(doomed);
            CleanUp(module.Name ?? module.OriginalName, new LeftBehind(type => type.Assembly == module.Assembly, _ => false), LeftBehind.Places(world));
            m_Modules.Remove(module.Key);
            m_Ended.Add(new[] { module.Assembly }, type => m_Modules.TryGetValue(module.Key, out HotModule now) ? now.Assembly.GetType(type.FullName) : null);
            return doomed.Count;
        }

        static void CleanUp(string name, LeftBehind left, IEnumerable<object> places)
        {
            left.RemoveFrom(places);
            left.RemoveUpdaters();
            if (left.Removed.Count > 0)
                Mod.Log.InfoFormat("Took out of the game what {0} had left there:\n  {1}", name, string.Join("\n  ", left.Removed.Distinct()));
            Report(left.Problems, "Taking something of {0} out of the game threw", name);
        }

        static void Report(List<Exception> problems, string format, string name)
        {
            foreach (Exception e in problems.Take(5))
                Mod.Log.ErrorFormat(Unwrap(e), format, name);
        }

        /// <summary>
        /// The game calls the selected tool every frame, so one that is about to go away is put away first, as if the player had
        /// switched to another. Returns its class, to select its successor.
        /// </summary>
        Type PutToolAway(Func<Type, bool> wentAway)
        {
            Type selected = World.GetExistingSystemManaged<ToolSystem>()?.activeTool?.GetType();
            if (selected == null || !wentAway(selected))
                return null;
            Select(World.GetExistingSystemManaged<DefaultToolSystem>());
            return selected;
        }

        void TakeTool(Type tool, Func<Type, Type> now)
        {
            if (tool != null && now(tool) is Type successor && World.GetExistingSystemManaged(successor) is ToolBaseSystem started)
                Select(started);
        }

        void Select(ToolBaseSystem tool)
        {
            try { World.GetExistingSystemManaged<ToolSystem>().activeTool = tool; }
            catch (Exception e) { Mod.Log.ErrorFormat(e, "Something that listens to the selected tool threw"); }
        }

        void Destroy(List<ComponentSystemBase> doomed)
        {
            if (doomed.Count == 0)
                return;
            Unschedule(new HashSet<ComponentSystemBase>(doomed));

            // Reverse creation order. UISystemBase.OnDestroy removes its bindings from the registry
            // (IBindingRegistry.RemoveBinding -> cohtml UnregisterFromEvent); GameSystemBase.OnDestroy
            // unsubscribes from GameManager's load events.
            for (int i = doomed.Count - 1; i >= 0; i--)
            {
                try { World.DestroySystemManaged(doomed[i]); }
                catch (Exception e) { Mod.Log.ErrorFormat(e, "Destroying {0} threw", doomed[i].GetType().FullName); }
                foreach (string field in NativeMemory.LeftIn(doomed[i]).Where(m_NotDisposed.Add))
                {
                    string note = $"{field} still has native memory after OnDestroy, which isn't collected. If the system made it, call Dispose there, or every reload leaves it behind";
                    Mod.Log.Warn(note);
                    m_Outcome.Lines.Add(note);
                }
            }
        }

        void Unschedule(HashSet<ComponentSystemBase> doomed)
        {
            var systems = (IList)s_Systems.GetValue(m_UpdateSystem);
            RemoveDoomed(systems, doomed);

            var refMap = (IDictionary)s_RefMap.GetValue(m_UpdateSystem);
            foreach (ComponentSystemBase key in refMap.Keys.Cast<ComponentSystemBase>().ToList())
            {
                if (doomed.Contains(key))
                    refMap.Remove(key);
                else
                    RemoveDoomed((IList)refMap[key], doomed);
            }

            if (s_GpuSystems?.GetValue(m_UpdateSystem) is IList gpuSystems)
            {
                for (int i = gpuSystems.Count - 1; i >= 0; i--)
                    if (gpuSystems[i] is ComponentSystemBase s && doomed.Contains(s))
                        gpuSystems.RemoveAt(i);
            }

            // Refresh() rebuilds m_Updates from m_Systems at the start of the next Update(phase).
            s_IsDirty.SetValue(m_UpdateSystem, true);
        }

        static void RemoveDoomed(IList systemData, HashSet<ComponentSystemBase> doomed)
        {
            for (int i = systemData.Count - 1; i >= 0; i--)
                if (doomed.Contains((ComponentSystemBase)s_DataSystem.GetValue(systemData[i])))
                    systemData.RemoveAt(i);
        }

        List<ComponentSystemBase> SystemsOf(Assembly assembly)
        {
            var result = new List<ComponentSystemBase>();
            foreach (ComponentSystemBase system in World.Systems)
                if (system.GetType().Assembly == assembly)
                    result.Add(system);
            return result;
        }

        /// <summary>
        /// Puts the UI page back in step with the bindings that exist now: by handing the old build's subscriptions to
        /// the new one where possible, or else by reloading the page. Returns what it did, for the log.
        /// </summary>
        string RefreshUi(UiHandover ui)
        {
            // The panel's own sections only refresh on request; a section created just now has never been asked.
            World.GetExistingSystemManaged<SelectedInfoUISystem>()?.SetDirty();

            string reason = "there was no previous build to take over from";
            if (ui != null)
            {
                try { reason = ui.TransferTo(SnapshotBindings()); }
                catch (Exception e)
                {
                    reason = "taking over its subscriptions threw";
                    Mod.Log.ErrorFormat(Unwrap(e), "Handing the UI page over to the new build threw; reloading the page instead");
                }
            }
            if (reason == null)
            {
                int forgotten = UiHandlers.ForgetRemoved(GameManager.instance.userInterface.view.View);
                return forgotten >= 0 ? $"UI page kept, {forgotten} old handler(s) let go" : "UI page kept, with its old handlers: the UI library changed";
            }
            ReloadUi();
            return $"UI page reloaded ({reason})";
        }

        static void ReloadUi()
        {
            // What Colossal.UI.UILiveReload does on a page change. On reload, cohtml raises
            // ReadyForBindings and UserInterface re-attaches every binding, so JS re-subscribes
            // to the new value bindings (a new binding starts with zero observers).
            GameManager.instance?.userInterface?.view?.View?.Reload();
        }

        static List<IBinding> SnapshotBindings() =>
            GameManager.instance?.userInterface?.bindings is CompositeBinding registry ? registry.bindings.ToList() : null;

        /// <summary>Unregisters (and detaches from the UI view) every binding that isn't in the snapshot.</summary>
        static int RemoveBindingsAddedSince(List<IBinding> snapshot)
        {
            if (snapshot == null || !(GameManager.instance?.userInterface?.bindings is CompositeBinding registry))
                return 0;
            var known = new HashSet<IBinding>(snapshot, ReferenceComparer.Instance);
            List<IBinding> stray = registry.bindings.Where(b => !known.Contains(b)).ToList();
            foreach (IBinding binding in stray)
            {
                try { registry.RemoveBinding(binding); }
                catch (Exception e) { Mod.Log.ErrorFormat(e, "Removing a stray binding threw"); }
            }
            return stray.Count;
        }

        /// <summary>Identity comparison: bindings are tracked as objects, whatever Equals they may define.</summary>
        sealed class ReferenceComparer : IEqualityComparer<IBinding>
        {
            public static readonly ReferenceComparer Instance = new ReferenceComparer();
            public bool Equals(IBinding x, IBinding y) => ReferenceEquals(x, y);
            public int GetHashCode(IBinding obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
        }

        static int CountBindings()
        {
            return GameManager.instance?.userInterface?.bindings is CompositeBinding registry ? registry.bindings.Count() : -1;
        }

        struct RenamedModule
        {
            public byte[] Image;
            public byte[] Symbols; // portable PDB matching Image, or null
        }

        static RenamedModule Rename(byte[] image, byte[] symbols, string newName, out string originalName, out List<string> problems)
        {
            if (symbols != null)
            {
                // Without the .pdb a module still works; its errors only lose their line numbers. A .pdb left over from
                // another build, or in the old Windows-only format, must not stop a reload.
                try { return RenameCore(image, symbols, newName, out originalName, out problems); }
                catch (Exception e)
                {
                    Mod.Log.WarnFormat("No line numbers for {0}: its .pdb can't be used ({1}: {2})", newName, e.GetType().Name, e.Message);
                }
            }
            return RenameCore(image, null, newName, out originalName, out problems);
        }

        static RenamedModule RenameCore(byte[] image, byte[] symbols, string newName, out string originalName, out List<string> problems)
        {
            // Mono hands back the already-loaded assembly when a byte[] load has the same name, so
            // each generation gets a unique name. That also changes the Burst hash, so a stale Burst
            // library can never run code from an older build: hot jobs run as managed code.
            problems = new List<string>();
            // Deferred, like the game's own ExecutableAsset.PostCreate: Immediate mode resolves enum
            // types inside attribute arguments and fails without a resolver. Untouched attributes
            // are written back as their original blobs, so nothing needs resolving.
            var resolver = new DefaultAssemblyResolver();
            resolver.AddSearchDirectory(Path.GetDirectoryName(typeof(UpdateSystem).Assembly.Location));
            var parameters = new ReaderParameters(ReadingMode.Deferred) { AssemblyResolver = resolver };
            if (symbols != null)
            {
                parameters.ReadSymbols = true;
                parameters.SymbolReaderProvider = new PortablePdbReaderProvider();
                parameters.SymbolStream = new MemoryStream(symbols);
            }
            using (resolver)
            using (var input = new MemoryStream(image))
            using (AssemblyDefinition definition = AssemblyDefinition.ReadAssembly(input, parameters))
            {
                originalName = definition.Name.Name;
                foreach (TypeDefinition type in definition.MainModule.GetTypes())
                {
                    foreach (InterfaceImplementation implemented in type.Interfaces)
                    {
                        string name = implemented.InterfaceType.FullName;
                        if (s_ForbiddenInterfaces.Contains(name))
                            problems.Add($"{type.FullName} implements {name}; keep it in the non-reloadable assembly");
                    }
                }
                definition.Name.Name = newName;
                definition.MainModule.Name = newName + ".dll";
                // The rewritten module gets a new id and new method numbers, so its .pdb is rewritten with it.
                using (var output = new MemoryStream())
                using (var symbolOutput = new MemoryStream())
                {
                    var writer = new WriterParameters();
                    if (symbols != null)
                    {
                        writer.WriteSymbols = true;
                        writer.SymbolWriterProvider = new PortablePdbWriterProvider();
                        writer.SymbolStream = symbolOutput;
                    }
                    definition.Write(output, writer);
                    return new RenamedModule { Image = output.ToArray(), Symbols = symbols != null ? symbolOutput.ToArray() : null };
                }
            }
        }

        Assembly ResolveHotReference(object sender, ResolveEventArgs args)
        {
            string name = new AssemblyName(args.Name).Name;
            return m_LatestByOriginalName.TryGetValue(name, out Assembly latest) ? latest : null;
        }
    }
}
