// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Colossal.Core;
using Game.Input;
using Game.Modding;
using Game.SceneFlow;
using Game.Settings;
using Unity.Entities;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace HotReload
{
    /// <summary>
    /// Takes out what the game still has of a build after its systems were destroyed. The game only destroys systems when it
    /// quits, so some things are never undone: a tool stays in the list of tools, a section in the info panel. And an event
    /// handler that OnDestroy forgot goes on being called. Each of these also keeps an old system in memory.
    /// This looks through the fields of the game's systems and managers instead of having a list of names, so it also finds
    /// what a game update or another mod adds.
    /// </summary>
    sealed class LeftBehind
    {
        const BindingFlags kDeclared = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        /// <summary>Classes of Unity with events that don't belong to an object.</summary>
        static readonly Type[] s_StaticEvents = { typeof(Application), typeof(RenderPipelineManager), typeof(Camera), typeof(SceneManager) };

        /// <summary>For each class, its fields that could lead to a mod's system.</summary>
        static readonly Dictionary<Type, FieldInfo[]> s_Fields = new Dictionary<Type, FieldInfo[]>();
        static readonly FieldInfo s_Updaters = typeof(MainThreadDispatcher).GetField("m_Updaters", kDeclared);

        readonly Func<Type, bool> m_HasEnded, m_MayStay;

        /// <summary>What was taken out: where it was, and what it was.</summary>
        public readonly List<string> Removed = new List<string>();
        /// <summary>One odd place must not stop the rest.</summary>
        public readonly List<Exception> Problems = new List<Exception>();

        /// <param name="hasEnded">Whether a class is of the build that was stopped.</param>
        /// <param name="mayStay">Whether objects of such a class go on, unless they have to do with a system.</param>
        public LeftBehind(Func<Type, bool> hasEnded, Func<Type, bool> mayStay) => (m_HasEnded, m_MayStay) = (hasEnded, mayStay);

        /// <summary>Everything in the game that mods add their systems and event handlers to.</summary>
        public static IEnumerable<object> Places(World world)
        {
            foreach (ComponentSystemBase system in world.Systems)
                yield return system;
            foreach (Type type in s_StaticEvents)
                yield return type;
            if (GameManager.instance is GameManager game)
            {
                yield return game;
                yield return game.localizationManager;
                yield return game.userInterface;
                yield return game.userInterface?.view?.Listener;
                if (game.settings != null)
                    foreach (PropertyInfo settings in typeof(SharedSettings).GetProperties().Where(p => typeof(Setting).IsAssignableFrom(p.PropertyType)))
                        yield return settings.GetValue(game.settings, null);
            }
            if (typeof(ModSetting).GetProperty("instances", kDeclared)?.GetValue(null, null) is IDictionary ofMods)
                foreach (object settings in ofMods.Values)
                    yield return settings;
            if (InputManager.instance is InputManager input)
            {
                yield return input;
                foreach (ProxyAction action in input.actions)
                    yield return action;
            }
        }

        /// <param name="places">Objects that may have something of the build. A Type stands for its static fields.</param>
        public void RemoveFrom(IEnumerable<object> places)
        {
            foreach (object place in places.Where(p => p != null).ToList())
                for (Type type = place as Type ?? place.GetType(); type != null; type = type.BaseType)
                    foreach (FieldInfo field in FieldsOf(type).Where(f => f.IsStatic || !(place is Type)))
                    {
                        try { RemoveFrom(field, field.IsStatic ? null : place); }
                        catch (Exception e) { Problems.Add(e); }
                    }
        }

        void RemoveFrom(FieldInfo field, object owner)
        {
            object value = field.GetValue(owner);
            string where = $"{field.DeclaringType.Name}.{DataCopier.NameOf(field)}";
            bool isGames = field.DeclaringType.Assembly == typeof(GameManager).Assembly;
            if (value is Delegate all)
            {
                foreach (Delegate one in all.GetInvocationList().Where(IsOver))
                {
                    Unsubscribe(field, owner, one);
                    Removed.Add($"{where}: {ClassOf(one).Name}.{one.Method.Name}");
                }
            }
            else if (value is IList list && !list.IsFixedSize)
            {
                for (int i = list.Count - 1; i >= 0; i--)
                    // In a list of a mod, anything but a system may be data that it wants to keep.
                    if (list[i] is object item && (isGames || item is ComponentSystemBase) && IsOver(item, item.GetType()))
                    {
                        list.RemoveAt(i);
                        Removed.Add($"{where}: {item.GetType().Name}");
                    }
            }
            else if (isGames && value is ComponentSystemBase && IsOver(value, value.GetType())) // the game checks for null, a mod may not
            {
                field.SetValue(owner, null);
                Removed.Add($"{where}: {value.GetType().Name}");
            }
        }

        /// <summary>
        /// The functions that the game calls every frame until they say that they are done. It calls them all in one loop, which
        /// an exception ends, so one that misses its system would stop the others too.
        /// </summary>
        public void RemoveUpdaters()
        {
            if (!(s_Updaters?.GetValue(null) is IDictionary updaters))
                return;
            foreach (DictionaryEntry entry in updaters) // a ConcurrentDictionary, so removing is fine
            {
                var updater = (Delegate)entry.Value;
                // For an Action, the game has registered a function of its own that calls it.
                if (updater.Target?.GetType() is Type wrapper && wrapper.DeclaringType == typeof(MainThreadDispatcher))
                    updater = wrapper.GetField("action")?.GetValue(updater.Target) as Delegate ?? updater;
                if (IsOver(updater) && MainThreadDispatcher.UnregisterUpdater((Guid)entry.Key))
                    Removed.Add($"MainThreadDispatcher: {ClassOf(updater).Name}.{updater.Method.Name}");
            }
        }

        /// <summary>By way of the event if there is one: a key action also stops listening to the keyboard when nobody is left.</summary>
        static void Unsubscribe(FieldInfo field, object owner, Delegate handler)
        {
            string name = field.Name.StartsWith("m_") ? field.Name.Substring(2) : field.Name;
            EventInfo its = field.DeclaringType.GetEvents(kDeclared).FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
            if (its?.GetRemoveMethod(true) is MethodInfo remove)
                remove.Invoke(owner, new object[] { handler });
            else
                field.SetValue(owner, Delegate.Remove((Delegate)field.GetValue(owner), handler));
        }

        bool IsOver(Delegate handler) => IsOver(handler.Target, ClassOf(handler));

        bool IsOver(object target, Type type) => m_HasEnded(type) && (!m_MayStay(type) || IsOfSystem(type) || LeadsToEnded(target));

        /// <summary>The target's class, because the method may be one that it inherits from the game.</summary>
        static Type ClassOf(Delegate handler) => handler.Target?.GetType() ?? handler.Method.DeclaringType;

        /// <summary>Whether a class is a system, or one that the compiler made for a lambda in a system.</summary>
        static bool IsOfSystem(Type type)
        {
            for (; type != null; type = type.DeclaringType)
                if (typeof(ComponentSystemBase).IsAssignableFrom(type))
                    return true;
            return false;
        }

        bool LeadsToEnded(object target) => target != null && DataCopier.Fields(target.GetType())
            .Any(f => !f.FieldType.IsValueType && f.GetValue(target) is ComponentSystemBase system && m_HasEnded(system.GetType()));

        static FieldInfo[] FieldsOf(Type type)
        {
            if (s_Fields.TryGetValue(type, out FieldInfo[] fields))
                return fields;
            try { fields = type.GetFields(kDeclared).Where(f => !f.IsLiteral && CanLeadToSystem(f.FieldType)).ToArray(); }
            catch (Exception e) when (e is TypeLoadException || e is System.IO.IOException) { fields = new FieldInfo[0]; } // of a mod that lacks a DLL
            return s_Fields[type] = fields;
        }

        static bool CanLeadToSystem(Type type) => typeof(Delegate).IsAssignableFrom(type) || CanBeSystem(type)
            || type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>) && CanBeSystem(type.GetGenericArguments()[0]);

        /// <summary>The game can only know a mod's system by a base class or an interface.</summary>
        static bool CanBeSystem(Type type) => type.IsInterface || type.IsAbstract && typeof(ComponentSystemBase).IsAssignableFrom(type);
    }
}
