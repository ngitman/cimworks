// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Cimworks.TestRunner
{
    /// <summary>
    /// UnityEngine.JsonUtility, which isn't C# in the engine. It only knows what Unity can serialize: public fields and those
    /// with [SerializeField], if they are simple, of a type with [Serializable], or an array or list of these. The game copies
    /// its prefabs with it.
    /// </summary>
    static class UnityJson
    {
        const BindingFlags kInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        const int kDeepest = 10; // a class can contain itself

        static readonly ConcurrentDictionary<Type, FieldInfo[]> s_Fields = new ConcurrentDictionary<Type, FieldInfo[]>();

        /// <summary>The engine's own objects aren't copied. The JSON has a number for each.</summary>
        static readonly Dictionary<object, int> s_Numbers = new Dictionary<object, int>();
        static readonly List<object> s_Objects = new List<object>();

        public static string Write(object value, bool pretty)
        {
            var text = new StringBuilder();
            WriteFields(text, value, pretty, 1);
            return text.ToString();
        }

        static void WriteFields(StringBuilder text, object value, bool pretty, int depth) =>
            WriteList(text, "{}", pretty, depth, Fields(value.GetType()).Where(field => depth < kDeepest || IsSimple(field.FieldType)), field =>
            {
                text.Append('"').Append(field.Name).Append(pretty ? "\": " : "\":");
                WriteValue(text, field.GetValue(value), field.FieldType, pretty, depth);
            });

        static void WriteList<T>(StringBuilder text, string brackets, bool pretty, int depth, IEnumerable<T> items, Action<T> write)
        {
            text.Append(brackets[0]);
            bool isFirst = true;
            foreach (T item in items)
            {
                if (!isFirst)
                    text.Append(',');
                isFirst = false;
                NewLine(depth);
                write(item);
            }
            if (!isFirst)
                NewLine(depth - 1);
            text.Append(brackets[1]);

            void NewLine(int indent)
            {
                if (pretty)
                    text.Append('\n').Append(' ', indent * 4);
            }
        }

        static void WriteValue(StringBuilder text, object? value, Type type, bool pretty, int depth)
        {
            if (type == typeof(string))
                WriteText(text, (string?)value ?? "");
            else if (type == typeof(bool))
                text.Append((bool)value! ? "true" : "false");
            else if (type == typeof(float) || type == typeof(double))
            {
                string number = Convert.ToDouble(value).ToString("R", CultureInfo.InvariantCulture);
                text.Append(number).Append(number.All(c => char.IsDigit(c) || c == '-') ? ".0" : "");
            }
            else if (IsSimple(type))
                text.Append(Convert.ToDecimal(type == typeof(char) ? (ushort)(char)value! : value));
            else if (ItemType(type) is { } item)
                WriteList(text, "[]", pretty, depth + 1, (value as IEnumerable ?? Array.Empty<object>()).Cast<object?>(), v => WriteValue(text, v, item, pretty, depth + 1));
            else if (IsEngineClass(type))
                text.Append(pretty ? "{ \"instanceID\": " : "{\"instanceID\":").Append(Number(value)).Append(pretty ? " }" : "}");
            else
                WriteFields(text, value ?? New(type), pretty, depth + 1); // Unity has no null for these
        }

        static void WriteText(StringBuilder text, string value)
        {
            text.Append('"');
            foreach (char c in value)
                if (c == '"' || c == '\\')
                    text.Append('\\').Append(c);
                else if (c < ' ')
                    text.Append(c == '\n' ? "\\n" : c == '\r' ? "\\r" : c == '\t' ? "\\t" : $"\\u{(int)c:x4}");
                else
                    text.Append(c);
            text.Append('"');
        }

        static int Number(object? engineObject)
        {
            if (engineObject == null)
                return 0;
            lock (s_Numbers)
            {
                if (!s_Numbers.TryGetValue(engineObject, out int number))
                {
                    s_Objects.Add(engineObject);
                    s_Numbers[engineObject] = number = s_Objects.Count;
                }
                return number;
            }
        }

        /// <param name="target">What to write into, or null for a new object.</param>
        public static object Read(string json, object? target, Type type)
        {
            XElement root;
            try
            {
                using XmlDictionaryReader reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(json), XmlDictionaryReaderQuotas.Max);
                root = XElement.Load(reader);
            }
            catch (Exception e) when (e is XmlException || e is FormatException)
            {
                throw new ArgumentException($"JSON parse error: {e.Message}");
            }
            if (Kind(root) != "object")
                throw new ArgumentException("JSON must represent an object type.");
            target ??= New(type);
            ReadFields(root, target);
            return target;
        }

        static void ReadFields(XElement json, object target)
        {
            Dictionary<string, XElement> values = json.Elements().GroupBy(Name).ToDictionary(same => same.Key, same => same.Last());
            foreach (FieldInfo field in Fields(target.GetType()))
                if (values.TryGetValue(field.Name, out XElement value))
                    field.SetValue(target, ReadValue(value, field.FieldType, field.GetValue(target)));
        }

        static object? ReadValue(XElement json, Type type, object? old)
        {
            string kind = Kind(json);
            if (type == typeof(string))
                return json.Value;
            if (type == typeof(bool))
                return kind == "boolean" ? json.Value == "true" : kind == "number" && double.Parse(json.Value, CultureInfo.InvariantCulture) != 0;
            if (IsSimple(type))
                return ReadNumber(kind == "number" ? json.Value : "0", type.IsEnum ? Enum.GetUnderlyingType(type) : type, type);
            if (ItemType(type) is { } item)
            {
                XElement[] items = kind == "array" ? json.Elements().ToArray() : Array.Empty<XElement>();
                var array = Array.CreateInstance(item, items.Length);
                for (int i = 0; i < items.Length; i++)
                    array.SetValue(ReadValue(items[i], item, null), i);
                return type.IsArray ? array : Activator.CreateInstance(type, array);
            }
            if (IsEngineClass(type))
            {
                int number = (int?)json.Element("instanceID") ?? 0;
                lock (s_Numbers)
                    return number > 0 && number <= s_Objects.Count && type.IsInstanceOfType(s_Objects[number - 1]) ? s_Objects[number - 1] : null;
            }
            object value = old ?? New(type);
            if (kind == "object")
                ReadFields(json, value);
            return value;
        }

        static object ReadNumber(string text, Type type, Type fieldType)
        {
            if (type == typeof(float) || type == typeof(double))
                return Convert.ChangeType(double.Parse(text, CultureInfo.InvariantCulture), type);
            decimal whole = decimal.Truncate(decimal.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture));
            object number = type == typeof(char) ? (char)(ushort)whole : Convert.ChangeType(whole, type);
            return fieldType.IsEnum ? Enum.ToObject(fieldType, number) : number;
        }

        static string Kind(XElement json) => (string)json.Attribute("type");

        /// <summary>A name that XML doesn't allow is in an attribute.</summary>
        static string Name(XElement json) => (string?)json.Attribute("item") ?? json.Name.LocalName;

        static object New(Type type) => type.IsValueType || type.GetConstructor(kInstance, null, Type.EmptyTypes, null) != null
            ? Activator.CreateInstance(type, nonPublic: true) : FormatterServices.GetUninitializedObject(type);

        /// <summary>Those of the base classes first.</summary>
        static FieldInfo[] Fields(Type type) => s_Fields.GetOrAdd(type, _ =>
        {
            var fields = new List<FieldInfo>();
            for (Type? t = type; t != null && !IsFrom(t, "mscorlib") && !(t.IsClass && IsFrom(t, "UnityEngine")); t = t.BaseType)
                if (t.IsSerializable || IsFrom(t, "UnityEngine") || IsEngineClass(t))
                    fields.InsertRange(0, t.GetFields(kInstance | BindingFlags.DeclaredOnly).Where(IsSerialized));
            return fields.ToArray();
        });

        static bool IsSerialized(FieldInfo field) =>
            (field.IsPublic || Has(field, "SerializeField") || IsFrom(field.DeclaringType, "UnityEngine")) // a Rect has only private ones
            && !field.IsInitOnly && !field.IsNotSerialized && !Has(field, "SerializeReference")
            && (CanBeItem(field.FieldType) || ItemType(field.FieldType) is { } item && CanBeItem(item));

        static bool Has(FieldInfo field, string attribute) => field.CustomAttributes.Any(a => a.AttributeType.FullName == "UnityEngine." + attribute);

        static bool CanBeItem(Type type) => IsSimple(type) || IsEngineClass(type) || type.IsValueType && IsFrom(type, "UnityEngine")
            || type.IsSerializable && ItemType(type) == null && !type.IsAbstract && !typeof(Delegate).IsAssignableFrom(type) && !IsFrom(type, "mscorlib") && !IsFrom(type, "System");

        static bool IsSimple(Type type) => type == typeof(string) || type.IsEnum || type.IsPrimitive && type != typeof(IntPtr) && type != typeof(UIntPtr);

        /// <summary>A prefab, a texture, a curve: a class of the engine, or one that is made from it.</summary>
        static bool IsEngineClass(Type type)
        {
            for (Type? t = type; t is { IsClass: true }; t = t.BaseType)
                if (IsFrom(t, "UnityEngine"))
                    return true;
            return false;
        }

        static bool IsFrom(Type type, string dlls) => type.Assembly.GetName().Name.StartsWith(dlls, StringComparison.Ordinal);

        /// <summary>Of an array or a list. Null for anything else.</summary>
        static Type? ItemType(Type type) => type.IsArray ? type.GetArrayRank() == 1 ? type.GetElementType() : null
            : type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>) ? type.GetGenericArguments()[0] : null;
    }
}
