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
using System.Runtime.Serialization;
using System.Threading.Tasks;
using Unity.Entities;

namespace HotReload
{
    /// <summary>Why a value can't go into the new build. The message follows the name of what holds it.</summary>
    sealed class CantCarryException : Exception
    {
        readonly bool m_IsNews;

        /// <summary>The field somewhere in the value that is the reason. Null if it's the value itself.</summary>
        public string Part;

        /// <summary>False for what every reload leaves behind, so nobody needs to be told, unless other data goes with it.</summary>
        public bool IsNews => m_IsNews || Part != null;

        public CantCarryException(string message, bool isNews = true) : base(message) => m_IsNews = isNews;

        public override string ToString() => $"starts over: {Part ?? "it"} {Message}";
    }

    /// <summary>
    /// Brings data into another build of the mod. An object whose class was replaced becomes an object of the new class
    /// with the same values, field by field, so a class can change and its data still be there. What the reload didn't
    /// touch is handed over as it is, and an object that two others share is still shared.
    /// Nothing is written until everything a value leads to has been looked at, so a value is carried whole or not at all.
    /// </summary>
    sealed class DataCopier
    {
        const BindingFlags kDeclared = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        const int kMaxDepth = 200;

        readonly BuildTypes m_Types;
        readonly Dictionary<object, object> m_Copies = new Dictionary<object, object>(ByReference.Instance);
        readonly Dictionary<(Type, Type), (FieldInfo, FieldInfo)[]> m_Pairs = new Dictionary<(Type, Type), (FieldInfo, FieldInfo)[]>();
        static readonly ConcurrentDictionary<Type, bool> s_IsPlain = new ConcurrentDictionary<Type, bool>();

        // For the value that is being copied now.
        readonly List<object> m_Added = new List<object>();
        readonly Queue<Action> m_ToVisit = new Queue<Action>();
        readonly List<Action> m_ToWrite = new List<Action>();
        readonly List<Action> m_ToFill = new List<Action>();
        readonly List<string> m_NewNotes = new List<string>();
        int m_Depth;

        /// <summary>Things about the result that its author should know.</summary>
        public readonly HashSet<string> Notes = new HashSet<string>();
        /// <summary>For each class of the mod, why objects of it can't be carried, or null.</summary>
        public Func<Type, string> Refuse;
        /// <summary>
        /// Before any new code has run, handlers of the build before are only left over in an object's events, and the new code
        /// adds its own. Later it would miss them.
        /// </summary>
        public bool DropHandlers;

        public DataCopier(BuildTypes types) => m_Types = types;

        /// <param name="wanted">The type of the field it goes into.</param>
        /// <param name="into">An object of the new build to write into instead of making a new one. Its events stay as they are.</param>
        public object Copy(object value, Type wanted, object into = null)
        {
            try
            {
                object result = Fit(Visit(value, into), wanted);
                while (m_ToVisit.Count > 0)
                    m_ToVisit.Dequeue()();
                m_ToWrite.ForEach(write => write());
                m_ToFill.ForEach(fill => fill()); // last: a dictionary asks its keys for their hash code
                Notes.UnionWith(m_NewNotes);
                return result;
            }
            catch
            {
                m_Added.ForEach(added => m_Copies.Remove(added));
                throw;
            }
            finally
            {
                m_Added.Clear();
                m_ToVisit.Clear();
                m_ToWrite.Clear();
                m_ToFill.Clear();
                m_NewNotes.Clear();
                m_Depth = 0;
            }
        }

        /// <summary>Changes a number, enum or null to what a field takes now, if that is possible.</summary>
        object Fit(object value, Type wanted)
        {
            Type plain = Nullable.GetUnderlyingType(wanted) ?? wanted;
            if (value == null ? !wanted.IsValueType || plain != wanted : wanted.IsInstanceOfType(value))
                return value;
            if (value != null && (value.GetType().IsPrimitive || value is Enum) && (plain.IsPrimitive || plain.IsEnum))
            {
                try
                {
                    object number = value is Enum ? Convert.ChangeType(value, Enum.GetUnderlyingType(value.GetType())) : value;
                    return plain.IsEnum ? Enum.ToObject(plain, number) : Convert.ChangeType(number, plain);
                }
                catch (Exception e) when (e is InvalidCastException || e is OverflowException || e is ArgumentException) { }
            }
            throw new CantCarryException($"is {NameOf(wanted)} now");
        }

