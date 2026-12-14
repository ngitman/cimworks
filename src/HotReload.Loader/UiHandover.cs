// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Colossal.UI.Binding;

namespace HotReload
{
    /// <summary>
    /// Lets a new build's bindings take over the UI page's subscriptions from the old build's, so the page doesn't have
    /// to be reloaded. The page subscribes to a binding once, by path, and then listens for "path.update" for as long as
    /// it needs the value. A new binding with the same path only lacks the observer count (it starts at zero, so it
    /// never sends anything); giving it the old count and one update puts the page back in step.
    /// Reloading the page instead rebuilds the whole game UI, and the old page, already cut off from the game, can log
    /// "'options.inputHintsType.update' was not called before getValueUnsafe!" on its way out.
    /// </summary>
    sealed class UiHandover
    {
        static readonly MethodInfo s_OnSubscribe = typeof(EventBindingBase).GetMethod("OnSubscribe", BindingFlags.Instance | BindingFlags.NonPublic);

        readonly HashSet<IBinding> m_Before;
        readonly Dictionary<IBinding, object> m_Observers = new Dictionary<IBinding, object>();
        readonly bool m_PageIsAlive;
        Dictionary<string, object> m_OldObservers;

        UiHandover(IEnumerable<IBinding> bindings)
        {
            m_Before = new HashSet<IBinding>(Flatten(bindings));
            foreach (IBinding binding in m_Before)
            {
                object observers = ObserversOf(binding);
                if (observers == null)
                    continue;
                m_Observers[binding] = observers;
                m_PageIsAlive |= binding is EventBindingBase e && e.observerCount > 0;
            }
        }

        /// <summary>Take this before tearing the old build down: detaching a binding clears its observers.</summary>
        public static UiHandover Capture(IEnumerable<IBinding> bindings) => bindings == null ? null : new UiHandover(bindings);

        /// <summary>Call after the old build's teardown: whatever is gone by now belonged to it.</summary>
        public void OldBuildRemoved(IEnumerable<IBinding> bindings)
        {
            var left = new HashSet<IBinding>(Flatten(bindings));
            m_OldObservers = new Dictionary<string, object>();
            foreach (var entry in m_Observers)
                if (!left.Contains(entry.Key) && entry.Key is BindingBase binding)
                    m_OldObservers[binding.path] = entry.Value;
        }

        /// <summary>
        /// Subscribes the new build's bindings on the page's behalf. Returns null when the page is back in step, or the
        /// reason why it needs a reload after all. Changes nothing in that case.
        /// </summary>
        public string TransferTo(IEnumerable<IBinding> bindings)
        {
            if (s_OnSubscribe == null)
                return "the game's binding classes changed";
            if (m_OldObservers == null)
                return "the previous build's values are unknown";
            // When the page's JavaScript crashes, React removes everything on it and every subscription ends. Reload it,
            // so a build that fixes the crash brings the UI back.
            if (!m_PageIsAlive)
                return "the page isn't listening to any value, so it may have crashed";

            var moves = new List<Action>();
            foreach (IBinding added in Flatten(bindings).Where(b => !m_Before.Contains(b)))
            {
                if (!(added is BindingBase binding))
                    return $"{added.GetType().Name} is a binding type the loader doesn't know";
                if (binding is EventBindingBase value)
                {
                    if (!m_OldObservers.TryGetValue(value.path, out object old) || !(old is int count))
                        return $"{value.path} is new";
                    moves.Add(() =>
                    {
                        for (int i = 0; i < count; i++)
                            s_OnSubscribe.Invoke(value, null); // counts the observer and sends the current value
                    });
                }
                else if (MapBase(binding) is Type map)
                {
                    if (!m_OldObservers.TryGetValue(binding.path, out object old) || !(old is List<KeyValuePair<object, int>> keys))
                        return $"{binding.path} is new";
                    Type keyType = map.GetGenericArguments()[0];
                    if (keys.Any(k => !keyType.IsInstanceOfType(k.Key)))
                        return $"the key type of {binding.path} belongs to the previous build";
                    FieldInfo counts = map.GetField("m_ObserverCounts", BindingFlags.Instance | BindingFlags.NonPublic);
                    MethodInfo refresh = map.GetMethod("UpdateValue", BindingFlags.Instance | BindingFlags.NonPublic);
                    MethodInfo send = map.GetMethod("TriggerUpdate", BindingFlags.Instance | BindingFlags.NonPublic);
                    if (counts == null || refresh == null || send == null)
                        return "the game's map bindings changed";
                    moves.Add(() =>
                    {
                        var observers = (IDictionary)counts.GetValue(binding);
                        foreach (KeyValuePair<object, int> key in keys)
                        {
                            observers[key.Key] = key.Value;
                            refresh.Invoke(binding, new[] { key.Key });
                            send.Invoke(binding, new[] { key.Key });
                        }
                    });
                }
                // Triggers and calls go from the page to the game and have no subscribers.
            }
            foreach (Action move in moves)
                move();
            return null;
        }

        /// <summary>An observer count, a list of (key, count) for a map binding, or null if the page can't subscribe to it.</summary>
        static object ObserversOf(IBinding binding)
        {
            if (binding is EventBindingBase value)
                return value.observerCount;
            if (!(MapBase(binding) is Type map))
                return null;
            var keys = new List<KeyValuePair<object, int>>();
            if (map.GetField("m_ObserverCounts", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(binding) is IDictionary counts)
                foreach (DictionaryEntry entry in counts)
                    keys.Add(new KeyValuePair<object, int>(entry.Key, (int)entry.Value));
            return keys;
        }

        static Type MapBase(IBinding binding)
        {
            for (Type type = binding.GetType(); type != null; type = type.BaseType)
                if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(MapBindingBase<>))
                    return type;
            return null;
        }

        static IEnumerable<IBinding> Flatten(IEnumerable<IBinding> bindings)
        {
            foreach (IBinding binding in bindings)
            {
                if (binding is IBindingGroup group)
                {
                    foreach (IBinding inner in Flatten(group.bindings))
                        yield return inner;
                }
                else if (binding != null)
                    yield return binding;
            }
        }
    }
}
