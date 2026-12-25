// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading;
using Colossal.Core;
using Colossal.IO.AssetDatabase;
using Colossal.Localization;
using Colossal.PSI.Common;
using Colossal.Serialization.Entities;
using Colossal.UI.Binding;
using Game;
using Game.Modding;
using Game.Modding.Toolchain;
using Game.SceneFlow;
using Game.Settings;
using Unity.Entities;
using UnityEngine;

namespace Cimworks
{
    /// <summary>
    /// The GameManager for a test city: what the game's systems and mods expect around them. The settings have their
    /// defaults, there are no texts, and nobody draws the UI.
    /// </summary>
    static class StandInManager
    {
        /// <summary>The runner's, for tests without a city. Nothing is in it.</summary>
        static readonly GameManager s_Empty = GameManager.instance;

        public static void Install()
        {
            // A copy, because the empty one has what makes Unity's code take it for a living object. But nobody listens to it yet:
            // a system that couldn't start in an earlier test may still listen to the empty one.
            object manager = typeof(object).GetMethod("MemberwiseClone", Hidden.kAny).Invoke(s_Empty, null);
            foreach (FieldInfo field in Events(typeof(GameManager)).Where(f => !f.IsStatic))
                field.SetValue(manager, null);
            Hidden.Set(manager, Hidden.Behind(nameof(GameManager.settings)), NewSettings());
            Hidden.Set(manager, Hidden.Behind(nameof(GameManager.localizationManager)), NewTexts());
            Hidden.Set(manager, Hidden.Behind(nameof(GameManager.userInterface)), NewUserInterface());
            Hidden.Set(manager, Hidden.Behind(nameof(GameManager.cmdLine)), Array.Empty<string>());
            Hidden.Set(manager, "m_Configuration", new GameManager.Configuration());
            Hidden.Set(manager, "m_ModManager", new ModManager(disabled: false));
            Hidden.Set(manager, "m_Cts", new CancellationTokenSource());
            Hidden.Set(manager, "m_State", GameManager.State.WorldReady);
            Hidden.Set(manager, Hidden.Behind(nameof(GameManager.gameMode)), GameMode.MainMenu);
            Use(manager);
            MainThreadDispatcher.Initialize(); // this thread is the main one
            // The options menu looks for each of these as soon as it is made, and starts other programs for that.
            ((IList)Hidden.Get(ToolchainDeployment.dependencyManager, "m_Dependencies")).Clear();
        }

        public static void EnterGame() => Hidden.Set(GameManager.instance, Hidden.Behind(nameof(GameManager.gameMode)), GameMode.Game);

        public static void Remove() => Use(s_Empty);

        /// <summary>
        /// The game has one world for as long as it runs, so nobody minds that some of its systems never cancel what they have
        /// subscribed to. Here, each would keep its whole world in memory.
        /// </summary>
        public static void ForgetWorld()
        {
            Forget(typeof(Application), null);
            Forget(typeof(PlatformManager), PlatformManager.instance);
            ((IDictionary)Hidden.Get(PlatformManager.instance, "m_Keys")).Clear();
            MainThreadDispatcher.Cleanup();
            var changes = (IList)Hidden.Get(AssetDatabase.global.onAssetDatabaseChanged, "m_Handlers");
            for (int i = changes.Count - 1; i >= 0; i--)
                if (IsOfCity((Delegate)Hidden.Get(changes[i], "Item1")))
                    changes.RemoveAt(i);
        }

        static IEnumerable<FieldInfo> Events(Type type) => type.GetFields(Hidden.kAny).Where(f => typeof(Delegate).IsAssignableFrom(f.FieldType));

        static bool IsOfCity(Delegate handler) => handler.Target is ComponentSystemBase || handler.Target is LocalizationManager;

        /// <summary>Takes what belongs to a city out of an object's events, or out of the static ones.</summary>
        static void Forget(Type type, object target)
        {
            foreach (FieldInfo field in Events(type).Where(f => f.IsStatic == (target == null)))
                if (field.GetValue(target) is Delegate all)
                    field.SetValue(target, Delegate.Combine(all.GetInvocationList().Where(one => !IsOfCity(one)).ToArray()));
        }

        static void Use(object manager) => Hidden.Field(typeof(GameManager), Hidden.Behind(nameof(GameManager.instance))).SetValue(null, manager);

        /// <summary>Tells the systems what the game tells them around the loading of a city.</summary>
        /// <param name="name">onWorldReady, onGamePreload or onGameLoadingComplete.</param>
        /// <param name="args">What the event passes on.</param>
        public static void Raise(string name, params object[] args) => ((Delegate)Hidden.Get(GameManager.instance, name))?.DynamicInvoke(args);

        static SharedSettings NewSettings()
        {
            // Without its constructor, which reads and writes the player's settings files.
            var all = (SharedSettings)FormatterServices.GetUninitializedObject(typeof(SharedSettings));
            foreach (FieldInfo field in typeof(SharedSettings).GetFields(Hidden.kAny).Where(f => typeof(Setting).IsAssignableFrom(f.FieldType)))
                field.SetValue(all, NewSetting(field.FieldType));
            return all;
        }

        /// <summary>Some look for a monitor or a keyboard when they are created. They stay empty.</summary>
        static object NewSetting(Type type)
        {
            try
            {
                return Activator.CreateInstance(type, nonPublic: true);
            }
            catch (Exception)
            {
                return FormatterServices.GetUninitializedObject(type);
            }
        }

        static LocalizationManager NewTexts()
        {
            var texts = new LocalizationManager("en-US", SystemLanguage.English, "English");
            string active = Hidden.Behind(nameof(LocalizationManager.activeDictionary));
            if (Hidden.Get(texts, active) == null)
                Hidden.Set(texts, active, Activator.CreateInstance(typeof(LocalizationDictionary), Hidden.kAny, null, new object[] { "en-US" }, null));
            return texts;
        }

        static UserInterface NewUserInterface()
        {
            var ui = (UserInterface)FormatterServices.GetUninitializedObject(typeof(UserInterface));
            Hidden.Set(ui, "m_Bindings", new CompositeBinding());
            return ui;
        }
    }
}
