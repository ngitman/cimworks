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
using Colossal.Mono.Cecil;
using Colossal.Mono.Cecil.Cil;
using Colossal.Serialization.Entities;
using Colossal.UI.Binding;
using Game;
using Game.Modding;
using Game.SceneFlow;
using Game.Simulation;
using Game.UI.InGame;
using Unity.Entities;

namespace HotReload
{
    /// <summary>
    /// Swaps one hot module (a DLL holding IMod + systems + UI systems, but no component types and
    /// no serialized systems) without restarting the game. Order:
    /// 1 pause, 2 tear down old systems and bindings, 3 load the renamed assembly,
    /// 4 create the new systems via the module's own IMod.OnLoad, 5 reload the UI page, 6 resume.
    /// </summary>
    internal sealed partial class Reloader
    {
        sealed class HotModule
        {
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
        readonly Dictionary<string, Assembly> m_LatestByOriginalName = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);
        readonly Action<string> m_Notify;
        int m_Generation;

        public Reloader(UpdateSystem updateSystem, Action<string> notify)
        {
            if (s_Systems == null || s_RefMap == null || s_IsDirty == null || s_DataSystem == null)
                throw new InvalidOperationException("Game.UpdateSystem's private layout changed; this loader needs updating for this game version.");
            m_UpdateSystem = updateSystem;
            m_Notify = notify;
            AppDomain.CurrentDomain.AssemblyResolve += ResolveHotReference;
        }

        World World => m_UpdateSystem.World;

        public void Reload(string path, byte[] image, byte[] symbols)
        {
            var timer = Stopwatch.StartNew();
            string file = Path.GetFileName(path);
            var simulation = World.GetExistingSystemManaged<SimulationSystem>();
            float speed = simulation != null ? simulation.selectedSpeed : 0f;
            if (simulation != null)
                simulation.selectedSpeed = 0f; // 1. pause
            try
            {
                // Validate and rename before touching the running module, so a bad build leaves it working.
                string newName = NextName(path);
                RenamedModule renamed;
                string originalName;
                List<string> problems;
                try
                {
                    renamed = Rename(image, symbols, newName, out originalName, out problems);
                }
                catch (Exception e)
                {
                    Mod.Loud.ErrorFormat(e, "Not loading {0}: it could not be read as a .NET assembly. The running version is unchanged.", file);
                    return;
                }
                string loadedByGame = PathOfGameLoadedMod(originalName);
                if (loadedByGame != null)
                {
                    ReloadWholeMod(path, image, symbols, originalName, loadedByGame, timer);
                    return;
                }
                if (problems.Count > 0)
                {
                    Mod.Loud.ErrorFormat("Not loading {0}: {1}. The running version is unchanged.", file, string.Join("; ", problems));
                    return;
                }

                World.EntityManager.CompleteAllTrackedJobs();
                int bindingsBefore = CountBindings();
                m_Modules.TryGetValue(path, out HotModule old);
                UiHandover ui = old != null ? UiHandover.Capture(SnapshotBindings()) : null;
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
                            outcome = $"Rolled back to the previous build ({old.Name}, now loaded as {backName}).";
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
                    Mod.Loud.ErrorFormat("Hot reload of {0} failed: {1}: {2}{3} {4}", file, cause.GetType().Name, cause.Message, SourceOf(cause), outcome);
                    return;
                }
                int created = SystemsOf(module.Assembly).Count;

                string page = RefreshUi(ui); // 5.

                Mod.Log.InfoFormat("Reloaded {0} as {1} in {2} ms: destroyed {3} system(s), created {4}; bindings {5}; {6}",
                    file, newName, timer.ElapsedMilliseconds, destroyed, created,
                    $"{bindingsBefore} -> {bindingsAfterTeardown} -> {CountBindings()}", page);
                m_Notify(old != null ? $"Reloaded {originalName} ({timer.ElapsedMilliseconds} ms)" : $"Loaded {originalName}");
            }
            catch (Exception e)
            {
                Mod.Loud.ErrorFormat(e, "Hot reload of {0} failed unexpectedly", file);
            }
            finally
            {
                if (simulation != null)
                    simulation.selectedSpeed = speed; // 6. resume
            }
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

        /// <summary>Where the game itself loaded an assembly of this name from, if it did.</summary>
        static string PathOfGameLoadedMod(string assemblyName)
        {
            var manager = GameManager.instance?.modManager;
            if (manager == null)
                return null;
            foreach (var mod in manager)
            {
                if (mod.isLoaded && mod.asset != null && string.Equals(mod.asset.name, assemblyName, StringComparison.OrdinalIgnoreCase))
                    return mod.asset.path ?? "(unknown path)";
            }
            return null;
        }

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

            foreach (Type type in LoadableTypes(assembly))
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

            int sections = InfoPanel.RemoveSectionsOf(world.GetExistingSystemManaged<SelectedInfoUISystem>(), module.Assembly);
            if (sections > 0)
                Mod.Log.InfoFormat("Took {0} section(s) of {1} out of the info panel", sections, module.Assembly.GetName().Name);

            // Every system whose type comes from this module's assembly, including ones created lazily.
            List<ComponentSystemBase> doomed = SystemsOf(module.Assembly);
            Destroy(doomed);
            RemoveGameEvents(module.Assembly, type => true);
            m_Modules.Remove(module.Key);
            return doomed.Count;
        }

        void RemoveGameEvents(Assembly assembly, Func<Type, bool> includes)
        {
            int left = GameEvents.RemoveSubscriptionsOf(World, type => type.Assembly == assembly && includes(type));
            if (left > 0)
                Mod.Log.WarnFormat("Removed {0} subscription(s) to game events that {1} left behind", left, assembly.GetName().Name);
        }

        void Destroy(List<ComponentSystemBase> doomed)
        {
            Unschedule(new HashSet<ComponentSystemBase>(doomed));

            // Reverse creation order. UISystemBase.OnDestroy removes its bindings from the registry
            // (IBindingRegistry.RemoveBinding -> cohtml UnregisterFromEvent); GameSystemBase.OnDestroy
            // unsubscribes from GameManager's load events.
            for (int i = doomed.Count - 1; i >= 0; i--)
            {
                try { World.DestroySystemManaged(doomed[i]); }
                catch (Exception e) { Mod.Log.ErrorFormat(e, "Destroying {0} threw", doomed[i].GetType().FullName); }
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
                return "UI page kept";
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

        static IEnumerable<Type> LoadableTypes(Assembly assembly)
        {
            try { return assembly.GetTypes(); }
            catch (ReflectionTypeLoadException e) { return e.Types.Where(t => t != null); }
        }

        Assembly ResolveHotReference(object sender, ResolveEventArgs args)
        {
            // A hot module referencing another hot module by its original name gets the newest generation.
            string name = new AssemblyName(args.Name).Name;
            return m_LatestByOriginalName.TryGetValue(name, out Assembly latest) ? latest : null;
        }
    }
}
