// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later

// What a stopped build leaves behind. Checks that the loader finds the places in this version of the game, and takes out
// that build's things and no others. The game's objects are made without running their constructors, which need the game.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Colossal.Core;
using Colossal.UI.Binding;
using Game;
using Game.Input;
using Game.Prefabs;
using Game.SceneFlow;
using Game.Serialization;
using Game.Tools;
using Game.UI.InGame;
using HotReload;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine.InputSystem;

static class Program
{
    const BindingFlags kAny = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    static bool s_Failed;

    static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
        {
            string path = Path.Combine(args[0], new AssemblyName(e.Name).Name + ".dll");
            return File.Exists(path) ? Assembly.LoadFrom(path) : null;
        };
        foreach (Action check in new Action[] { LoadEvents, Tools, InfoPanel, KeyActions, FromStartup, Updaters, UiLibrary, ForgottenMemory })
        {
            try { check(); }
            catch (Exception e) { Is(check.Method.Name + " threw " + e, false); }
        }
        Console.WriteLine(s_Failed ? "FAILED" : "ALL PASS");
        return s_Failed ? 1 : 0;
    }

    static void Is(string what, bool good)
    {
        s_Failed |= !good;
        Console.WriteLine($"{(good ? "PASS" : "FAIL")} {what}");
    }

    static T New<T>() => (T)FormatterServices.GetUninitializedObject(typeof(T));
    static FieldInfo Field(object owner, string name) => (owner as Type ?? owner.GetType()).GetField(name, kAny) ?? throw new MissingFieldException(owner.ToString(), name);
    static object Get(object owner, string name) => Field(owner, name).GetValue(owner is Type ? null : owner);
    static void Set(object owner, string name, object value) => Field(owner, name).SetValue(owner is Type ? null : owner, value);

    static LeftBehind Remove(object place, bool startup = false)
    {
        var left = new LeftBehind(type => type.Namespace == "Ended", _ => startup);
        left.RemoveFrom(new[] { place });
        left.Problems.ForEach(p => Is("no exceptions, but " + p, false));
        return left;
    }

    /// <summary>A system whose OnCreate threw stays subscribed to these.</summary>
    static void LoadEvents()
    {
        foreach ((Type type, string name, string handler) in new[]
        {
            (typeof(GameManager), "onWorldReady", "WorldReady"),
            (typeof(GameManager), "onGamePreload", "GamePreload"),
            (typeof(GameManager), "onGameLoadingComplete", "GameLoadingComplete"),
            (typeof(LoadGameSystem), "onOnSaveGameLoaded", "GameLoaded"),
            (typeof(UnityEngine.Application), "focusChanged", "FocusChanged"),
        })
        {
            object owner = Field(type, name).IsStatic ? type : FormatterServices.GetUninitializedObject(type);
            Delegate Subscribe(object system) => Delegate.CreateDelegate(Field(type, name).FieldType, system, typeof(GameSystemBase).GetMethod(handler, kAny));
            Delegate stays = Subscribe(New<Stays.System>());
            Set(owner, name, Delegate.Combine(Subscribe(New<Ended.System>()), stays, Subscribe(New<Ended.System>())));
            Remove(owner);
            bool good = Equals(Get(owner, name), stays);
            Set(owner, name, Subscribe(New<Ended.System>()));
            Remove(owner);
            Is($"{type.Name}.{name}", good && Get(owner, name) == null);
        }
    }

    static void Tools()
    {
        var game = New<ToolSystem>();
        ToolBaseSystem ended = New<Ended.Tool>(), stays = New<Stays.Tool>();
        Set(game, "m_Tools", new List<ToolBaseSystem> { ended, stays });
        Set(game, "m_ActiveTool", stays);
        Set(game, "m_LastTool", ended);
        game.EventToolChanged += New<Ended.Tool>().OnToolChanged;
        LeftBehind left = Remove(game);
        Is("a tool goes from the list, and as the one from the last frame", game.tools.Single() == stays && Get(game, "m_LastTool") == null && game.activeTool == stays);
        Is("an event that is a plain field", game.EventToolChanged == null);
        Is("says what it was", left.Removed.OrderBy(r => r).SequenceEqual(new[] { "ToolSystem.EventToolChanged: Tool.OnToolChanged", "ToolSystem.m_LastTool: Tool", "ToolSystem.m_Tools: Tool" }));
    }

    static void InfoPanel()
    {
        var game = New<SelectedInfoUISystem>();
        string[] lists = { "m_TopSections", "m_MiddleSections", "m_BottomSections" };
        foreach (string list in lists)
            Set(game, list, new List<ISectionSource> { New<Stays.Section>(), New<Ended.Section>() });
        Remove(game);
        Is("sections of the info panel", lists.All(list => ((List<ISectionSource>)Get(game, list)).Single() is Stays.Section));
    }

    static void KeyActions()
    {
        Is("key actions are built like the one here", typeof(ProxyAction).GetEvent("onInteraction").EventHandlerType == Field(typeof(ProxyAction), "m_OnInteraction").FieldType);
        var key = new Stays.Key();
        key.onInteraction += New<Ended.System>().OnKey;
        bool was = key.IsListening;
        Remove(key);
        Is("a key action that nobody uses any more stops listening", was && !key.IsListening);
    }

    /// <summary>OnLoad isn't run again, so what it made with classes of the version from startup goes on.</summary>
    static void FromStartup()
    {
        var game = New<ToolSystem>();
        var system = New<Ended.System>();
        Action<ToolBaseSystem> madeByOnLoad = new Ended.Helper().OnToolChanged;
        game.EventToolChanged += madeByOnLoad;
        game.EventToolChanged += new Ended.Helper { System = system }.OnToolChanged;
        game.EventToolChanged += system.Lambda();
        Remove(game, startup: true);
        Is("of the version from startup, only what has to do with a system goes", Equals(game.EventToolChanged, madeByOnLoad));
        Remove(game);
        Is("of the others, everything", game.EventToolChanged == null);
    }

    static void Updaters()
    {
        var updaters = (IDictionary)Get(typeof(MainThreadDispatcher), "m_Updaters");
        MainThreadDispatcher.RegisterUpdater((Action)new Ended.Helper().Update);
        MainThreadDispatcher.RegisterUpdater((Func<bool>)new Ended.Helper().IsDone);
        Guid stays = MainThreadDispatcher.RegisterUpdater((Action)KeyActions);
        new LeftBehind(type => type.Namespace == "Ended", _ => false).RemoveUpdaters();
        Is("functions that the game calls every frame", updaters.Keys.Cast<Guid>().Single() == stays);
    }

    static void UiLibrary()
    {
        var view = New<cohtml.Net.View>();
        GC.SuppressFinalize(view);
        Set(view, "m_Binder", FormatterServices.GetUninitializedObject(Field(view, "m_Binder").FieldType));
        object binder = Get(view, "m_Binder");
        GC.SuppressFinalize(binder);
        Is("no list yet", UiHandlers.ForgetRemoved(view) == -1);
        var handlers = (IList)Activator.CreateInstance(Field(binder, "Callbacks").FieldType);
        Set(binder, "Callbacks", handlers);
        ValueBinding<int> removed = new ValueBinding<int>("case", "removed", 0), shown = new ValueBinding<int>("case", "shown", 0);
        typeof(BindingBase).GetField("<view>k__BackingField", kAny).SetValue(shown, view);
        foreach (Action handler in new Action[] { removed.Detach, shown.Detach, Tools })
            handlers.Add(binder.GetType().GetMethod("CreateCallback", kAny).Invoke(binder, new object[] { handler }));
        object[] before = handlers.Cast<object>().ToArray();
        int forgotten = UiHandlers.ForgetRemoved(view);
        Is("the UI library lets go of a removed binding, and nothing moves up", forgotten == 1 && handlers.Count == 3
            && ((Delegate)handlers[0]).Target == null && handlers[1] == before[1] && handlers[2] == before[2]);
        ((Delegate)handlers[0]).DynamicInvoke(0);
        Is("only once", UiHandlers.ForgetRemoved(view) == 0);
    }

    static unsafe void ForgottenMemory()
    {
        NativeArray<int> Memory(Allocator allocator) => NativeArrayUnsafeUtility.ConvertExistingDataToNativeArray<int>((void*)8, 1, allocator);
        var system = New<Ended.System>();
        (system.Forgotten, system.ForOneFrame) = (Memory(Allocator.Persistent), Memory(Allocator.TempJob));
        Set(system, "Unknown", Memory(Allocator.Persistent));
        Is("native memory that OnDestroy forgot", global::HotReload.NativeMemory.LeftIn(system).SequenceEqual(new[] { "System.Forgotten" }));
    }
}

