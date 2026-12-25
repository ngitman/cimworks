// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Colossal.Json;

namespace Cimworks
{
    /// <summary>
    /// A city as a test wants it, from a JSON file. Whatever isn't understood is an error, because a misspelled word would
    /// otherwise give a city that isn't the one in the file.
    /// </summary>
    sealed class CityFile
    {
        /// <summary>Households of one kind. Several can live in the same district.</summary>
        public sealed class Group
        {
            /// <summary>The name of the district, or null for households that live in none.</summary>
            public string District;
            public int Households;
            /// <summary>For each household, from the first to the last in even steps.</summary>
            public float[] People, Savings, Happiness;
            /// <summary>Shares, in the order of the game's CitizenAge and of its levels of education.</summary>
            public float[] Ages, Education;
        }

        static readonly string[] s_Ages = { "child", "teen", "adult", "elderly" };
        static readonly string[] s_Education = { "uneducated", "poorly", "educated", "well", "highly" };

        /// <summary>A saved city to start from, or null for a new one.</summary>
        public string Save;
        /// <summary>The month, or null for the one that the city has anyway.</summary>
        public DateTime? Date;
        public int? Money;
        /// <summary>Whether the city gets all of the game's prefabs, or those that a described city needs.</summary>
        public bool AllPrefabs;
        public readonly List<Group> Groups = new List<Group>();

        public static CityFile Read(string path)
        {
            string file = Path.GetFileName(path);
            Variant json;
            try
            {
                json = JSON.Load(File.ReadAllText(path));
            }
            catch (Exception e) when (!(e is IOException))
            {
                throw new InvalidDataException($"{file} isn't valid JSON: {e.Message}");
            }
            var city = new CityFile();
            var all = new Section(json, file);
            city.Save = all.Text("save");
            if (all.Text("date") is string date)
                city.Date = DateTime.TryParseExact(date, "yyyy-M", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime month) ? month
                    : throw all.Wrong("date", "a year and a month, such as \"2026-03\"");
            city.Money = all.Number("money");
            city.AllPrefabs = all.Text("prefabs") is string prefabs && (prefabs == "all" ? true : throw all.Wrong("prefabs", "\"all\", or left out"));
            foreach (Section district in all.Sections("districts"))
            {
                city.Groups.Add(new Group
                {
                    District = district.Text("name"),
                    Households = district.Number("households") is int count ? count >= 0 ? count : throw district.Wrong("households", "0 or more") : 0,
                    People = district.Steps("people", 2.5f, atLeast: 1),
                    Savings = district.Steps("savings", 5000, atLeast: int.MinValue),
                    Happiness = district.Steps("happiness", 60, atLeast: 0, atMost: 100),
                    Ages = district.Shares("ages", s_Ages, 20, 10, 55, 15),
                    Education = district.Shares("education", s_Education, 20, 30, 30, 15, 5),
                });
                district.End();
            }
            all.End();
            return city;
        }

        /// <summary>One { } in the file.</summary>
        sealed class Section
        {
            readonly string m_Where;
            readonly ProxyObject m_Values;
            readonly List<string> m_Known = new List<string>();

            public Section(Variant json, string where)
            {
                m_Where = where;
                m_Values = json as ProxyObject ?? throw new InvalidDataException($"{where} has to be {{ … }}.");
            }

            T Get<T>(string key) where T : Variant => Get(key) is Variant value ? value as T ?? throw Wrong(key, Kind(typeof(T))) : null;

            Variant Get(string key)
            {
                m_Known.Add(key);
                return m_Values.TryGetValue(key, out Variant value) ? value : null;
            }

            static string Kind(Type type) => type == typeof(ProxyString) ? "a text" : type == typeof(ProxyNumber) ? "a number" : type == typeof(ProxyArray) ? "a list" : "{ … }";

            public Exception Wrong(string key, string expected) => new InvalidDataException($"{m_Where}: \"{key}\" has to be {expected}.");

            public string Text(string key) => Get<ProxyString>(key)?.ToString(CultureInfo.InvariantCulture);

            public int? Number(string key) => Get<ProxyNumber>(key) is ProxyNumber number ? Whole(key, number) : (int?)null;

            int Whole(string key, Variant number)
            {
                double value = number.ToDouble(CultureInfo.InvariantCulture);
                return value == Math.Floor(value) && Math.Abs(value) <= int.MaxValue ? (int)value : throw Wrong(key, "a whole number");
            }

            /// <summary>One number for all, or a list that starts with the lowest and ends with the highest.</summary>
            public float[] Steps(string key, float otherwise, float atLeast, float atMost = int.MaxValue)
            {
                Variant value = Get(key);
                if (value == null)
                    return new[] { otherwise };
                Variant[] steps = value is ProxyArray list ? list.ToArray() : new[] { value };
                if (steps.Length == 0 || steps.Any(step => !(step is ProxyNumber)))
                    throw Wrong(key, "a number, or a list of numbers from the lowest to the highest");
                float[] numbers = steps.Select(step => step.ToSingle(CultureInfo.InvariantCulture)).ToArray();
                return numbers.All(n => n >= atLeast && n <= atMost) ? numbers
                    : throw Wrong(key, atMost < int.MaxValue ? $"from {atLeast} to {atMost}" : $"{atLeast} or more");
            }

            /// <summary>How the people divide. The numbers don't have to add up to 100, and what isn't named gets none.</summary>
            public float[] Shares(string key, string[] names, params float[] otherwise)
            {
                if (Get<ProxyObject>(key) is not ProxyObject value)
                    return otherwise;
                var section = new Section(value, $"{m_Where}, \"{key}\"");
                float[] shares = names.Select(name => section.Steps(name, 0, atLeast: 0)).Select(steps => steps[0]).ToArray();
                section.End();
                return shares.Sum() > 0 ? shares : throw Wrong(key, "more than 0 in all");
            }

            public IEnumerable<Section> Sections(string key)
            {
                int number = 0;
                foreach (Variant json in Get<ProxyArray>(key) ?? new ProxyArray())
                    yield return new Section(json, $"{m_Where}, number {++number} of \"{key}\"");
            }

            /// <summary>Whatever nobody has asked for by now isn't known.</summary>
            public void End()
            {
                if (m_Values.Keys.FirstOrDefault(key => !m_Known.Contains(key)) is string unknown)
                    throw new InvalidDataException($"{m_Where}: there is no \"{unknown}\". There are {string.Join(", ", m_Known)}.");
            }
        }
    }
}
