// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later

// A mod with everything that could trip ModSplitter. Built once per Case; Entry.Run checks V2 running beside V1.
using System; using System.Collections.Generic; using System.Linq; using System.Reflection; using System.Threading.Tasks;
using Colossal.Serialization.Entities; using Game; using Game.Modding; using Unity.Burst; using Unity.Burst.Intrinsics; using Unity.Collections; using Unity.Entities; using Unity.Jobs;
namespace Case {
  internal sealed class KeepOnReloadAttribute : Attribute { }
  public enum Kind { A, B }
  public struct Inner { public int X; }
  public struct Marker : IComponentData { public int Value; internal Kind Kind; public Inner Inner; public Rules.Side Side; }
  public struct Item : IBufferElementData { public Entity E; }
  public sealed class CaseMod : IMod {
    internal static int s_Loads; public static string Name { get; private set; } = "startup";
    static string s_Logged; internal static void Connect() => Rules.RuleBook.Log = text => s_Logged = text + Name;
    internal static string LoggedBy(Action<string> log) { log?.Invoke(""); return s_Logged; }
    public void OnLoad(UpdateSystem u) { s_Loads++; Connect(); u.UpdateAt<StoreSystem>(SystemUpdatePhase.GameSimulation); Register(u);
#if V2
      u.UpdateAfter<NewSystem, Game.UI.InGame.SelectedInfoUISystem>(SystemUpdatePhase.UIUpdate);
#endif
    }
    static void Register(UpdateSystem u) { u.UpdateBefore<LogicSystem, StoreSystem>(SystemUpdatePhase.UIUpdate); }
    public void OnDispose() { }
#if CHANGEDMOD
    public static int Extra() => 1;
#endif
  }
  [KeepOnReload] internal static class Session {
    static int s_Count; private static readonly Dictionary<string, Row> s_Rows = new Dictionary<string, Row>();
    internal static int Bump() => ++s_Count; internal static Row Get(string k) { if (!s_Rows.TryGetValue(k, out var r)) s_Rows[k] = r = new Row(); return r; }
    internal static event Action Changed; internal static void Raise() => Changed?.Invoke();
    internal static T Pick<T>(IEnumerable<T> all) where T : struct => all.Last();
#if CHANGEDSESSION
    internal static int More() => 2;
#endif
  }
  internal sealed class Row { internal int Hits; private string m_Note = "n"; internal class Deep { internal int V = 5; } internal Deep D = new Deep(); internal string Note => m_Note; }
  public partial class StoreSystem : GameSystemBase, IDefaultSerializable, ISerializable {
    protected override void OnUpdate() { } public void SetDefaults(Context c) { }
    public void Serialize<TWriter>(TWriter w) where TWriter : IWriter => w.Write(1); public void Deserialize<TReader>(TReader r) where TReader : IReader { r.Read(out int _); } }
  [KeepOnReload] public partial class LogicSystem : GameSystemBase { int m_Kept = 1; protected override void OnUpdate() { } }
#if V2
  public partial class NewSystem : GameSystemBase { protected override void OnUpdate() { } }
#endif
#if NEWCOMPONENT
  public struct Another : IComponentData { public int Q; }
#endif
#if NEWSAVED
  public partial class Store2 : StoreSystem { }
#endif
  [BurstCompile] struct ChunkJob : IJobChunk { public ComponentTypeHandle<Marker> H; public BufferTypeHandle<Item> B; public NativeList<Marker> Out;
    public void Execute(in ArchetypeChunk c, int i, bool m, in v128 mask) { var a = c.GetNativeArray(ref H); var b = c.GetBufferAccessor(ref B); Out.Add(a[0]); if (b[0].Length > 0) Out.Add(default); } }
  static class Helper<T> where T : unmanaged, IComponentData { public static string What() => typeof(T).Assembly.GetName().Name + "/" + typeof(List<T>).GenericTypeArguments[0].Assembly.GetName().Name; }
  [AttributeUsage(AttributeTargets.Class)] class TagAttribute : Attribute { public Type T; public Rules.Side Side; public Rules.Level Level; public TagAttribute(Type t) { T = t; } }
  [Tag(typeof(Marker), Side = Rules.Side.Right, Level = Rules.Level.High)] public static class Entry {
    static IEnumerable<Marker> Iterate(int n) { for (int i = 0; i < n; i++) yield return new Marker { Value = i, Kind = Kind.B, Inner = new Inner { X = i * 2 }, Side = Rules.Side.Right }; }
    static async Task<Row> Later(string k) { await Task.Yield(); var r = Session.Get(k); r.Hits += 10; return r; }
    static int Version =>
#if V2
      2;
#else
      1;
#endif
    public static void Run(Assembly startup, Action<string, object, object> Is) {
      object Old(string type, string m, params object[] args) => startup.GetType("Case." + type).GetMethod(m, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static).Invoke(null, args);
      Is("runs the new code", Version, 2);
      Is("component is the startup type", typeof(Marker).Assembly, startup); Is("enum and struct inside it too", typeof(Kind).Assembly == startup && typeof(Inner).Assembly == startup, true);
      Is("iterator over a pinned struct, pinned generic method", Session.Pick(Iterate(4)).Inner.X, 6); Is("generic over a pinned type", Helper<Marker>.What(), "CaseMod/CaseMod");
      Old("Session", "Bump"); Is("static data is shared", Session.Bump(), 2);
      var row = (Row)Old("Session", "Get", "k"); row.Hits = 3; Is("objects cross both ways", Session.Get("k").Hits, 3); Is("async + internal member", Later("k").Result.Hits, 13); Is("nested class in a pinned one", row.D.V, 5);
      int raised = 0; Session.Changed += () => raised += row.Hits; Old("Session", "Raise"); Is("new lambda on a pinned event", raised, 13);
      Is("IMod statics", CaseMod.Name, "startup"); var tag = typeof(Entry).GetCustomAttribute<TagAttribute>(); Is("typeof in an attribute", tag.T, typeof(Marker)); Is("enums of the other DLL in it, one that stays and one that doesn't", (tag.Side, tag.Level), (Rules.Side.Right, Rules.Level.High));
      Is("a component's enum from the other DLL stays too", typeof(Rules.Side).Assembly.GetName().Name + Session.Pick(Iterate(2)).Side, "CaseLibRight"); static Rules.Side Later2(Rules.Side s = Rules.Side.Right) => s; Is("and as a default value", Later2(), Rules.Side.Right);
       Is("job handle type", typeof(ChunkJob).GetField("H").FieldType.GenericTypeArguments[0].Assembly, startup);
    }
  }
}
