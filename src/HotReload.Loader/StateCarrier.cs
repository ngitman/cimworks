// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Colossal.UI.Binding;
using Game.Prefabs;
using Unity.Entities;

namespace HotReload
{
    /// <summary>
    /// Keeps the mod's data through a reload, without being told what to keep: the fields of its systems, the values of its
    /// UI bindings, and its static fields.
    /// What starts over is what a system makes for itself and gives back in OnDestroy (native memory, queries, other systems,
    /// Unity objects, threads, callbacks, anything IDisposable, and objects of the mod that hold one of those), a field whose
    /// first value was changed in the code, and what the author marks with C#'s own [NonSerialized].
    /// [KeepOnReload] on fields or properties is from before this was automatic, and still means: only these.
    /// </summary>
    sealed class StateCarrier
    {
        const BindingFlags kInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        const BindingFlags kStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        /// <summary>Plain values, unlike the rest of Unity.Entities.</summary>
        static readonly Type[] s_PlainEntityTypes = { typeof(Entity), typeof(ComponentType), typeof(Hash128), typeof(EntityGuid) };

        sealed class OldSystem
        {
            public bool Enabled;
            /// <summary>The author chose what to keep, so nothing is worked out here.</summary>
            public bool ByHand;
            public readonly List<(FieldInfo Field, object Value)> Values = new List<(FieldInfo, object)>();
            public readonly List<(FieldInfo Field, object Value)> Bindings = new List<(FieldInfo, object)>();
            /// <summary>Things the system had made for itself.</summary>
            public readonly List<FieldInfo> Own = new List<FieldInfo>();
        }

        /// <summary>Objects that were in readonly static fields before another took their place.</summary>
        static readonly List<object> s_Replaced = new List<object>();

        readonly BuildTypes m_Before;
        readonly Dictionary<string, OldSystem> m_Systems = new Dictionary<string, OldSystem>();
        readonly List<Type> m_WithStatics = new List<Type>();
        readonly Dictionary<Type, bool> m_IsTied = new Dictionary<Type, bool>();
        readonly Snapshot m_Snapshot;

        /// <summary>Reads the data. Call before the systems are destroyed: OnDestroy may clear fields.</summary>
        /// <param name="before">The build that is running.</param>
        /// <param name="classes">Its classes that may have static data to keep.</param>
        public StateCarrier(BuildTypes before, IEnumerable<object> systems, IEnumerable<Type> classes)
        {
            m_Before = before;
            m_Snapshot = new Snapshot(before, IsTied);
            m_WithStatics.AddRange(classes.Where(t => !t.ContainsGenericParameters && !t.Name.Contains("<") && t.GetFields(kStatic).Any(IsStaticData)));
            foreach (object system in systems)
            {
                OldSystem old = m_Systems[system.GetType().FullName] = Read(system);
                old.Values.Concat(old.Bindings).ToList().ForEach(v => m_Snapshot.Add(v.Value));
            }
        }

        /// <summary>With nothing in it, for starting over.</summary>
        public StateCarrier(BuildTypes before) : this(before, new object[0], new Type[0]) { }

        /// <summary>
        /// Undoes what other code did to the data since it was read. Call after the old systems are gone, whose OnDestroy may
        /// have emptied their lists, and after a build that failed to start. Returns what went wrong.
        /// </summary>
        public List<Exception> PutBack() => m_Snapshot.PutBack();

        OldSystem Read(object system)
        {
            List<FieldInfo> fields = OwnFields(system.GetType(), m_Before).ToList();
            bool whole = IsMarked(system.GetType());
            var old = new OldSystem { ByHand = whole || fields.Any(IsMarked), Enabled = system is ComponentSystemBase s && s.World != null && s.Enabled };
            foreach (FieldInfo field in fields)
            {
                object value = field.GetValue(system);
                if (IsMarked(field))
                    old.Values.Add((field, value));
                else if (field.IsNotSerialized || old.ByHand && !whole)
                    continue;
                else if (ValueBinding(field.FieldType) is Type binding)
                {
                    if (value != null && !IsTied(binding.GetGenericArguments()[0]))
                        old.Bindings.Add((field, binding.GetProperty("value").GetValue(value, null)));
                }
                else if (!IsTied(field.FieldType))
                    old.Values.Add((field, value));
                else if (IsOwned(field.FieldType) && !IsUnset(value))
                    old.Own.Add(field);
            }
            return old;
        }

