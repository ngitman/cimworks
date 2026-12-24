// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later

// Splits a new build of a mod against its startup build, loads both, and checks the result:
//   SplitTest <game's Managed folder> <startup folder> <new build's folder> <mod> [run | list]
//   run:  the case mod's own checks, and what became of its data
//   list: what a reload keeps of each system of the mod
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HotReload;

static class Program
{
    const BindingFlags kAll = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
    static readonly Dictionary<string, Assembly> s_Hot = new Dictionary<string, Assembly>();
    static int s_Failed;

    static int Main(string[] args)
    {
        try { return Run(args[0], args[1], args[2], args[3], args.Skip(4).FirstOrDefault()); }
        catch (Exception e)
        {
            Console.WriteLine("THREW " + e);
            return 2;
        }
    }

    static int Run(string managed, string startupFolder, string buildFolder, string mod, string mode)
    {
        AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
        {
            string name = new AssemblyName(e.Name).Name;
            return s_Hot.TryGetValue(name, out Assembly hot) ? hot : AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == name);
        };
        Dictionary<string, DllFile> startup = ReadAll(startupFolder), builds = ReadAll(buildFolder);
        List<ModSplitter.Dll> dlls = ModDlls.Choose(mod, builds, startup);
        Console.WriteLine("DLLS " + string.Join(", ", dlls.Select(d => d.Name + (d.IsReplaced ? " (replaced)" : ""))));
        var loaded = dlls.Where(d => startup.ContainsKey(d.Name)).ToDictionary(d => d.Name, d => Assembly.Load(startup[d.Name].Image));

        var timer = System.Diagnostics.Stopwatch.StartNew();
        ModSplitter.Result split = ModSplitter.Split(dlls, ".hot1", managed);
        Console.WriteLine($"SPLIT in {timer.ElapsedMilliseconds} ms");
        foreach (ModSplitter.HotDll dll in split.Dlls)
            foreach (var pinned in dll.Pinned.Where(p => !p.Key.Contains("<")))
                Console.WriteLine($"  STAYS {pinned.Key}: {pinned.Value}");
        split.Notes.ForEach(n => Console.WriteLine("NOTE " + n));
        split.NeedsRestart.ForEach(n => Console.WriteLine("RESTART " + n));
        Console.WriteLine("SCHEDULE " + string.Join("; ", split.Schedule.Select(s => $"{s.Method} {s.System.Name}{(s.Other != null ? "/" + s.Other.Value.Name : "")}@{s.Phase}")));
        if (split.NeedsRestart.Count > 0)
            return 1;

        foreach (ModSplitter.HotDll dll in split.Dlls)
            Is($"{dll.HotName}: calls that Unity's generators replace", string.Join(", ", StillToReplace(dll.Image)), "");

