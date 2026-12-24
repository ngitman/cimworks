// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later

// Runs a program on the game's own Mono runtime, without the game: MonoHost <game folder> <exe> [arguments]
using System; using System.IO; using System.Linq; using System.Runtime.InteropServices;
static class P {
  const string M = "mono";
  [DllImport(M)] static extern void mono_set_dirs(string a, string b);
  [DllImport(M)] static extern void mono_set_assemblies_path(string p);
  [DllImport(M)] static extern IntPtr mono_jit_init_version(string n, string v);
  [DllImport(M)] static extern IntPtr mono_domain_assembly_open(IntPtr d, string f);
  [DllImport(M)] static extern int mono_jit_exec(IntPtr d, IntPtr a, int argc, string[] argv);
  [DllImport(M)] static extern void mono_config_parse(string f);
  [DllImport(M)] static extern void mono_add_internal_call(string name, IntPtr method);
  [DllImport(M)] static extern IntPtr mono_string_new(IntPtr domain, string text);
  [DllImport(M)] static extern IntPtr mono_domain_get();
  // What Unity's own native code answers in the game. Only what the tests need.
  static readonly string s_Data = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "userdata")).FullName;
  [UnmanagedCallersOnly] static IntPtr DataPath() => mono_string_new(mono_domain_get(), s_Data);
  static unsafe void AddUnity() => mono_add_internal_call("UnityEngine.Application::get_persistentDataPath", (IntPtr)(delegate* unmanaged<IntPtr>)&DataPath);
  static int Main(string[] a) { // game dir, exe, args
    string g = a[0];
    NativeLibrary.SetDllImportResolver(typeof(P).Assembly, (n, _, _) => n == M ? NativeLibrary.Load(Path.Combine(g, "MonoBleedingEdge/EmbedRuntime/mono-2.0-bdwgc.dll")) : IntPtr.Zero);
    string managed = Path.Combine(g, "Cities2_Data/Managed");
    mono_set_dirs(managed, Path.Combine(g, "MonoBleedingEdge/etc")); mono_set_assemblies_path(managed + ";" + Path.GetDirectoryName(Path.GetFullPath(a[1])));
    var d = mono_jit_init_version("test", "v4.0.30319"); AddUnity(); var asm = mono_domain_assembly_open(d, a[1]);
    if (asm == IntPtr.Zero) { Console.WriteLine("can't open " + a[1]); return 9; }
    var args = a.Skip(1).ToArray(); return mono_jit_exec(d, asm, args.Length, args);
  }
}