        /// <summary>Writes the data into one build. It can be asked for several, when the first one fails to start.</summary>
        public Writer For(BuildTypes now, ICollection<(string Type, string Field)> changedInCode) => new Writer(this, now, changedInCode);

        public sealed class Writer
        {
            readonly StateCarrier m_Old;
            readonly BuildTypes m_Now;
            readonly ICollection<(string, string)> m_Changed;
            readonly DataCopier m_Copier;
            readonly HashSet<object> m_Done = new HashSet<object>(ByReference.Instance);
            readonly List<(FieldInfo Field, object Owner)> m_Fields = new List<(FieldInfo, object)>();
            readonly List<(Type Kind, object Binding)> m_Bindings = new List<(Type, object)>();
            readonly HashSet<string> m_Carried = new HashSet<string>();
            readonly Dictionary<string, string> m_Left = new Dictionary<string, string>();

            public Writer(StateCarrier old, BuildTypes now, ICollection<(string, string)> changedInCode)
            {
                (m_Old, m_Now, m_Changed) = (old, now, changedInCode);
                m_Copier = new DataCopier(now);
            }

            public int Carried => m_Carried.Count;

            /// <summary>What couldn't be kept, each with the reason, and other things to know.</summary>
            public IEnumerable<string> Notes => m_Left.Select(l => $"{l.Key} {l.Value}").Concat(m_Copier.Notes);

            /// <summary>Call after the old systems are gone and before any new code runs, which may read them.</summary>
            public void WriteStatics()
            {
                m_Copier.Refuse = null; // static data outlives the systems, so what is in it is still good, native memory too
                m_Copier.DropHandlers = true;
                foreach (Type type in m_Old.m_WithStatics)
                {
                    if (!(m_Now.Now(type) is Type now) || now == type)
                        continue;
                    foreach (FieldInfo to in now.GetFields(kStatic).Where(IsStaticData))
                        if (type.GetField(to.Name, kStatic) is FieldInfo from && !m_Changed.Contains((now.FullName, to.Name)))
                            Write(to, null, () =>
                            {
                                object value = from.GetValue(null);
                                m_Old.m_Snapshot.Add(value);
                                return value;
                            });
                }
            }

            /// <summary>
            /// Call before the game's load event is replayed, because a system may set up others from its data there, and once
            /// more after it, for systems that only then have everything the data needs.
            /// </summary>
            public void WriteSystems(IEnumerable<object> systems)
            {
                m_Copier.DropHandlers = false;
                foreach (object system in systems.Where(s => !m_Done.Contains(s)))
                {
                    Type type = system.GetType();
                    if (!m_Old.m_Systems.TryGetValue(type.FullName, out OldSystem old))
                        continue;
                    m_Left.Remove(type.Name);
                    m_Copier.Refuse = old.ByHand ? null : (Func<Type, string>)(t => m_Old.IsTied(t) ? $"holds a {t.Name}, which has things that are made again" : null);
                    if (!old.ByHand && MissingIn(system, old) is FieldInfo missing)
                    {
                        // A flag like m_IsReady would say that it's there, and code that trusts it may crash the game.
                        m_Left[type.Name] = $"starts over: {DataCopier.NameOf(missing)} can't be carried, and OnCreate doesn't make a new one";
                        continue;
                    }
                    m_Done.Add(system);
                    foreach ((FieldInfo from, object value) in old.Values)
                        if (Counterpart(from, type) is FieldInfo to)
                            Write(to, system, () => value);
                    foreach ((FieldInfo from, object value) in old.Bindings)
                        if (Counterpart(from, type) is FieldInfo to && ValueBinding(to.FieldType) is Type kind && to.GetValue(system) is object binding)
                            Try(to, () =>
                            {
                                kind.GetMethod("Update").Invoke(binding, new[] { m_Copier.Copy(value, kind.GetGenericArguments()[0]) });
                                m_Bindings.Add((kind, binding));
                            });
                    if (!old.ByHand && system is ComponentSystemBase s && s.World != null && s.Enabled != old.Enabled)
                        s.Enabled = old.Enabled;
                }
            }

