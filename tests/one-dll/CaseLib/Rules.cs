// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;

namespace Case.Rules
{
    public enum Level
    {
        Low,
#if V2
        Middle, // moves High from 1 to 2
#endif
        High,
    }

    /// <summary>Stays, because the component Marker has a field of it.</summary>
    public enum Side
    {
        Left,
#if CHANGEDLIB
        Middle,
#endif
        Right,
    }

    /// <summary>Data and logic in one class. V2 changes both.</summary>
    public class Rule
    {
        public string Name;
        public int Weight;
        public Level Level;
        public Rule Next;
        public List<int> Votes = new List<int>();
        private string m_Secret;
#if V2
        public List<string> Tags = new List<string> { "none" };
        public int Score() => Weight * 100;
#else
        public int Score() => Weight;
#endif
        public Rule() { }
        public Rule(string name, int weight) { Name = name; Weight = weight; m_Secret = name + "!"; }
        public string Secret => m_Secret;
    }

    public sealed class LongRule : Rule { public int Length; }

    public static class RuleBook
    {
        public static readonly Dictionary<string, Rule> All = new Dictionary<string, Rule>(StringComparer.OrdinalIgnoreCase);
        public static int Uses;
        public static Action<string> Log;
        public static event Action Changed;
#if V2
        public static int Limit = 20;
        public static readonly int[] Table = { 7, 8, 9 };
#else
        public static int Limit = 10;
        public static readonly int[] Table = { 1, 2, 3 };
#endif
        public static Rule Get(string name) => All.TryGetValue(name, out Rule rule) ? rule : null;
        public static void Raise() => Changed?.Invoke();
        public static bool HasHandlers => Changed != null;
    }
}
