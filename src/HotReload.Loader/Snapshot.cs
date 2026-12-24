// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Unity.Entities;

namespace HotReload
{
    /// <summary>
    /// What the mod's data looks like at one moment, to put it back after code has run that may have changed it. Many
    /// systems empty their lists in OnDestroy or when a city is loaded. Without this, a reload would keep a flag that says
    /// "the list is ready", and a list with nothing in it.
    /// </summary>
    sealed class Snapshot
    {
        readonly BuildTypes m_Types;
        readonly Func<Type, bool> m_IsTied;
        readonly HashSet<object> m_Seen = new HashSet<object>(ByReference.Instance);
        readonly Queue<object> m_ToLookAt = new Queue<object>();
        readonly Dictionary<Type, bool> m_LeadsOn = new Dictionary<Type, bool>();
        readonly List<Action> m_Fields = new List<Action>();
        readonly List<Action> m_Collections = new List<Action>();

        /// <param name="isTied">Types that belong to one system instance, such as native memory. They are left alone.</param>
        public Snapshot(BuildTypes types, Func<Type, bool> isTied) => (m_Types, m_IsTied) = (types, isTied);

        /// <summary>Remembers the contents of an object, and of everything it leads to.</summary>
        public void Add(object value)
        {
            Later(value);
            while (m_ToLookAt.Count > 0)
            {
                try { Look(m_ToLookAt.Dequeue()); }
                catch (InvalidOperationException) { } // another thread is working on that collection
            }
        }

        /// <summary>Can be called more than once. Returns what went wrong with single objects, which doesn't stop the others.</summary>
        public List<Exception> PutBack()
        {
            var problems = new List<Exception>();
            foreach (Action putBack in m_Fields.Concat(m_Collections)) // collections last: a dictionary asks its keys for their hash code
            {
                try { putBack(); }
                catch (Exception e) { problems.Add(e); }
            }
            return problems;
        }

        void Later(object value)
        {
            if (value != null && LeadsOn(value.GetType()))
                m_ToLookAt.Enqueue(value);
        }

        /// <summary>False for plain values, such as numbers, text and structs of them.</summary>
        bool LeadsOn(Type type)
        {
            if (type.IsPrimitive || type.IsEnum || type.IsPointer || type == typeof(string))
                return false;
            if (!type.IsValueType)
                return true;
            if (!m_LeadsOn.TryGetValue(type, out bool leadsOn))
                m_LeadsOn[type] = leadsOn = DataCopier.Fields(type).Any(f => LeadsOn(f.FieldType));
            return leadsOn;
        }

        void Look(object value)
        {
            Type type = value.GetType();
            if (value is Type || value is Delegate || value is Task || value is ComponentSystemBase || value is UnityEngine.Object || m_IsTied(type)
                || !type.IsValueType && !m_Seen.Add(value))
                return;
            if (value is Array array)
            {
                var was = (Array)array.Clone();
                m_Fields.Add(() => Array.Copy(was, array, was.Length));
                if (LeadsOn(type.GetElementType()))
                    foreach (object item in was)
                        Later(item);
            }
            else if (m_Types.IsMods(type) || type.IsValueType || !Collections.Knows(value) && DataCopier.IsPlain(type))
            {
                bool isNets = !m_Types.IsMods(type) && !type.IsValueType; // such as a Lazy, whose fields only make sense together
                FieldInfo[] fields = DataCopier.Fields(type).Where(f => !f.IsNotSerialized && (isNets || !m_IsTied(f.FieldType))).ToArray();
                object[] was = fields.Select(f => f.GetValue(value)).ToArray();
                if (!type.IsValueType)
                    m_Fields.Add(() =>
                    {
                        for (int i = 0; i < fields.Length; i++)
                            fields[i].SetValue(value, was[i]);
                    });
                foreach (object item in was)
                    Later(item);
            }
            else if (Collections.Knows(value))
            {
                object[] was = Collections.Items(value);
                m_Collections.Add(() =>
                {
                    if (!IsSame(Collections.Items(value), was))
                        Collections.Fill(value, was);
                });
                foreach (object item in was)
                {
                    Later(item is DictionaryEntry entry ? entry.Key : item);
                    Later(item is DictionaryEntry other ? other.Value : null);
                }
            }
        }