        object Visit(object value, object into = null)
        {
            if (value == null || value is string)
                return value;
            Type type = value.GetType();
            if (type.IsPrimitive)
                return value;
            if (value is Type named)
                return Now(named);
            if (value is Assembly dll ? m_Types.IsMods(dll) : value is MemberInfo member && IsOutdated(member))
                throw new CantCarryException("describes code of the build before", isNews: false);
            if (value is ComponentSystemBase)
                return !m_Types.IsMods(type) || m_Types.Runs(type) ? value : throw new CantCarryException($"leads to {type.Name}, which is made again", isNews: false);
            if (value is Delegate all)
                return VisitDelegate(all);
            if (value is Task)
                return VisitTask(value, type);
            if (type.IsArray ? IsSafe(type.GetElementType()) : !m_Types.IsMods(type) && (!type.IsGenericType || type.GetGenericArguments().All(IsSafe)))
                return value; // an object of the game, or one that can't have anything of the mod in it

            if (!type.IsValueType && m_Copies.TryGetValue(value, out object known))
                return known;
            if (++m_Depth > kMaxDepth)
                throw new CantCarryException("is nested too deeply");
            try
            {
                if (type.IsEnum)
                    return VisitEnum(value, Now(type));
                if (type.IsArray)
                    return VisitArray((Array)value, Now(type));
                if (m_Types.IsMods(type))
                    return VisitOwn(value, type, into);
                if (Collections.Knows(value))
                    return VisitCollection(value, type, into);
                if (Now(type) != type && type.Namespace.StartsWith("Unity."))
                    throw new CantCarryException("is native memory of a type that was reloaded");
                if (type.IsValueType) // a tuple or KeyValuePair
                    return VisitStruct(value, type, Now(type));
                if (IsPlain(type))
                    return VisitObject(value, type, into);
                return Now(type) == type ? value : throw new CantCarryException($"is a {NameOf(type)} of a class that changed");
            }
            finally
            {
                m_Depth--;
            }
        }

        Type Now(Type type) => m_Types.Now(type) ?? throw new CantCarryException($"needs {NameOf(type)}, which is gone");

        /// <summary>True if nothing in a field of this type can be of one of the mod's classes, or lead to one.</summary>
        bool IsSafe(Type type) => type.IsArray ? IsSafe(type.GetElementType())
            : type.IsSealed && !m_Types.IsMods(type) && (!type.IsGenericType || type.GetGenericArguments().All(IsSafe));

        /// <summary>
        /// Whether an object of .NET is nothing more than its fields, such as a list's read-only view, a node of a LinkedList,
        /// or a Lazy. One with a system handle isn't, nor one that has to be disposed, nor one that finds its items by their hash
        /// codes, which may be others in the new build.
        /// </summary>
        public static bool IsPlain(Type type) => s_IsPlain.GetOrAdd(type, t => t.IsGenericType && !t.IsValueType && (t.Namespace + ".").StartsWith("System.")
            && !typeof(IDisposable).IsAssignableFrom(t) && t.GetMethod("Finalize", BindingFlags.Instance | BindingFlags.NonPublic).DeclaringType == typeof(object)
            && !Fields(t).Any(f => f.FieldType.Name == "IEqualityComparer`1"));

        /// <summary>Whether what it describes was replaced, or a generic method is for a class that was.</summary>
        bool IsOutdated(MemberInfo member) => member.DeclaringType is Type type && m_Types.Now(type) != type
            || member is MethodInfo method && method.GetGenericArguments().Any(t => m_Types.Now(t) != t);

        /// <summary>Without the handlers of the build before, which must not run any more.</summary>
        object VisitDelegate(Delegate all)
        {
            Delegate[] handlers = all.GetInvocationList(), current = handlers.Where(one =>
            {
                Type type = one.Target?.GetType() ?? one.Method.DeclaringType;
                return !m_Types.IsMods(type) || m_Types.Runs(type);
            }).ToArray();
            return current.Length == handlers.Length ? all
                : Delegate.Combine(current) ?? throw new CantCarryException("runs code of the build before", isNews: false);
        }

        object Remember(object value, object copy)
        {
            m_Copies.Add(value, copy);
            m_Added.Add(value);
            return copy;
        }

        static object VisitEnum(object value, Type now)
        {
            if (now == value.GetType())
                return value;
            // By name, so that a new entry in the middle doesn't shift the others.
            try { return Enum.Parse(now, value.ToString()); }
            catch (ArgumentException) { return Enum.ToObject(now, value); }
        }

