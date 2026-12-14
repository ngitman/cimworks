// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later

// Splits a new build of a mod against its startup build, loads both, and checks the result.
using System; using System.Collections.Generic; using System.IO; using System.Linq; using System.Reflection; using System.Runtime.CompilerServices; using HotReload;
static class T {
  static int Main(string[] a) {
    try { return Run(a); } catch (Exception e) { Console.WriteLine("THREW " + e); return 2; }
  }
  static void Carry(Assembly first, Assembly hot, string loader, string type) {
    var l = Assembly.Load(File.ReadAllBytes(loader)); var c = l.GetType("HotReload.StateCarrier", true); var old = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(first.GetType(type, true));
    const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly; int n = 7;
    foreach (var f in old.GetType().GetFields(F)) { object v = null; var t = f.FieldType; if (t == typeof(int)) v = n++; else if (t == typeof(bool)) v = true; else if (t == typeof(string)) v = "s" + n++; else if (t.IsEnum) v = Enum.GetValues(t).GetValue(1); else if (t.IsClass && !t.IsArray && t.GetConstructor(Type.EmptyTypes) != null && !t.Assembly.GetName().Name.StartsWith("Unity") && !t.Name.EndsWith("System")) v = Activator.CreateInstance(t); if (v != null) f.SetValue(old, v); }
    var cap = c.GetMethod("Capture").Invoke(null, new object[] { new object[] { old } }); var neu = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(hot.GetType(type, true)); var r = c.GetMethod("Apply").Invoke(cap, new object[] { new[] { neu } });
    Console.WriteLine("CARRIED " + r.GetType().GetField("Item1").GetValue(r)); foreach (var f in old.GetType().GetFields(F)) { object was = f.GetValue(old), now = neu.GetType().GetField(f.Name, F).GetValue(neu); bool same = was is Enum && now != null ? Convert.ToInt64(was) == Convert.ToInt64(now) : Equals(was, now); Console.WriteLine($"  {(was == null ? "unset  " : same ? "carried" : "LEFT   ")} {f.Name} : {f.FieldType.Name}"); }
    string aqn = first.GetType(type).AssemblyQualifiedName; Console.WriteLine("saved name finds the startup type: " + (Type.GetType(aqn) == first.GetType(type)) + "  " + aqn); }
  static int Run(string[] a) { // managed, startup dll, new dll, mod libs dir
    string managed = a[0], startup = a[1], build = a[2], libs = a[3];
    Console.WriteLine("runtime " + Type.GetType("Mono.Runtime")?.GetMethod("GetDisplayName", BindingFlags.NonPublic | BindingFlags.Static)?.Invoke(null, null));
    AppDomain.CurrentDomain.AssemblyResolve += (s, e) => { string n = new AssemblyName(e.Name).Name; var l = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(x => x.GetName().Name == n); if (l != null) return l; string p = Path.Combine(libs, n + ".dll"); return File.Exists(p) ? Assembly.Load(File.ReadAllBytes(p)) : null; };
    byte[] old = File.ReadAllBytes(startup), img = File.ReadAllBytes(build); string pdb = Path.ChangeExtension(build, ".pdb");
    var first = Assembly.Load(old); var w = System.Diagnostics.Stopwatch.StartNew();
    var r = ModSplitter.Split(img, File.Exists(pdb) ? File.ReadAllBytes(pdb) : null, old, first.GetName().Name + ".hot1", managed, libs);
    Console.WriteLine("split in " + w.ElapsedMilliseconds + " ms"); Console.WriteLine("PINNED " + r.Pinned.Count); foreach (var p in r.Pinned.Where(p => !p.Key.Contains("<"))) Console.WriteLine("  " + p.Key + ": " + p.Value);
    foreach (var n in r.Notes) Console.WriteLine("NOTE " + n); foreach (var n in r.NeedsRestart) Console.WriteLine("RESTART " + n);
    Console.WriteLine("SCHEDULE " + string.Join("; ", r.Schedule.Select(s => s.Method + " " + s.System.Split('.').Last() + (s.Other != null ? "/" + s.Other.Split('.').Last() : "") + "@" + s.Phase)));
    if (r.Image == null) return 1;
    File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(a[1]), "split.dll"), r.Image);
    var hot = r.Symbols != null ? Assembly.Load(r.Image, r.Symbols) : Assembly.Load(r.Image);
    Type[] types; try { types = hot.GetTypes(); } catch (ReflectionTypeLoadException e) { foreach (var x in e.LoaderExceptions.Take(5)) Console.WriteLine("TYPELOAD " + x.Message); types = e.Types.Where(t => t != null).ToArray(); }
    int ok = 0, skip = 0; var bad = new List<string>();
    const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
    foreach (var t in types) foreach (var m in t.GetMethods(All).Cast<MethodBase>().Concat(t.GetConstructors(All))) {
      if (m.IsAbstract || m.ContainsGenericParameters || m.GetMethodBody() == null) { skip++; continue; }
      try { RuntimeHelpers.PrepareMethod(m.MethodHandle); ok++; } catch (Exception e) { bad.Add(t.FullName + "." + m.Name + ": " + e.GetType().Name + " " + e.Message.Split('\n')[0]); } }
    Console.WriteLine($"JIT: {types.Length} types, {ok} methods compiled, {skip} skipped, {bad.Count} failed"); foreach (var b in bad.Take(15)) Console.WriteLine("  " + b);
    int refs = 0; var lost = new List<string>(); // every member and type reference the build makes
    foreach (int table in new[] { 0x01000000, 0x0A000000 }) for (int i = 1; ; i++) { int tok = table + i;
      try { var m = hot.ManifestModule.ResolveMember(tok, Enumerable.Repeat(typeof(int), 8).ToArray(), Enumerable.Repeat(typeof(int), 8).ToArray()); if (m == null) lost.Add(tok.ToString("x")); refs++; }
      catch (ArgumentOutOfRangeException) { break; } catch (Exception e) { lost.Add(tok.ToString("x") + " " + e.GetType().Name + " " + e.Message.Split('\n')[0]); refs++; } if (i > 20000) break; }
    Console.WriteLine($"REFERENCES: {refs} looked up, {lost.Count} not found"); foreach (var l in lost.Take(8)) Console.WriteLine("  " + l);
    if (a.Length > 5) Carry(first, hot, a[4], a[5]);
    var entry = a.Length == 5 ? hot.GetType(a[4]) : null; if (entry != null) entry.GetMethod("Run").Invoke(null, new object[] { first });
    return bad.Count;
  }
}
