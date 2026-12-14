// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later

// A system whose OnCreate threw stays subscribed to the game's load events. Checks that GameEvents finds those events
// in this game version, and removes that system's subscriptions and no others.
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Game;
using Game.SceneFlow;
using Game.Serialization;
using HotReload;

static class Program
{
    const BindingFlags kAny = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
        {
            string path = Path.Combine(args[0], new AssemblyName(e.Name).Name + ".dll");
            return File.Exists(path) ? Assembly.LoadFrom(path) : null;
        };
        return Run();
    }

    static int Run()
    {
        bool ok = true;
        foreach ((Type type, string name, string handler) in new[]
        {
            (typeof(GameManager), "onWorldReady", "WorldReady"),
            (typeof(GameManager), "onGamePreload", "GamePreload"),
            (typeof(GameManager), "onGameLoadingComplete", "GameLoadingComplete"),
            (typeof(LoadGameSystem), "onOnSaveGameLoaded", "GameLoaded"),
            (typeof(UnityEngine.Application), "focusChanged", "FocusChanged"),
        })
        {
            FieldInfo field = type.GetField(name, kAny);
            MethodInfo method = typeof(GameSystemBase).GetMethod(handler, kAny);
            if (field == null || method == null)
            {
                Console.WriteLine($"FAIL {type.Name}.{name}: not in this game version");
                ok = false;
                continue;
            }
            object owner = field.IsStatic ? null : FormatterServices.GetUninitializedObject(type);
            Delegate Subscribe(Type system) => Delegate.CreateDelegate(field.FieldType, FormatterServices.GetUninitializedObject(system), method);
            Delegate keep = Subscribe(typeof(OtherSystem));
            field.SetValue(owner, Delegate.Combine(Subscribe(typeof(CrashedSystem)), keep, Subscribe(typeof(CrashedSystem))));
            int removed = GameEvents.RemoveFrom(type, owner, t => t == typeof(CrashedSystem));
            Delegate[] left = ((Delegate)field.GetValue(owner))?.GetInvocationList() ?? new Delegate[0];
            bool good = removed == 2 && left.Length == 1 && left[0].Target == keep.Target;
            // And when nothing else is subscribed, the event must be empty again.
            field.SetValue(owner, Subscribe(typeof(CrashedSystem)));
            good &= GameEvents.RemoveFrom(type, owner, t => t == typeof(CrashedSystem)) == 1 && field.GetValue(owner) == null;
            Console.WriteLine($"{(good ? "PASS" : "FAIL")} {type.Name}.{name}");
            ok &= good;
        }
        Console.WriteLine(ok ? "ALL PASS" : "FAILED");
        return ok ? 0 : 1;
    }

    sealed class CrashedSystem : GameSystemBase { protected override void OnUpdate() { } }
    sealed class OtherSystem : GameSystemBase { protected override void OnUpdate() { } }
}