        var known = new ConcurrentDictionary<Assembly, string>();
        BuildTypes before = new BuildTypes(known, loaded), now = new BuildTypes(known, loaded);
        foreach (ModSplitter.HotDll dll in split.Dlls)
        {
            Assembly hot = s_Hot[dll.HotName] = dll.Symbols != null ? Assembly.Load(dll.Image, dll.Symbols) : Assembly.Load(dll.Image);
            now.Replace(dll.Name, hot, dll.Pinned.Keys);
        }
        var changed = new HashSet<(string, string)>(split.Dlls.Where(d => startup.ContainsKey(d.Name))
            .SelectMany(d => FieldInitializers.Changed(startup[d.Name].Image, dlls.First(x => x.Name == d.Name).Image)));
        if (mode == "run")
            CheckCaseMod(before, now, mod, changed);
        // Mono can't look up some references to fields of generic types this way, in untouched builds either.
        var usual = new HashSet<string>(loaded.Values.SelectMany(a => CheckCode(a, out _)).Select(WithoutToken));
        foreach (Assembly hot in s_Hot.Values)
        {
            List<string> bad = CheckCode(hot, out string checkedWhat).Where(b => !usual.Contains(WithoutToken(b))).ToList();
            bad.Take(15).ToList().ForEach(b => Console.WriteLine("  " + b));
            Is($"{hot.GetName().Name}: {checkedWhat}; problems", bad.Count, 0);
        }
        if (mode == "list")
            ListData(before, now, loaded.Values, changed);
        Console.WriteLine(s_Failed == 0 ? "ALL PASS" : $"{s_Failed} FAILED");
        return s_Failed;
    }

    static Dictionary<string, DllFile> ReadAll(string folder) =>
        Directory.GetFiles(folder, "*.dll").Where(f => !f.EndsWith("_win_x86_64.dll") && !f.EndsWith("split.dll")).Select(DllFile.Read).ToDictionary(f => f.Name);

    static void Is(string what, object got, object want)
    {
        bool ok = Equals(got, want);
        s_Failed += ok ? 0 : 1;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {what}: {got}{(ok ? "" : ", not " + want)}");
    }

    static void CheckCaseMod(BuildTypes before, BuildTypes now, string mod, HashSet<(string, string)> changed)
    {
        Assembly loadedLibrary = before.Find("CaseLib", "Case.Rules.Rule").Assembly;
        Type old = before.Find(mod, "Case.Data"), fresh = now.Find(mod, "Case.Data");
        before.Find(mod, "Case.CaseMod").GetMethod("Connect", kAll).Invoke(null, null);
        var systems = (object[])old.GetMethod("Create").Invoke(null, null);
        void Call(Type type, string method, object[] on) => type.GetMethod(method).Invoke(null, new object[] { on });
        Call(old, "Start", systems);
        Call(old, "Fill", systems);

        // The same steps as in Reloader.WholeMod.cs.
        var state = new StateCarrier(before, systems, before.Assemblies.SelectMany(a => a.GetTypes()).Where(t => !now.Runs(t)));
        Call(old, "Stop", systems);
        state.PutBack();
        StateCarrier.Writer data = state.For(now, changed);
        object Static(BuildTypes build, string dll, string type, string field) => build.Find(dll, type).GetField(field, kAll).GetValue(null);
        object words = Static(now, mod, "Case.Data", "s_Words");
        data.WriteStatics();
        Is("an object that compiled code may know stays in memory when another takes its place",
            Static(now, mod, "Case.Data", "s_Words") != words && ((List<object>)typeof(StateCarrier).GetField("s_Replaced", kAll).GetValue(null)).Contains(words), true);
        var next = (object[])fresh.GetMethod("Create").Invoke(null, null);
        Call(fresh, "Start", next);
        data.WriteSystems(next);
        data.KeepThrough(() => Call(fresh, "Load", next));
        data.WriteSystems(next);
        Is("what can't be kept is told, with the part that is the reason", string.Join("; ", data.Notes.OrderBy(n => n, StringComparer.Ordinal)),
            "DataSystem.Watched starts over: Store.Changed runs code of the build before; "
            + "DataSystem.Weak starts over: it is a WeakReference<Rule> of a class that changed; "
            + "LateSystem starts over: Reader can't be carried, and OnCreate doesn't make a new one; Note.Added is empty in objects from before the reload");
        fresh.GetMethod("Check").Invoke(null, new object[] { next, (Action<string, object, object>)Is });

        // A build that fails to start after it has emptied everything: the version before gets its data back as it was.
        Call(fresh, "Load", next);
        state.PutBack();
        var again = (object[])old.GetMethod("Create").Invoke(null, null);
        Call(old, "Start", again);
        state.For(before, new HashSet<(string, string)>()).WriteSystems(again);
        object Of(object system, string field) => system.GetType().GetField(field, kAll).GetValue(system);
        object favorite = Of(again[0], "Favorite");
        var rules = (System.Collections.IList)Of(again[0], "Rules");
        Is("going back finds the same objects, with everything in them", ReferenceEquals(rules[0], favorite) && rules.Count == 3
            && favorite.GetType().Assembly == loadedLibrary && Of(favorite, "Weight").Equals(1) && ((List<int>)Of(favorite, "Votes")).Single() == 5
            && ((List<int>)Of(again[0], "Numbers")).Count == 2 && Of(again[0], "Shown") != null, true);

        // The version before, once it isn't needed any more.
        const string kBook = "Case.Rules.RuleBook";
        object all = Static(before, "CaseLib", kBook, "All"), best = Static(before, mod, "Case.Data", "s_Best"), log = Static(before, "CaseLib", kBook, "Log");
        var problems = new List<Exception>();
        int cleared = EndedBuilds.Clear(before.Assemblies.ToList(), now.Now, problems);
        problems.ForEach(p => Is("clearing threw", p, null));
        Is("static data of a build that ended", (cleared, Static(before, mod, "Case.Data", "s_System"), Static(before, "CaseLib", kBook, "Changed")), (7, (object)null, (object)null));
        Is("readonly fields keep their object, but it is empty", all == Static(before, "CaseLib", kBook, "All") && ((System.Collections.IDictionary)all).Count == 0
            && best == Static(before, mod, "Case.Data", "s_Best") && Of(best, "About") == null && Of(Static(before, mod, "Case.Data", "s_Single"), "_value") == null, true);
        Is("what the running build has too stays", log != null && log == Static(before, "CaseLib", kBook, "Log") && log == Static(now, "CaseLib", kBook, "Log")
            && Static(before, mod, "Case.Data", "s_Words").ToString() == "words", true);

        now.Find(mod, "Case.Entry").GetMethod("Run").Invoke(null, new object[] { before.Find(mod, "Case.CaseMod").Assembly, (Action<string, object, object>)Is });
    }

    /// <summary>
    /// Methods that would throw "should have been replaced by source gen". Not the lambdas and local functions of the
    /// methods as they were written, which nothing calls any more.
    /// </summary>
    static IEnumerable<string> StillToReplace(byte[] image)
    {
        using (var module = Colossal.Mono.Cecil.ModuleDefinition.ReadModule(new MemoryStream(image)))
            return module.GetTypes().Where(t => !t.Name.StartsWith("<")).SelectMany(t => t.Methods).Where(m => m.HasBody && !m.Name.StartsWith("<"))
                .Where(m => m.CustomAttributes.Any(a => a.AttributeType.Name.StartsWith("DOTSCompilerPatched")) || m.Body.Instructions.Any(i =>
                    i.Operand is Colossal.Mono.Cecil.MemberReference member && new[] { "SystemAPI", "IJobEntityExtensions", "LambdaForEachDescriptionConstructionMethods" }.Contains(member.DeclaringType?.Name)))
                .Select(m => m.FullName).ToList();
    }

    /// <summary>Compiles every method and looks up every reference, which otherwise only fails once that code runs.</summary>
    static List<string> CheckCode(Assembly hot, out string checkedWhat)
    {
        var bad = new List<string>();
        Type[] types;
        try { types = hot.GetTypes(); }
        catch (ReflectionTypeLoadException e)
        {
            bad.AddRange(e.LoaderExceptions.Select(x => "type: " + x.Message));
            types = e.Types.Where(t => t != null).ToArray();
        }
        int compiled = 0;
        foreach (Type type in types)
            foreach (MethodBase method in type.GetMethods(kAll).Cast<MethodBase>().Concat(type.GetConstructors(kAll)))
            {
                if (method.IsAbstract || method.ContainsGenericParameters || method.GetMethodBody() == null)
                    continue;
                try
                {
                    RuntimeHelpers.PrepareMethod(method.MethodHandle);
                    compiled++;
                }
                catch (Exception e) { bad.Add($"{type.FullName}.{method.Name}: {e.GetType().Name} {e.Message.Split('\n')[0]}"); }
            }
        int found = 0;
        Type[] any = Enumerable.Repeat(typeof(int), 8).ToArray();
        foreach (int table in new[] { 0x01000000, 0x0A000000 })
            for (int i = 1; i < 20000; i++)
            {
                try
                {
                    if (hot.ManifestModule.ResolveMember(table + i, any, any) == null)
                        bad.Add($"reference {table + i:x}");
                    found++;
                }
                catch (ArgumentOutOfRangeException) { break; }
                catch (Exception e) { bad.Add($"reference {table + i:x}: {e.GetType().Name} {e.Message.Split('\n')[0]}"); }
            }
        checkedWhat = $"{types.Length} types, {compiled} methods compile, {found} references found";
        return bad;
    }

    static string WithoutToken(string problem) => System.Text.RegularExpressions.Regex.Replace(problem, "^reference [0-9a-f]+", "reference");

    static void ListData(BuildTypes before, BuildTypes now, IEnumerable<Assembly> startup, HashSet<(string, string)> changed)
    {
        List<Type> types = startup.SelectMany(BuildTypes.In).Where(t => !t.IsAbstract && !t.ContainsGenericParameters
            && typeof(Unity.Entities.ComponentSystemBase).IsAssignableFrom(t) && !now.Runs(t)).ToList();
        object Empty(Type t) => System.Runtime.Serialization.FormatterServices.GetUninitializedObject(t);
        var samples = new Samples(before);
        object[] old = types.Select(Empty).ToArray(), next = types.Select(t => Empty(now.Now(t))).ToArray();
        foreach (object system in old)
            samples.Fill(system, 0);
        StateCarrier.Writer data = new StateCarrier(before, old, new Type[0]).For(now, changed);
        data.WriteSystems(next);

        var compare = new Comparison(before);
        for (int i = 0; i < types.Count; i++)
        {
            List<FieldInfo> filled = types[i].GetFields(kAll).Where(f => !f.IsStatic && !StateCarrier.IsUnset(f.GetValue(old[i]))).ToList();
            var kept = filled.Where(f => next[i].GetType().GetField(f.Name, kAll) is FieldInfo g && !StateCarrier.IsUnset(g.GetValue(next[i]))).ToList();
            Console.WriteLine($"DATA {types[i].Name}: {kept.Count} of {filled.Count} fields kept; starts over: {string.Join(", ", filled.Except(kept).Select(DataCopier.NameOf))}");
            foreach (FieldInfo field in kept)
                compare.Look(field.GetValue(old[i]), next[i].GetType().GetField(field.Name, kAll).GetValue(next[i]), DataCopier.FullNameOf(field));
        }
        foreach (string note in data.Notes)
            Console.WriteLine("     " + note);
        compare.Differences.Take(10).ToList().ForEach(d => Console.WriteLine("  " + d));
        Is($"data of {types.Count} systems, {compare.Objects} objects; differences", compare.Differences.Count, 0);
    }

    /// <summary>Makes up data for a mod's classes, with everything in it that their fields can lead to.</summary>
    sealed class Samples
    {
        const int kMaxDepth = 12, kPerType = 5;
        readonly BuildTypes m_Types;
        readonly Dictionary<Type, List<object>> m_Made = new Dictionary<Type, List<object>>();
        int m_Number;

        public Samples(BuildTypes types) => m_Types = types;

        public void Fill(object owner, int depth)
        {
            for (Type type = owner.GetType(); type != null && (m_Types.IsMods(type) || type.IsValueType && type != typeof(ValueType)); type = type.BaseType)
                foreach (FieldInfo field in type.GetFields(kAll).Where(f => !f.IsStatic))
                    if (Make(field.FieldType, depth + 1) is object value)
                        field.SetValue(owner, value);
        }

        object Make(Type type, int depth)
        {
            int n = ++m_Number;
            if (type == typeof(bool)) return true;
            if (type.IsPrimitive) return type == typeof(IntPtr) || type == typeof(UIntPtr) ? null : Convert.ChangeType(n % 100 + 1, type);
            if (type == typeof(string)) return "s" + n;
            if (type.IsEnum) return Enum.GetValues(type).Cast<object>().LastOrDefault();
            if (depth > kMaxDepth || type.IsPointer || typeof(Delegate).IsAssignableFrom(type) || typeof(Unity.Entities.ComponentSystemBase).IsAssignableFrom(type)) return null;
            if (Nullable.GetUnderlyingType(type) is Type inner) return Make(inner, depth);
            object[] Two(Type item) => new[] { Make(item, depth + 1), Make(item, depth + 1) };
            if (type.IsArray)
            {
                Array array = Array.CreateInstance(type.GetElementType(), Enumerable.Repeat(2, type.GetArrayRank()).ToArray());
                foreach (int last in new[] { 0, 1 })
                    array.SetValue(Make(type.GetElementType(), depth + 1), Enumerable.Repeat(0, type.GetArrayRank() - 1).Concat(new[] { last }).ToArray());
                return array;
            }
            if (type.IsGenericType && !m_Types.IsMods(type))
            {
                Type[] of = type.GetGenericArguments();
                if (type.IsInterface && type.Namespace == "System.Collections.Generic" && of.Length == 1) // what a mod may well have behind it
                    return type.IsAssignableFrom(of[0].MakeArrayType()) ? new[] { of[0].MakeArrayType(), typeof(List<>).MakeGenericType(of), typeof(System.Collections.ObjectModel.ReadOnlyCollection<>).MakeGenericType(of) }
                        .Select((t, i) => i == n % 3 ? t.Name.StartsWith("Read") ? Activator.CreateInstance(t, Make(typeof(List<>).MakeGenericType(of), depth)) : Make(t, depth) : null).First(v => v != null) : null;
                if (type.IsInterface && type.Name.Contains("Dictionary"))
                {
                    object own = Make(typeof(Dictionary<,>).MakeGenericType(of), depth);
                    return n % 2 == 0 ? own : Activator.CreateInstance(typeof(System.Collections.ObjectModel.ReadOnlyDictionary<,>).MakeGenericType(of), own);
                }
                if (type.IsClass && type.GetConstructor(Type.EmptyTypes) != null && Activator.CreateInstance(type) is object collection && Collections.Knows(collection))
                {
                    bool Fits(object item, Type into) => item != null || !into.IsValueType || Nullable.GetUnderlyingType(into) != null;
                    object[] items = Two(of[0]).Where(i => Fits(i, of[0]) && (i != null || of.Length == 1)).Distinct().ToArray();
                    if (of.Length == 2)
                        items = items.Select(k => new System.Collections.DictionaryEntry(k, Make(of[1], depth + 1))).Where(e => Fits(e.Value, of[1])).Cast<object>().ToArray();
                    Collections.Fill(collection, items);
                    return collection;
                }
            }
            if (type.IsValueType && (m_Types.IsMods(type) || type.Namespace == "Unity.Mathematics" || (type.Namespace + ".").StartsWith("System.")))
            {
                object filled = Activator.CreateInstance(type);
                Fill(filled, depth);
                return filled;
            }
            if (!m_Types.IsMods(type) || type.IsValueType)
                return null;
            Type made = !type.IsAbstract ? type : m_Types.Assemblies.SelectMany(BuildTypes.In).FirstOrDefault(t => type.IsAssignableFrom(t) && !t.IsAbstract && !t.ContainsGenericParameters && t.IsClass && !t.Name.Contains("<"));
            if (made == null || typeof(IDisposable).IsAssignableFrom(made))
                return null;
            if (!m_Made.TryGetValue(made, out List<object> known))
                m_Made[made] = known = new List<object>();
            if (known.Count == kPerType)
                return known[n % kPerType]; // shared, and often in a circle
            object result = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(made);
            known.Add(result);
            Fill(result, depth);
            return result;
        }
    }

    /// <summary>Whether two builds' objects have the same data in all fields that the first one has, and the same shape.</summary>
    sealed class Comparison
    {
        readonly BuildTypes m_Types;
        readonly Dictionary<object, object> m_Seen = new Dictionary<object, object>(ByReference.Instance);
        public readonly List<string> Differences = new List<string>();

        public Comparison(BuildTypes types) => m_Types = types;

        public int Objects => m_Seen.Count;

        static string NameOf(Type type) => System.Text.RegularExpressions.Regex.Replace(type.FullName, @", [\w.]+, Version=[^\]]*", "");

        public void Look(object was, object now, string path)
        {
            void Differ(string how) => Differences.Add($"{path}: {how}");
            if (was == null || now == null)
            {
                if (was != now && !(was is Delegate))
                    Differ($"{was ?? "null"} became {now ?? "null"}");
                return;
            }
            Type type = was.GetType();
            if (NameOf(type) != NameOf(now.GetType()))
                Differ($"{NameOf(type)} became {NameOf(now.GetType())}");
            else if (type.IsPrimitive || type.IsEnum || was is string)
            {
                if (was.ToString() != now.ToString())
                    Differ($"{was} became {now}");
            }
            else if (!type.IsValueType && m_Seen.TryGetValue(was, out object known))
            {
                if (!ReferenceEquals(known, now))
                    Differ("isn't the shared object any more");
            }
            else if (!(was is Delegate))
            {
                if (!type.IsValueType)
                    m_Seen.Add(was, now);
                if (was is Array || Collections.Knows(was))
                {
                    object[] a = was is Array x ? x.Cast<object>().ToArray() : Collections.Items(was), b = now is Array y ? y.Cast<object>().ToArray() : Collections.Items(now);
                    if (a.Length != b.Length)
                        Differ($"{a.Length} items became {b.Length}");
                    else
                        for (int i = 0; i < a.Length; i++)
                            Look(a[i], b[i], $"{path}[{i}]");
                }
                else if (m_Types.IsMods(type) || type.IsValueType || DataCopier.IsPlain(type) || was is System.Collections.DictionaryEntry)
                    foreach (FieldInfo field in DataCopier.Fields(type).Where(f => !f.IsNotSerialized))
                        Look(field.GetValue(was), DataCopier.Fields(now.GetType()).First(f => f.Name == field.Name && f.DeclaringType.FullName.Split('[')[0] == field.DeclaringType.FullName.Split('[')[0]).GetValue(now), $"{path}.{DataCopier.NameOf(field)}");
            }
        }
    }
}
