// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later

// Data that a reload has to keep without being told to. Fill runs in V1, Check in V2 on what arrived there.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Case.Rules;
using Colossal.UI.Binding;
using Game;

namespace Case
{
    /// <summary>What a system makes for itself.</summary>
    public sealed class Reader : IDisposable
    {
        public bool IsDisposed;
        public void Dispose() => IsDisposed = true;
    }

    /// <summary>A class of the mod's own DLL.</summary>
    public sealed class Note
    {
        readonly string m_Text;
        public Rule About;
        public Note(string text, Rule about) { m_Text = text; About = about; }
        public string Text => m_Text;
#if V2
        public int Added;
#endif
    }

    public struct Pair { public Rule Rule; public int Number; }

    /// <summary>Data that tells others when it changes.</summary>
    public sealed class Store
    {
        public int Total;
        public event Action Changed;
        public void Raise() => Changed?.Invoke();
        public bool HasHandlers => Changed != null;
    }

    public partial class DataSystem : GameSystemBase
    {
        internal int Count;
        internal string Title { get; set; }
        internal Rule Favorite;
        internal List<Rule> Rules;
        internal readonly Dictionary<Rule, int> ByRule = new Dictionary<Rule, int>(); // by reference
        internal Dictionary<string, List<Rule>> Groups;
        internal HashSet<Level> Levels;
        internal Rule[] Array;
        internal Rule[,] Grid;
        internal Stack<Rule> Stack;
        internal ConcurrentQueue<Rule> Waiting;
        internal (Rule Rule, int Number) Tuple;
        internal Pair Pair;
        internal Level Level;
        internal Level? MaybeLevel;
        internal object Anything;
        internal Note Note;
        internal Task<Rule[]> Work;
        internal List<int> Numbers;
        internal IReadOnlyList<Rule> View;
        internal IReadOnlyDictionary<string, List<Rule>> GroupsView;
        internal LinkedList<Rule> Recent;
        internal Dictionary<string, LinkedListNode<Rule>> RecentByName;
        internal Lazy<Rule> Asked;
        internal Store Store;
        internal int StoreChanges;
        internal WeakReference<Rule> Weak;
        internal List<Store> Watched;
        internal Unity.Entities.Hash128 Source;
        internal Reader Reader;
        internal Func<int> Callback;
        internal ValueBinding<int> Shown;
        [NonSerialized] internal int Scratch;
#if V2
        internal long Resized;
        internal float Speed = 0.7f;
#else
        internal int Resized;
        internal float Speed = 0.5f;
#endif
        internal float Steady = 0.5f;

        protected override void OnUpdate() { }

        /// <summary>Stands in for OnCreate, which needs the game.</summary>
        internal void Start()
        {
            Reader = new Reader();
            Shown = new ValueBinding<int>("case", "shown", 0);
            Speed = new DataDefaults().Speed;
            Store = new Store();
            Store.Changed += () => StoreChanges++;
        }
    }

    internal sealed class DataDefaults
    {
#if V2
        internal float Speed = 0.7f;
#else
        internal float Speed = 0.5f;
#endif
    }

    /// <summary>Makes its reader later, and remembers that in a flag that would be wrong in a new build.</summary>
    public partial class LateSystem : GameSystemBase
    {
        internal bool IsReady;
        internal Reader Reader;
        protected override void OnUpdate() { }
    }

    /// <summary>Makes its reader when a city is loaded.</summary>
    public partial class CitySystem : GameSystemBase
    {
        internal bool IsReady;
        internal Reader Reader;
        protected override void OnUpdate() { }
    }

    /// <summary>Marked by hand: only what is marked is kept.</summary>
    public partial class ByHandSystem : GameSystemBase
    {
        [KeepOnReload] internal Rule Marked;
        [KeepOnReload] internal int MarkedNumber { get; set; }
        internal int Unmarked;
        protected override void OnUpdate() { }
    }

    public static class Data
    {
        static int s_Total;
        static DataSystem s_System;
        static readonly Note s_Best = new Note("best", null);
        static readonly System.Text.StringBuilder s_Words = new System.Text.StringBuilder();
        static readonly ConditionalWeakTable<object, Note> s_Attached = new ConditionalWeakTable<object, Note>();
        static readonly Lazy<Note> s_Single = new Lazy<Note>(() => new Note("single", null));
        static readonly FieldInfo s_Weight = typeof(Rule).GetField("Weight");
#if V2
        static readonly Lazy<int> s_Answer = new Lazy<int>(() => 2);
#else
        static readonly Lazy<int> s_Answer = new Lazy<int>(() => 1);
#endif
        static Store s_Store;

        static T New<T>() => (T)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(T));

        public static object[] Create() => new object[] { New<DataSystem>(), New<LateSystem>(), New<ByHandSystem>(), New<CitySystem>() };

        public static void Start(object[] systems) => ((DataSystem)systems[0]).Start();