        static bool IsSame(object[] a, object[] b) => a.Length == b.Length && a.Zip(b, IsSame).All(same => same);

        static bool IsSame(object a, object b) => ReferenceEquals(a, b)
            || a is DictionaryEntry x && b is DictionaryEntry y && IsSame(x.Key, y.Key) && IsSame(x.Value, y.Value)
            || a != null && (a.GetType().IsPrimitive || a is Enum) && a.Equals(b); // others may have an Equals that skips something
    }

    /// <summary>The collections whose items can be read and put back without knowing what they are.</summary>
    static class Collections
    {
        /// <summary>How each one takes an item. Dictionaries of every kind are IDictionary; one that can't be written is only a view of another.</summary>
        static readonly Dictionary<string, string> s_Add = new Dictionary<string, string>
        {
            { "List`1", "Add" }, { "HashSet`1", "Add" }, { "SortedSet`1", "Add" }, { "Collection`1", "Add" }, { "ConcurrentBag`1", "Add" },
            { "Queue`1", "Enqueue" }, { "ConcurrentQueue`1", "Enqueue" }, { "Stack`1", "Push" }, { "ConcurrentStack`1", "Push" },
            { "ConditionalWeakTable`2", "Add" },
        };

        public static bool Knows(object value)
        {
            Type type = value.GetType();
            return type.IsGenericType && (value is IDictionary dictionary ? !dictionary.IsReadOnly : s_Add.ContainsKey(type.Name) && type.Namespace.StartsWith("System."));
        }

        /// <summary>In the order in which Fill puts them back. A DictionaryEntry each if they have keys.</summary>
        public static object[] Items(object collection)
        {
            if (collection is IDictionary entries)
                return entries.Keys.Cast<object>().Zip(entries.Values.Cast<object>(), (k, v) => (object)new DictionaryEntry(k, v)).ToArray();
            object[] items = ((IEnumerable)collection).Cast<object>().ToArray();
            if (s_Add[collection.GetType().Name] == "Push")
                Array.Reverse(items);
            return collection.GetType().Name == "ConditionalWeakTable`2" ? items.Select(ToEntry).ToArray() : items;
        }

        static object ToEntry(object pair) => new DictionaryEntry(pair.GetType().GetProperty("Key").GetValue(pair, null), pair.GetType().GetProperty("Value").GetValue(pair, null));

        /// <summary>Replaces what is in it.</summary>
        public static void Fill(object collection, object[] items)
        {
            Type type = collection.GetType();
            if (collection is IDictionary dictionary)
            {
                dictionary.Clear();
                foreach (DictionaryEntry e in items)
                    dictionary[e.Key] = e.Value;
            }
            else if (collection is IList list)
            {
                list.Clear();
                foreach (object item in items)
                    list.Add(item);
            }
            else
            {
                if (type.GetMethod("Clear", Type.EmptyTypes) is MethodInfo clear)
                    clear.Invoke(collection, null);
                else // ConcurrentQueue and ConcurrentBag don't have one here
                {
                    MethodInfo take = typeof(IProducerConsumerCollection<>).MakeGenericType(type.GetGenericArguments()).GetMethod("TryTake");
                    while ((bool)take.Invoke(collection, new object[1])) { }
                }
                MethodInfo add = type.GetMethod(s_Add[type.Name], type.GetGenericArguments());
                foreach (object item in items)
                    add.Invoke(collection, item is DictionaryEntry e ? new[] { e.Key, e.Value } : new[] { item });
            }
        }
    }

    /// <summary>Compares by identity, whatever Equals the objects have.</summary>
    sealed class ByReference : IEqualityComparer<object>
    {
        public static readonly ByReference Instance = new ByReference();
        bool IEqualityComparer<object>.Equals(object x, object y) => ReferenceEquals(x, y);
        int IEqualityComparer<object>.GetHashCode(object o) => RuntimeHelpers.GetHashCode(o);
    }
}