        object VisitArray(Array array, Type now)
        {
            object[] items = array.Cast<object>().ToArray(); // row by row if it has several dimensions
            object[] copies = items.Select(item => Visit(item)).ToArray();
            if (now == array.GetType() && Same(items, copies))
                return array;
            var lengths = Enumerable.Range(0, array.Rank).Select(array.GetLength).ToArray();
            Array copy = now == array.GetType() ? array : Array.CreateInstance(now.GetElementType(), lengths);
            m_ToWrite.Add(() =>
            {
                var index = new int[lengths.Length];
                foreach (object item in copies)
                {
                    copy.SetValue(item, index);
                    for (int d = index.Length - 1; d >= 0 && ++index[d] == lengths[d]; d--)
                        index[d] = 0;
                }
            });
            return Remember(array, copy);
        }

        object VisitCollection(object collection, Type type, object into)
        {
            Type now = Now(type);
            object[] items = Collections.Items(collection);
            object[] copies = items.Select(item => item is DictionaryEntry e ? CopyEntry(e) : Visit(item)).ToArray();
            if (into == null && now == type && Same(items, copies))
                return collection;

            object copy = into ?? (now == type ? collection : NewCollection(collection, type, now));
            Type[] arguments = now.GetGenericArguments();
            for (int i = 0; i < copies.Length; i++)
                copies[i] = copies[i] is DictionaryEntry e ? new DictionaryEntry(Fit(e.Key, arguments[0]), Fit(e.Value, arguments[1])) : Fit(copies[i], arguments[0]);
            m_ToFill.Add(() => Collections.Fill(copy, copies));
            return Remember(collection, copy);
        }

        object CopyEntry(DictionaryEntry entry)
        {
            object key = Visit(entry.Key), value = Visit(entry.Value);
            return ReferenceEquals(key, entry.Key) && ReferenceEquals(value, entry.Value) ? entry : new DictionaryEntry(key, value) as object;
        }

        /// <summary>An empty one of the same kind, with the same rule for which keys are equal or come first.</summary>
        object NewCollection(object collection, Type type, Type now)
        {
            object comparer = type.GetProperty("Comparer")?.GetValue(collection, null);
            if (comparer != null && !(comparer.GetType().Namespace == "System.Collections.Generic" && comparer.GetType().IsGenericType))
            {
                object copy = Visit(comparer);
                foreach (ConstructorInfo constructor in now.GetConstructors())
                    if (constructor.GetParameters() is ParameterInfo[] p && p.Length == 1 && p[0].ParameterType.Name.Contains("Comparer`1"))
                        return p[0].ParameterType.IsInstanceOfType(copy) ? constructor.Invoke(new[] { copy })
                            : throw new CantCarryException("has a comparer of a class that changed");
            }
            return Activator.CreateInstance(now);
        }

        /// <summary>The same values, whether or not they are in the same boxes.</summary>
        static bool Same(object[] a, object[] b)
        {
            for (int i = 0; i < a.Length; i++)
                if (!ReferenceEquals(a[i], b[i]) && !(a[i] is DictionaryEntry x && b[i] is DictionaryEntry y && ReferenceEquals(x.Key, y.Key) && ReferenceEquals(x.Value, y.Value)))
                    return false;
            return true;
        }

        object VisitOwn(object value, Type type, object into)
        {
            Type now = Now(type);
            if (now != type && type.Name.Contains("<"))
                throw new CantCarryException("is in the middle of a method");
            if (Refuse?.Invoke(type) is string reason)
                throw new CantCarryException(reason);
            return type.IsValueType ? VisitStruct(value, type, now) : VisitObject(value, type, into);
        }

        object VisitStruct(object value, Type type, Type now)
        {
            object copy = now == type ? null : Activator.CreateInstance(now);
            foreach ((FieldInfo from, FieldInfo to) in Pairs(type, now))
            {
                object was = from.GetValue(value), item = VisitField(from, was);
                if (now == type && ReferenceEquals(was, item))
                    continue;
                copy = copy ?? RuntimeHelpers.GetObjectValue(value); // a copy of the box
                Write(to, copy, item);
            }
            return copy ?? value;
        }

        object VisitObject(object value, Type type, object into)
        {
            Type now = Now(type);
            object copy = into ?? (now == type ? value : New(type, now));
            Remember(value, copy);
            m_ToVisit.Enqueue(() =>
            {
                foreach ((FieldInfo from, FieldInfo to) in Pairs(type, now).Where(p => into == null || !IsEvent(p.To)))
                {
                    object was = from.GetValue(value), item = VisitField(from, was);
                    if (ReferenceEquals(copy, value) && ReferenceEquals(was, item))
                        continue;
                    m_ToWrite.Add(() => Write(to, copy, item));
                }
            });
            return copy;
        }