            /// <summary>Runs code that may reset the data that was written so far, as for a freshly loaded city, and puts it back.</summary>
            public void KeepThrough(Action action)
            {
                var snapshot = new Snapshot(m_Now, m_Old.IsTied);
                var enabled = m_Done.OfType<ComponentSystemBase>().Where(s => s.World != null).Select(s => (s, s.Enabled)).ToList();
                object[] fields = m_Fields.Select(f => f.Field.GetValue(f.Owner)).ToArray();
                object[] shown = m_Bindings.Select(b => b.Kind.GetProperty("value").GetValue(b.Binding, null)).ToArray();
                foreach (object value in fields.Concat(shown))
                    snapshot.Add(value);

                action();

                foreach (Exception e in snapshot.PutBack())
                    m_Copier.Notes.Add($"Some data may be reset, as for a new city: {e.GetType().Name}: {e.Message}");
                for (int i = 0; i < fields.Length; i++)
                    if (!(m_Fields[i].Field.IsStatic && m_Fields[i].Field.IsInitOnly))
                        m_Fields[i].Field.SetValue(m_Fields[i].Owner, fields[i]);
                for (int i = 0; i < shown.Length; i++)
                    m_Bindings[i].Kind.GetMethod("Update").Invoke(m_Bindings[i].Binding, new[] { shown[i] });
                foreach ((ComponentSystemBase system, bool was) in enabled)
                    if (system.Enabled != was)
                        system.Enabled = was;
            }

            void Write(FieldInfo to, object owner, Func<object> read) => Try(to, () =>
            {
                object value = read();
                // Compiled code may already know the object in a readonly static field, and OnCreate may have added a handler to
                // an event of one that it made. So these objects stay, and get the contents of the old ones.
                bool isKnown = to.IsStatic && to.IsInitOnly;
                object there = isKnown || value != null && DataCopier.Fields(value.GetType()).Any(DataCopier.IsEvent) ? to.GetValue(owner) : null;
                object into = value != null && there?.GetType() == m_Now.Now(value.GetType()) ? there : null;
                object copy = m_Copier.Copy(value, to.FieldType, into);
                if (there == null || !ReferenceEquals(copy, there))
                {
                    to.SetValue(owner, copy);
                    if (isKnown && there != null)
                        s_Replaced.Add(there); // the garbage collector doesn't see that compiled code has its address
                }
                m_Fields.Add((to, owner));
            });

            void Try(FieldInfo to, Action write)
            {
                string name = DataCopier.FullNameOf(to);
                try
                {
                    write();
                    m_Carried.Add(name);
                    m_Left.Remove(name);
                }
                catch (CantCarryException e)
                {
                    if (e.IsNews)
                        m_Left[name] = e.ToString();
                }
                catch (Exception e) // one odd field must not stop the reload
                {
                    while ((e is TargetInvocationException || e is TypeInitializationException) && e.InnerException != null)
                        e = e.InnerException;
                    m_Left[name] = $"starts over: {e.GetType().Name}: {e.Message}";
                }
            }

            /// <summary>Something the old system had and the new one is still without.</summary>
            FieldInfo MissingIn(object system, OldSystem old) => old.Own.Select(from => Counterpart(from, system.GetType(), false))
                .FirstOrDefault(to => to != null && IsUnset(to.GetValue(system)));

            /// <summary>The same field in the new build. Null if it's gone, or shouldn't take the old value.</summary>
            FieldInfo Counterpart(FieldInfo from, Type type, bool toWrite = true)
            {
                FieldInfo to = OwnFields(type, m_Now).FirstOrDefault(f => f.Name == from.Name && f.DeclaringType.FullName == from.DeclaringType.FullName);
                return to == null || toWrite && (to.IsNotSerialized || m_Changed.Contains((to.DeclaringType.FullName, to.Name))) ? null : to;
            }
        }

        /// <summary>The fields a system has from the mod, without the ones from the game's base classes.</summary>
        static IEnumerable<FieldInfo> OwnFields(Type type, BuildTypes types)
        {
            for (; type != null && types.IsMods(type); type = type.BaseType)
                foreach (FieldInfo field in type.GetFields(kInstance))
                    yield return field;
        }

        /// <summary>Tables that are filled once can't have changed; if they are different now, that is because the code is.</summary>
        static bool IsStaticData(FieldInfo field) =>
            !field.IsLiteral && !field.IsNotSerialized && !(field.IsInitOnly && (field.FieldType.IsValueType || field.FieldType.IsArray || field.FieldType == typeof(string)))
            && !field.IsDefined(typeof(ThreadStaticAttribute), false) && ValueBinding(field.FieldType) == null;