namespace Ended
{
    class System : GameSystemBase
    {
        public NativeArray<int> Forgotten, Disposed, ForOneFrame;
        public readonly NativeArray<int> Unknown; // Dispose can't say so in a readonly field
        protected override void OnUpdate() { }
        public void OnKey(ProxyAction action, InputActionPhase phase) { }
        public global::System.Action<ToolBaseSystem> Lambda() => _ => OnUpdate();
    }

    class Helper
    {
        public System System;
        public void OnToolChanged(ToolBaseSystem tool) { }
        public void Update() { }
        public bool IsDone() => false;
    }

    class Tool : Stays.Tool { public void OnToolChanged(ToolBaseSystem tool) { } }
    class Section : Stays.Section { }
}

namespace Stays
{
    class System : GameSystemBase { protected override void OnUpdate() { } }

    class Tool : ToolBaseSystem
    {
        public override string toolID => "tool";
        public override PrefabBase GetPrefab() => null;
        public override bool TrySetPrefab(PrefabBase prefab) => false;
    }

    /// <summary>Like ProxyAction, whose own source of keys needs the game.</summary>
    class Key
    {
        global::System.Action<ProxyAction, InputActionPhase> m_OnInteraction;
        public bool IsListening;
        public event global::System.Action<ProxyAction, InputActionPhase> onInteraction
        {
            add { m_OnInteraction += value; IsListening = true; }
            remove { m_OnInteraction -= value; IsListening = m_OnInteraction != null; }
        }
    }

    class Section : InfoSectionBase
    {
        protected override string group => "section";
        protected override void Reset() { }
        protected override void OnProcess() { }
        public override void OnWriteProperties(IJsonWriter writer) { }
    }
}