        public static void Fill(object[] systems)
        {
            var data = (DataSystem)systems[0];
            Rule a = new Rule("a", 1) { Level = Level.High }, b = new LongRule { Name = "b", Weight = 2, Length = 9 };
            (a.Next, b.Next) = (b, a); // a circle
            a.Votes.Add(5);
            data.Count = 6;
            data.Title = "title";
            data.Favorite = a;
            data.Rules = new List<Rule> { a, b, null };
            typeof(DataSystem).GetField("ByRule", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                .SetValue(data, new Dictionary<Rule, int> { { a, 10 }, { b, 20 } });
            data.Groups = new Dictionary<string, List<Rule>>(StringComparer.OrdinalIgnoreCase) { { "All", data.Rules } };
            data.Levels = new HashSet<Level> { Level.High };
            data.Array = new[] { b };
            data.Grid = new[,] { { a, null, b }, { null, b, a } };
            data.Stack = new Stack<Rule>(new[] { a, b });
            data.Waiting = new ConcurrentQueue<Rule>(new[] { a, b });
            data.Tuple = (a, 3);
            data.Pair = new Pair { Rule = b, Number = 4 };
            data.Level = Level.High;
            data.MaybeLevel = Level.High;
            data.Anything = a;
            data.Note = new Note("note", b);
            data.Numbers = new List<int> { 1, 2 };
            data.View = data.Rules.AsReadOnly();
            data.GroupsView = new System.Collections.ObjectModel.ReadOnlyDictionary<string, List<Rule>>(data.Groups);
            data.Recent = new LinkedList<Rule>(new[] { a, b });
            data.RecentByName = new Dictionary<string, LinkedListNode<Rule>> { { "b", data.Recent.Last } };
            data.Asked = new Lazy<Rule>(() => b);
            _ = data.Asked.Value;
            data.Store.Total = 5;
            data.Weak = new WeakReference<Rule>(a);
            data.Watched = new List<Store> { new Store() };
            data.Watched[0].Changed += () => s_Total++;
            data.Source = new Unity.Entities.Hash128(1, 2, 3, 4);
            data.Callback = () => 1;
            data.Shown.Update(42);
            data.Scratch = 99;
            data.Resized = 77;
            data.Speed = 0.9f;
            data.Steady = 0.9f;
            data.Work = Task.Run(async () => { await Task.Delay(200); return new[] { new Rule("late", 8) }; });

            var late = (LateSystem)systems[1];
            (late.IsReady, late.Reader) = (true, new Reader());
            var marked = (ByHandSystem)systems[2];
            (marked.Marked, marked.MarkedNumber, marked.Unmarked) = (a, 12, 13);

            var city = (CitySystem)systems[3];
            (city.IsReady, city.Reader) = (true, new Reader());

            RuleBook.All["First"] = a;
            RuleBook.Uses = 3;
            RuleBook.Limit = 11;
            RuleBook.Changed += () => s_Total++;
            s_Total = 21;
            s_System = data;
            s_Best.About = a;
            s_Words.Append("words");
            s_Attached.Add(StringComparer.Ordinal, new Note("attached", b));
            s_Single.Value.About = a;
            _ = s_Answer.Value;
            s_Store = new Store { Total = 6 };
            s_Store.Changed += () => s_Total++;
        }

        /// <summary>What many systems do in OnDestroy.</summary>
        public static void Stop(object[] systems)
        {
            var data = (DataSystem)systems[0];
            Rule a = data.Favorite;
            data.Rules.Clear();
            data.ByRule.Clear();
            data.Groups.Clear();
            data.Numbers.Clear();
            data.Stack.Clear();
            data.Recent.Clear();
            data.RecentByName.Clear();
            while (data.Waiting.TryDequeue(out _)) { }
            a.Votes.Clear();
            (a.Weight, a.Next, data.Array[0], data.Grid[0, 0], data.Note.About) = (0, null, null, null, null);
            (data.Count, data.Favorite) = (0, null);
            data.Reader.Dispose();
        }

        /// <summary>And in OnGameLoadingComplete, to start empty in every city.</summary>
        public static void Load(object[] systems)
        {
            Stop(systems);
            var data = (DataSystem)systems[0];
            data.Rules = new List<Rule>();
            data.Shown.Update(0);
            data.Reader = new Reader();
            RuleBook.All.Clear();
            RuleBook.Uses = 0;
            ((CitySystem)systems[3]).Reader = new Reader();
        }

#if V2
        public static void Check(object[] systems, Action<string, object, object> Is)
        {
            var data = (DataSystem)systems[0];
            Rule a = data.Favorite, b = data.Rules[1];
            Is("numbers and text", data.Count + data.Title, "6title");
            Is("object of a changed class", a.Name + a.Weight + a.Secret + a.Votes.Single(), "a1a!5");
            Is("it runs the new code", a.Score(), 100);
            Is("its new field has its first value", a.Tags.Single(), "none");
            Is("enum by name, though its number moved", (a.Level, data.Level, data.MaybeLevel, data.Levels.Single()), (Level.High, Level.High, (Level?)Level.High, Level.High));
            Is("shared objects stay shared", ReferenceEquals(data.Rules[0], a) && ReferenceEquals(data.Anything, a) && ReferenceEquals(data.Tuple.Rule, a) && ReferenceEquals(data.Array[0], b), true);
            Is("circle, derived class", ReferenceEquals(a.Next, b) && ReferenceEquals(b.Next, a) && ((LongRule)b).Length == 9, true);
            Is("null in a list", data.Rules.Count == 3 && data.Rules[2] == null, true);
            Is("dictionary by reference", (data.ByRule[a], data.ByRule[b]), (10, 20));
            Is("dictionary keeps its comparer", ReferenceEquals(data.Groups["ALL"], data.Rules), true);
            Is("grid", ReferenceEquals(data.Grid[0, 2], b) && ReferenceEquals(data.Grid[1, 2], a) && data.Grid[1, 0] == null, true);
            Is("stack order", ReferenceEquals(data.Stack.Pop(), b) && ReferenceEquals(data.Stack.Pop(), a), true);
            Is("queue for several threads", data.Waiting.TryDequeue(out Rule first) && ReferenceEquals(first, a) && data.Waiting.Count == 1, true);
            Is("tuple and struct", data.Tuple.Number + data.Pair.Number + data.Pair.Rule.Name, "7b");
            Is("class of the mod's own DLL", data.Note.Text + data.Note.About.Name, "noteb");
            Is("list of numbers", data.Numbers.Sum(), 3);
            Is("an ID, though its type is from Unity.Entities", data.Source, new Unity.Entities.Hash128(1, 2, 3, 4));
            Is("a field that became long", data.Resized, 77L);
            Is("first value changed in the code", data.Speed, 0.7f);
            Is("first value not changed", data.Steady, 0.9f);
            Is("[NonSerialized]", data.Scratch, 0);
            Is("what a system made for itself", data.Reader != null && !data.Reader.IsDisposed && data.Callback == null, true);
            Is("value of a UI binding", data.Shown.value, 42);
            Is("work that was running", data.Work.Result.Single().Score(), 800);
            data.Rules.Add(a);
            Is("read-only view, which still follows its list", ReferenceEquals(data.View[1], b) && data.View.Count == 4, true);
            Is("read-only dictionary", ReferenceEquals(data.GroupsView["ALL"], data.Rules), true);
            LinkedListNode<Rule> node = data.RecentByName["b"];
            Is("linked list, and a node of it elsewhere", ReferenceEquals(node.List, data.Recent) && ReferenceEquals(node, data.Recent.Last)
                && ReferenceEquals(node.Previous.Value, a) && data.Recent.Count == 2, true);
            Is("Lazy that was asked before", data.Asked.IsValueCreated && ReferenceEquals(data.Asked.Value, b), true);
            data.Store.Raise();
            Is("object with an event: its data, and only the new handler", (data.Store.Total, data.StoreChanges, s_Total), (5, 1, 21));
            Is("what can't be kept starts over", data.Weak == null && data.Watched == null, true);

            var late = (LateSystem)systems[1];
            Is("a system that lost its reader starts over", late.IsReady, false);
            Is("a system that gets its reader when a city is loaded", ((CitySystem)systems[3]).IsReady, true);
            var marked = (ByHandSystem)systems[2];
            Is("marked by hand", (ReferenceEquals(marked.Marked, a), marked.MarkedNumber, marked.Unmarked), (true, 12, 0));

            Is("static data", (RuleBook.Uses, s_Total, s_Words.ToString()), (3, 21, "words"));
            Is("static object of a changed class", ReferenceEquals(s_Best.About, a), true);
            Is("static dictionary, used by compiled code", ReferenceEquals(RuleBook.Get("FIRST"), a), true);
            Is("static first value and table changed in the code", (RuleBook.Limit, RuleBook.Table[0]), (20, 7));
            Is("callback that OnLoad had set", CaseMod.LoggedBy(RuleBook.Log), "startup");
            Is("handlers of the old build are gone", RuleBook.HasHandlers, false);
            Is("old system in a static field", s_System == null, true);
            Is("weak table", s_Attached.TryGetValue(StringComparer.Ordinal, out Note attached) && ReferenceEquals(attached.About, b), true);
            Is("static Lazy", s_Single.IsValueCreated && s_Single.Value.Text == "single" && ReferenceEquals(s_Single.Value.About, a), true);
            Is("static Lazy whose lambda changed in the code", s_Answer.Value, 2);
            Is("reflection on a class that changed", s_Weight.GetValue(a), 1);
            Is("static object with an event", (s_Store?.Total, s_Store?.HasHandlers), ((int?)6, (bool?)false));
        }
#endif
    }
}