        object VisitField(FieldInfo field, object value)
        {
            try { return Visit(value); }
            catch (CantCarryException) when (DropHandlers && IsEvent(field)) { return null; }
            catch (CantCarryException e) when (e.Part == null && m_Types.IsMods(field.DeclaringType))
            {
                e.Part = FullNameOf(field);
                throw;
            }
        }

        /// <summary>A field whose own type was changed to something else starts over; the object around it is still good.</summary>
        void Write(FieldInfo field, object owner, object value)
        {
            try { field.SetValue(owner, Fit(value, field.FieldType)); }
            catch (CantCarryException e) { m_NewNotes.Add($"{FullNameOf(field)} {e}"); }
        }

        /// <summary>The fields two versions of a class have in common, also those that they inherit.</summary>
        (FieldInfo From, FieldInfo To)[] Pairs(Type type, Type now)
        {
            if (m_Pairs.TryGetValue((type, now), out var pairs))
                return pairs;
            List<FieldInfo> from = Fields(type).ToList();
            return m_Pairs[(type, now)] = Fields(now).Where(to => type == now || !to.IsNotSerialized)
                .Select(to => (from.FirstOrDefault(f => f.Name == to.Name && f.DeclaringType.FullName == to.DeclaringType.FullName) ?? from.FirstOrDefault(f => f.Name == to.Name), to))
                .Where(pair => pair.Item1 != null).ToArray();
        }

        /// <summary>All fields of an object, also those that its class inherits.</summary>
        public static IEnumerable<FieldInfo> Fields(Type type)
        {
            for (; type != null && type != typeof(object) && type != typeof(ValueType); type = type.BaseType)
                foreach (FieldInfo field in type.GetFields(kDeclared))
                    yield return field;
        }

        object New(Type type, Type now)
        {
            List<FieldInfo> fresh = Fields(now).Except(Pairs(type, now).Select(p => p.To)).ToList();
            if (fresh.Count > 0 && m_Types.IsMods(now))
            {
                // Its constructor gives the fields that are new their first values. The others are written over.
                if (now.GetConstructor(kDeclared, null, Type.EmptyTypes, null) is ConstructorInfo constructor)
                {
                    try { return constructor.Invoke(null); }
                    catch (TargetInvocationException) { }
                }
                m_NewNotes.Add($"{now.Name}.{string.Join(", ", fresh.Select(NameOf))} is empty in objects from before the reload");
            }
            return FormatterServices.GetUninitializedObject(now);
        }

        object VisitTask(object task, Type type)
        {
            while (type != typeof(Task) && !(type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>)))
                type = type.BaseType;
            Type now = Now(type);
            if (now == type)
                return task;
            if (m_Copies.TryGetValue(task, out object known))
                return known;
            return Remember(task, typeof(DataCopier).GetMethod(nameof(Follow), BindingFlags.Instance | BindingFlags.NonPublic)
                .MakeGenericMethod(type.GetGenericArguments()[0], now.GetGenericArguments()[0]).Invoke(this, new[] { task }));
        }

        /// <summary>Work that is still running goes on in the old code; its result is brought over when it's done.</summary>
        Task<TNow> Follow<TOld, TNow>(Task<TOld> task)
        {
            BuildTypes types = m_Types;
            var result = new TaskCompletionSource<TNow>();
            task.ContinueWith(done =>
            {
                try
                {
                    if (done.IsCanceled)
                        result.SetCanceled();
                    else if (done.IsFaulted)
                        result.SetException(done.Exception.InnerExceptions);
                    else
                        result.SetResult((TNow)new DataCopier(types).Copy(done.Result, typeof(TNow))); // on another thread, so not this copier
                }
                catch (Exception e) { result.SetException(e); }
            }, TaskContinuationOptions.ExecuteSynchronously);
            return result.Task;
        }

        /// <summary>Whether the compiler made this field for an event: the handlers that were added to it.</summary>
        public static bool IsEvent(FieldInfo field) => typeof(Delegate).IsAssignableFrom(field.FieldType)
            && field.DeclaringType.GetEvent(field.Name, kDeclared) != null;

        public static string FullNameOf(FieldInfo field) => $"{field.DeclaringType.Name}.{NameOf(field)}";

        /// <summary>A field by the name its author knows: the property, if the compiler made it for one.</summary>
        public static string NameOf(FieldInfo field) =>
            field.Name.StartsWith("<") && field.Name.EndsWith(">k__BackingField") ? field.Name.Substring(1, field.Name.IndexOf('>') - 1) : field.Name;

        static string NameOf(Type type) => type.IsGenericType
            ? $"{type.Name.Split('`')[0]}<{string.Join(", ", type.GetGenericArguments().Select(NameOf))}>" : type.Name;
    }
}