        static bool IsMarked(MemberInfo member) => member.GetCustomAttributes(false).Any(a => a.GetType().Name == ModSplitter.KeepAttribute)
            || member is FieldInfo field && DataCopier.NameOf(field) is string property && property != field.Name
                && field.DeclaringType.GetProperty(property, kInstance) is PropertyInfo p && IsMarked(p);

        static Type ValueBinding(Type type)
        {
            for (; type != null; type = type.BaseType)
                if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ValueBinding<>))
                    return type;
            return null;
        }

        /// <summary>
        /// Whether a value of this type belongs to the one system instance that has it: it's made in OnCreate, and no good
        /// after OnDestroy. An object of the mod is tied when one of its fields is, but not by handlers in its events.
        /// </summary>
        bool IsTied(Type type)
        {
            if (type.IsPrimitive)
                return type == typeof(IntPtr) || type == typeof(UIntPtr);
            if (type.IsEnum || type == typeof(string) || type == typeof(object) || s_PlainEntityTypes.Contains(type) || typeof(PrefabBase).IsAssignableFrom(type))
                return false;
            if (type.IsPointer || type.IsByRef)
                return true;
            if (type.IsArray)
                return IsTied(type.GetElementType());
            if (m_IsTied.TryGetValue(type, out bool known))
                return known;
            m_IsTied[type] = false; // while its fields are looked at, which may lead back here
            return m_IsTied[type] = LookIfTied(type);
        }

        bool LookIfTied(Type type)
        {
            if (typeof(System.Threading.Tasks.Task).IsAssignableFrom(type))
                return type.IsGenericType && type.GetGenericArguments().Any(IsTied);
            string space = type.Namespace ?? "";
            if (typeof(ComponentSystemBase).IsAssignableFrom(type) || typeof(Delegate).IsAssignableFrom(type) || typeof(IBinding).IsAssignableFrom(type)
                || typeof(UnityEngine.Object).IsAssignableFrom(type) || type == typeof(System.Threading.Thread) || typeof(IEnumerator).IsAssignableFrom(type) && !type.IsValueType
                || typeof(IDisposable).IsAssignableFrom(type) && !type.IsInterface
                || space.StartsWith("Unity.Entities") || space.StartsWith("Unity.Jobs"))
                return true;
            if (type.IsGenericType && type.GetGenericArguments().Any(IsTied))
                return true;
            if (!type.IsValueType && !m_Before.IsMods(type))
                return false; // an object of the game or .NET: used as it is
            for (Type t = type; t != null && t != typeof(object) && t != typeof(ValueType); t = t.BaseType)
                if (t.GetFields(kInstance).Any(f => f.FieldType != t && !f.IsNotSerialized && !DataCopier.IsEvent(f) && IsTied(f.FieldType)))
                    return true;
            return false;
        }

        /// <summary>
        /// Whether other fields may say that it exists. Not for other systems and bindings, which OnCreate looks up or makes,
        /// nor for what is only valid during one update.
        /// </summary>
        static bool IsOwned(Type type) => !typeof(ComponentSystemBase).IsAssignableFrom(type) && !typeof(Delegate).IsAssignableFrom(type)
            && !typeof(IBinding).IsAssignableFrom(type) && !(type.Namespace ?? "").StartsWith("Unity.Entities") && !(type.Namespace ?? "").StartsWith("Unity.Jobs")
            && type.Name != "TypeHandle"; // Entities' source generator

        static unsafe bool IsNull(object pointer) => Pointer.Unbox(pointer) == null;

        /// <summary>Looks into structs itself, because the Equals of a native container reads memory that an empty one doesn't have.</summary>
        internal static bool IsUnset(object value)
        {
            if (value == null || value is UnityEngine.Object unity && unity == null)
                return true;
            Type type = value.GetType();
            if (type.IsPrimitive || type.IsEnum)
                return value.Equals(Activator.CreateInstance(type));
            if (!type.IsValueType)
                return value is Pointer && IsNull(value);
            if (type.GetProperty("IsCreated") is PropertyInfo created && created.PropertyType == typeof(bool))
            {
                try { return !(bool)created.GetValue(value, null); }
                catch (TargetInvocationException) { } // then its fields have to tell
            }
            return type.GetFields(kInstance).All(f => IsUnset(f.GetValue(value)));
        }
    }
}
