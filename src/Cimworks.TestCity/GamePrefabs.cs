// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Threading;
using Colossal.IO.AssetDatabase;
using Game.Prefabs;
using Game.SceneFlow;
using Unity.Entities;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Cimworks
{
    /// <summary>
    /// The game's own prefabs, read without Unity. The file doesn't name the fields: the game's classes tell which come in
    /// which order, by Unity's rules, and each object has to end exactly where the file says that it does.
    /// </summary>
    sealed class GamePrefabs : IDisposable
    {
        /// <summary>
        /// What stands in a city, how it looks and how it sounds: most of the game's 50,000 prefabs. A city that is only
        /// described gets the others: settings, zones, people, companies, policies and so on, with whatever those refer to.
        /// </summary>
        static readonly Type[] s_Things = { typeof(ObjectPrefab), typeof(NetPrefab), typeof(RenderPrefabBase), typeof(EffectPrefab) };

        static (AssetLibrary Library, AssetDatabaseResources Own) s_Some, s_All;

        readonly AssetFile m_File;
        readonly Dictionary<long, (AssetFile.Entry Entry, Type Type)> m_Entries = new Dictionary<long, (AssetFile.Entry, Type)>();
        readonly Dictionary<long, Object> m_Objects = new Dictionary<long, Object>();
        readonly Dictionary<(int File, long Id), Object> m_Others = new Dictionary<(int, long), Object>();
        readonly Dictionary<Type, Func<object>> m_Readers = new Dictionary<Type, Func<object>>();
        readonly Dictionary<Type, Field[]> m_Fields = new Dictionary<Type, Field[]>();
        readonly List<AssetFile.Entry> m_Found = new List<AssetFile.Entry>(); // but not read yet
        Func<Type, bool> m_Follow;

        struct Field
        {
            public Action<object, object> Set;
            public Func<object> Read;
            public bool IsSmall;
        }

        GamePrefabs(string data)
        {
            Dictionary<long, Type> classes = Classes(Path.Combine(data, "globalgamemanagers.assets"));
            m_File = new AssetFile(Path.Combine(data, "resources.assets"));
            foreach (AssetFile.Entry entry in m_File.Objects)
                if (entry.Class == 114 && classes.TryGetValue(m_File.Scripts[entry.Script], out Type type))
                    m_Entries.Add(entry.Id, (entry, type));
        }

        public void Dispose() => m_File.Dispose();

        /// <summary>The game's classes of which the file has objects, by the number of their script.</summary>
        static Dictionary<long, Type> Classes(string path)
        {
            var assemblies = new[] { typeof(PrefabBase).Assembly, typeof(AssetDatabaseResources).Assembly }.ToDictionary(a => a.GetName().Name);
            var classes = new Dictionary<long, Type>();
            using var file = new AssetFile(path);
            foreach (AssetFile.Entry entry in file.Objects.Where(e => e.Class == 115))
            {
                file.MoveTo(entry);
                file.Text();
                file.Skip(20);
                string name = file.Text(), space = file.Text();
                if (assemblies.TryGetValue(file.Text(), out Assembly assembly)
                    && assembly.GetType(space.Length == 0 ? name : space + "." + name) is Type type
                    && typeof(ScriptableObject).IsAssignableFrom(type) && !type.IsAbstract)
                    classes.Add(entry.Id, type);
            }
            return classes;
        }

        /// <summary>Adds the game's prefabs to a world, as the game does when it starts. They are read once in a run.</summary>
        /// <param name="world">A world with the game's systems.</param>
        /// <param name="all">Also the <see cref="s_Things"/>, which takes three times as long.</param>
        public static void AddTo(World world, bool all)
        {
            ref (AssetLibrary Library, AssetDatabaseResources Own) prefabs = ref all ? ref s_All : ref s_Some;
            if (prefabs.Library is null)
                prefabs = Read(type => all || !s_Things.Any(things => things.IsAssignableFrom(type)));
            Hidden.Set(AssetDatabase.global, "m_Resources", prefabs.Own);
            prefabs.Library.Load(world.GetExistingSystemManaged<PrefabSystem>(), CancellationToken.None);
        }

        /// <returns>The library, and the table by which the game knows its own prefabs.</returns>
        static (AssetLibrary, AssetDatabaseResources) Read(Func<Type, bool> wanted)
        {
            using var prefabs = new GamePrefabs(Path.Combine(Path.GetDirectoryName(typeof(PrefabBase).Assembly.Location), ".."));
            var library = (AssetLibrary)prefabs.ReadOne(typeof(AssetLibrary), type => type == typeof(AssetCollection));
            prefabs.ReadFound(type => type == typeof(AssetCollection) || wanted(type)); // the collections, one inside another
            var own = (AssetDatabaseResources)prefabs.ReadOne(typeof(AssetDatabaseResources), type => type == typeof(UnityObjectsMap));
            prefabs.ReadFound(_ => false);
            foreach (Object made in prefabs.m_Objects.Values)
                Finish(made);
            foreach (PrefabBase prefab in prefabs.m_Objects.Values.OfType<PrefabBase>())
                s_Enable(prefab);
            return (library, own);
        }

        static readonly Action<PrefabBase> s_Enable =
            (Action<PrefabBase>)typeof(PrefabBase).GetMethod("OnEnable", Hidden.kAny).CreateDelegate(typeof(Action<PrefabBase>));

        /// <summary>What Unity does when an object is complete. References to what wasn't read go first: the game doesn't expect any.</summary>
        static void Finish(Object made)
        {
            if (made is AssetCollection collection)
                collection.m_Prefabs.RemoveAll(prefab => prefab is null);
            else if (made is UnityObjectsMap map)
            {
                var keys = (string[])Hidden.Get(map, "m_Keys");
                var values = (Object[])Hidden.Get(map, "m_Values");
                int[] read = Enumerable.Range(0, values.Length).Where(i => values[i] is object).ToArray();
                Hidden.Set(map, "m_Keys", read.Select(i => keys[i]).ToArray());
                Hidden.Set(map, "m_Values", read.Select(i => values[i]).ToArray());
            }
            (made as ISerializationCallbackReceiver)?.OnAfterDeserialize();
        }

        Object ReadOne(Type type, Func<Type, bool> follow)
        {
            AssetFile.Entry entry = m_Entries.Values.Single(e => e.Type == type).Entry;
            m_Follow = follow;
            var made = (Object)Activator.CreateInstance(type, nonPublic: true);
            m_Objects.Add(entry.Id, made);
            ReadObject(entry);
            return made;
        }

        void ReadFound(Func<Type, bool> wanted)
        {
            while (m_Found.Count > 0)
            {
                AssetFile.Entry[] now = m_Found.OrderBy(e => e.Offset).ToArray();
                m_Found.Clear();
                foreach (AssetFile.Entry entry in now)
                {
                    m_Follow = m_Entries[entry.Id].Type is Type type && (type == typeof(AssetCollection) || type == typeof(UnityObjectsMap)) ? wanted : _ => true;
                    ReadObject(entry);
                }
            }
        }

        void ReadObject(AssetFile.Entry entry)
        {
            Object target = m_Objects[entry.Id];
            m_File.MoveTo(entry);
            m_File.Skip(28); // its GameObject, whether it is enabled, and its script
            target.name = m_File.Text();
            try
            {
                ReadFields(target, target.GetType());
            }
            catch (EndOfStreamException)
            {
                throw new InvalidDataException($"{target.GetType().Name} {target.name}: ends too early");
            }
            if (m_File.Left != 0)
                throw new InvalidDataException($"{target.GetType().Name} {target.name}: {m_File.Left} bytes left");
        }

        /// <summary>The object that another refers to. It is read later, and what isn't one of the game's own classes stays empty.</summary>
        Object Find(int file, long id, Type type)
        {
            if (id == 0)
                return null;
            if (file == 0 && m_Entries.TryGetValue(id, out var entry))
            {
                if (!m_Objects.TryGetValue(id, out Object found))
                {
                    if (!m_Follow(entry.Type))
                        return null;
                    m_Objects.Add(id, found = (Object)Activator.CreateInstance(entry.Type, nonPublic: true));
                    m_Found.Add(entry.Entry);
                }
                return type.IsInstanceOfType(found) ? found : null;
            }
            if (type.IsAbstract)
                return null;
            if (!m_Others.TryGetValue((file, id), out Object other)) // a texture, a sound, and so on
            {
                other = (Object)FormatterServices.GetUninitializedObject(type);
                IntPtr native = Marshal.AllocHGlobal(16);
                Marshal.WriteInt64(native, -1000 - m_Others.Count);
                Hidden.Set(other, "m_CachedPtr", native);
                m_Others.Add((file, id), other);
            }
            return type.IsInstanceOfType(other) ? other : null;
        }

        // ---- Unity's rules for fields

        /// <summary>Unity's own types that are stored field by field.</summary>
        static readonly HashSet<Type> s_ByField = new HashSet<Type>
        {
            typeof(Vector2), typeof(Vector3), typeof(Vector4), typeof(Vector2Int), typeof(Vector3Int), typeof(Quaternion),
            typeof(Color), typeof(Rect), typeof(RectInt), typeof(Bounds), typeof(BoundsInt), typeof(LayerMask),
        };

        static bool IsList(Type type) => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>);

        static bool IsStored(Type type, bool inList = false)
        {
            if (type.IsEnum)
                type = Enum.GetUnderlyingType(type);
            if (type.IsPrimitive)
                return type != typeof(IntPtr) && type != typeof(UIntPtr);
            if (type == typeof(string) || type == typeof(AnimationCurve) || type == typeof(Gradient) || type == typeof(Color32)
                || type == typeof(Matrix4x4) || typeof(Object).IsAssignableFrom(type) || s_ByField.Contains(type))
                return true;
            if (type.IsArray)
                return !inList && type.GetArrayRank() == 1 && IsStored(type.GetElementType(), true);
            if (IsList(type))
                return !inList && IsStored(type.GetGenericArguments()[0], true);
            string from = type.Assembly.GetName().Name;
            return type.IsSerializable && !type.IsAbstract && !type.IsPointer && !typeof(Delegate).IsAssignableFrom(type)
                && from != "mscorlib" && !from.StartsWith("System", StringComparison.Ordinal);
        }

        /// <summary>Numbers of less than four bytes. After one, Unity goes on at the next multiple of four, but not inside a list.</summary>
        static bool IsSmall(Type type)
        {
            if (type.IsEnum)
                type = Enum.GetUnderlyingType(type);
            return type == typeof(bool) || type == typeof(byte) || type == typeof(sbyte) || type == typeof(short) || type == typeof(ushort) || type == typeof(char);
        }

        Field[] Fields(Type type)
        {
            if (m_Fields.TryGetValue(type, out Field[] fields))
                return fields;
            var classes = new List<Type>();
            for (Type t = type; t != null && t != typeof(ScriptableObject) && t != typeof(object) && t != typeof(ValueType); t = t.BaseType)
                classes.Insert(0, t);
            return m_Fields[type] = classes
                .SelectMany(t => t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                .Where(f => s_ByField.Contains(type) || !f.IsInitOnly && !f.IsNotSerialized && (f.IsPublic || f.IsDefined(typeof(SerializeField), false)))
                .Where(f => IsStored(f.FieldType))
                .Select(f => new Field { Set = Setter(f), Read = Reader(f.FieldType), IsSmall = IsSmall(f.FieldType) })
                .ToArray();
        }

        void ReadFields(object target, Type type)
        {
            foreach (Field field in Fields(type))
            {
                field.Set(target, field.Read());
                if (field.IsSmall)
                    m_File.Align();
            }
        }

        /// <summary>FieldInfo.SetValue is too slow for millions of values.</summary>
        static Action<object, object> Setter(FieldInfo field)
        {
            var method = new DynamicMethod("Set" + field.Name, null, new[] { typeof(object), typeof(object) }, typeof(GamePrefabs), skipVisibility: true);
            ILGenerator il = method.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(field.DeclaringType.IsValueType ? OpCodes.Unbox : OpCodes.Castclass, field.DeclaringType);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Unbox_Any, field.FieldType);
            il.Emit(OpCodes.Stfld, field);
            il.Emit(OpCodes.Ret);
            return (Action<object, object>)method.CreateDelegate(typeof(Action<object, object>));
        }

        Func<object> Reader(Type type) => m_Readers.TryGetValue(type, out Func<object> reader) ? reader : m_Readers[type] = NewReader(type);

        Func<object> NewReader(Type type)
        {
            if (type.IsEnum)
            {
                Func<object> number = Reader(Enum.GetUnderlyingType(type));
                return () => Enum.ToObject(type, number());
            }
            switch (Type.GetTypeCode(type))
            {
                case TypeCode.Boolean: return () => m_File.Byte() != 0;
                case TypeCode.Byte: return () => m_File.Byte();
                case TypeCode.SByte: return () => (sbyte)m_File.Byte();
                case TypeCode.Int16: return () => (short)m_File.UShort();
                case TypeCode.UInt16: return () => m_File.UShort();
                case TypeCode.Char: return () => (char)m_File.UShort();
                case TypeCode.Int32: return () => m_File.Int();
                case TypeCode.UInt32: return () => (uint)m_File.Int();
                case TypeCode.Int64: return () => m_File.Long();
                case TypeCode.UInt64: return () => (ulong)m_File.Long();
                case TypeCode.Single: return () => m_File.Float();
                case TypeCode.Double: return () => BitConverter.Int64BitsToDouble(m_File.Long());
                case TypeCode.String: return () => m_File.Text();
            }
            if (type == typeof(Color32))
                return () => new Color32(m_File.Byte(), m_File.Byte(), m_File.Byte(), m_File.Byte());
            if (type == typeof(Matrix4x4))
                return ReadMatrix;
            if (type == typeof(AnimationCurve))
                return ReadCurve;
            if (type == typeof(Gradient)) // only for how things look
                return () => { m_File.Skip(168); return null; };
            if (typeof(Object).IsAssignableFrom(type))
                return () => Find(m_File.Int(), m_File.Long(), type);
            if (type.IsArray)
                return ArrayReader(type.GetElementType());
            if (IsList(type))
                return ListReader(type);
            bool hasConstructor = !type.IsValueType && type.GetConstructor(Type.EmptyTypes) != null;
            return () =>
            {
                object value = hasConstructor ? Activator.CreateInstance(type) : FormatterServices.GetUninitializedObject(type);
                ReadFields(value, type);
                return value;
            };
        }

        /// <summary>Unity stores it row by row, but the type has its fields column by column.</summary>
        object ReadMatrix()
        {
            var matrix = new Matrix4x4();
            for (int row = 0; row < 4; row++)
                for (int column = 0; column < 4; column++)
                    matrix[row, column] = m_File.Float();
            return matrix;
        }

        object ReadCurve()
        {
            var keys = new Keyframe[m_File.Count(28)];
            for (int i = 0; i < keys.Length; i++)
                keys[i] = new Keyframe(m_File.Float(), m_File.Float(), m_File.Float(), m_File.Float())
                {
                    weightedMode = (WeightedMode)m_File.Int(),
                    inWeight = m_File.Float(),
                    outWeight = m_File.Float(),
                };
            m_File.Skip(12); // what is before the first key and after the last, and in which order angles turn
            return new AnimationCurve(keys);
        }

        Func<object> ArrayReader(Type item)
        {
            if (item.IsPrimitive)
            {
                int size = item == typeof(bool) ? 1 : item == typeof(char) ? 2 : Marshal.SizeOf(item);
                return () =>
                {
                    int count = m_File.Count(size);
                    Array numbers = Array.CreateInstance(item, count);
                    m_File.Copy(numbers, count * size);
                    m_File.Align();
                    return numbers;
                };
            }
            Func<object> read = Reader(item);
            return () =>
            {
                Array items = Array.CreateInstance(item, m_File.Count(IsSmall(item) ? 1 : 0));
                for (int i = 0; i < items.Length; i++)
                    items.SetValue(read(), i);
                m_File.Align();
                return items;
            };
        }

        Func<object> ListReader(Type list)
        {
            Type item = list.GetGenericArguments()[0];
            Func<object> read = Reader(item);
            return () =>
            {
                var items = (IList)Activator.CreateInstance(list);
                for (int left = m_File.Count(IsSmall(item) ? 1 : 0); left > 0; left--)
                    items.Add(read());
                m_File.Align();
                return items;
            };
        }
    }
}
