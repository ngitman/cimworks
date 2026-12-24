// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;

namespace Cimworks.Test;

/// <summary>
/// The process the tests run in. It starts the game's Mono runtime without the game, stands in for the Unity engine,
/// and has src/Cimworks.TestRunner find and run the tests inside. `cimworks test` starts it as a process of its own,
/// because the game's code doesn't check what it does with memory: a mistake can end the whole process.
/// </summary>
static unsafe class TestHost
{
    /// <summary>The command that starts it. Not for people, so not in the help.</summary>
    public const string Command = "test-host";

    const string kRunner = "Cimworks.TestRunner";
    const int kMaxLogged = 30;

    static readonly List<(string Text, bool IsError)> s_Logged = new();
    static TestFolder s_Folder = null!;
    static EngineCalls s_Engine = null!;
    static bool s_Verbose;
    static string s_Test = "";
    static int s_Passed, s_Failed;

    /// <param name="tests">The DLL with the tests. The mod's DLL is next to it.</param>
    /// <param name="managed">The game's folder with its DLLs.</param>
    /// <param name="folder">The run's temporary folder.</param>
    /// <param name="shownFrom">Files in this folder are shown with a relative path.</param>
    public static ProcessStartInfo Start(string tests, string managed, TestFolder folder, string shownFrom, bool verbose)
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, WorkingDirectory = folder.Temp };
        foreach (string arg in new[] { "exec", typeof(TestHost).Assembly.Location, Command, tests, managed, folder.Root, shownFrom, verbose ? "verbose" : "" })
            start.ArgumentList.Add(arg);
        foreach (string name in new[] { "TEMP", "TMP" })
            start.Environment[name] = folder.Temp;
        foreach (string name in new[] { "USERPROFILE", "HOME", "APPDATA", "LOCALAPPDATA" })
            start.Environment[name] = folder.Windows;
        start.Environment["CSII_USERDATAPATH"] = folder.UserData;
        start.Environment["CSII_LOCALMODSPATH"] = Path.Combine(folder.UserData, "Mods");
        start.Environment["UNITY_BURST_DISABLE_COMPILATION"] = "1"; // Burst's own switch: everything runs as C#
        return start;
    }

    public static int Run(string[] args)
    {
        string tests = args[0], managed = args[1], shownFrom = args[3];
        s_Folder = new TestFolder(args[2]);
        s_Verbose = args[4] == "verbose";
        File.WriteAllText(s_Folder.Running, "");

        string mono = Path.Combine(managed, "..", "..", "MonoBleedingEdge");
        Mono.Load(Path.GetFullPath(Path.Combine(mono, "EmbedRuntime", "mono-2.0-bdwgc.dll")));
        Mono.mono_set_dirs(managed, Path.GetFullPath(Path.Combine(mono, "etc")));
        Mono.mono_set_assemblies_path($"{managed};{Path.GetDirectoryName(tests)}");
        // Line numbers. An inlined method isn't in a stack trace, and with it the line is lost.
        Mono.mono_debug_init(1);
        Mono.mono_jit_parse_options(1, new[] { "--optimize=-inline" });
        nint domain = Mono.mono_jit_init_version("cimworks test", "v4.0.30319");
        Mono.mono_domain_set_config(domain, s_Folder.GameData, "");

        s_Engine = new EngineCalls(managed);
        EngineAnswers.Register(s_Engine, s_Folder);
        EngineJobs.Register(s_Engine);
        Mono.mono_add_internal_call($"{kRunner}.Host::Started", (nint)(delegate* unmanaged<nint, void>)&Started);
        Mono.mono_add_internal_call($"{kRunner}.Host::Finished", (nint)(delegate* unmanaged<nint, void>)&Finished);
        Mono.mono_add_internal_call($"{kRunner}.Host::Logged", (nint)(delegate* unmanaged<nint, byte, void>)&Logged);
        Mono.mono_add_internal_call($"{kRunner}.Host::TakeJobException", (nint)(delegate* unmanaged<nint>)&TakeJobException);
        if (s_Verbose)
            foreach (string name in s_Engine.Outdated)
                Console.WriteLine($"This version of the game no longer has {name}.");

        nint assembly = Mono.mono_domain_assembly_open(domain, Path.Combine(AppContext.BaseDirectory, kRunner + ".dll"));
        nint runner = Mono.mono_class_from_name(Mono.mono_assembly_get_image(assembly), kRunner, "Runner");
        nint run = Mono.mono_class_get_method_from_name(runner, "Run", 3);
        void** runArgs = stackalloc void*[3];
        runArgs[0] = (void*)Mono.NewString(tests);
        runArgs[1] = (void*)Mono.NewString(string.Join('|', DllsWithComponents(managed)));
        runArgs[2] = (void*)Mono.NewString(shownFrom);
        nint exception = 0;
        Mono.mono_runtime_invoke(run, 0, runArgs, &exception);

        File.Delete(s_Folder.Running);
        if (exception != 0)
        {
            Console.Error.WriteLine($"Couldn't run the tests: {Mono.ReadObject(exception)}");
            ShowLog(everything: true);
            return 1;
        }
        if (s_Passed + s_Failed == 0)
        {
            Console.Error.WriteLine($"No tests in {Path.GetFileName(tests)}. A test is a method with [Test], from the game's Colossal.TestFramework.");
            return 1;
        }
        Console.WriteLine();
        Console.WriteLine($"{s_Passed} passed, {s_Failed} failed");
        return s_Failed == 0 ? 0 : 1;
    }

    /// <summary>The game's DLLs that ECS has to know before it starts: those with a list of their component types.</summary>
    static List<string> DllsWithComponents(string managed)
    {
        var dlls = new List<string>();
        foreach (string dll in Directory.GetFiles(managed, "*.dll"))
        {
            using var file = new PEReader(File.OpenRead(dll));
            if (!file.HasMetadata)
                continue;
            MetadataReader reader = file.GetMetadataReader();
            if (reader.TypeDefinitions.Select(reader.GetTypeDefinition).Any(type =>
                    reader.StringComparer.Equals(type.Name, "AssemblyTypeRegistry")
                    && reader.StringComparer.Equals(type.Namespace, "Unity.Entities.CodeGeneratedRegistry")))
                dlls.Add(dll);
        }
        return dlls;
    }

    [UnmanagedCallersOnly]
    static void Started(nint test)
    {
        s_Test = Mono.ReadString(test)!;
        File.WriteAllText(s_Folder.Running, s_Test);
        s_Engine.TakeUnanswered();
        lock (s_Logged)
            s_Logged.Clear();
    }

    /// <param name="failure">What went wrong and where, or null if the test passed.</param>
    [UnmanagedCallersOnly]
    static void Finished(nint failure)
    {
        string? problem = Mono.ReadString(failure);
        if (problem == null)
            s_Passed++;
        else
            s_Failed++;
        Console.WriteLine($"{(problem == null ? "PASS" : "FAIL")} {s_Test}");
        if (problem != null)
            Show(problem);
        ShowLog(everything: problem != null || s_Verbose);
        foreach ((string name, int times) in s_Engine.TakeUnanswered())
            Show($"only the game can answer: {name.Replace("::", ".").Replace('/', '.')}{(times == 1 ? "" : $" ({times} times)")}");
    }

    /// <summary>Something was logged, by a test, the mod or the game.</summary>
    [UnmanagedCallersOnly]
    static void Logged(nint text, byte isError)
    {
        lock (s_Logged)
            s_Logged.Add((Mono.ReadString(text)!, isError != 0));
    }

    [UnmanagedCallersOnly]
    static nint TakeJobException() => EngineJobs.TakeException();

    /// <param name="everything">Errors are worth knowing even if the test passed, the rest isn't.</param>
    static void ShowLog(bool everything)
    {
        List<string> texts;
        lock (s_Logged)
            texts = s_Logged.Where(entry => everything || entry.IsError).Select(entry => entry.Text).ToList();
        int skipped = s_Verbose ? 0 : Math.Max(0, texts.Count - kMaxLogged);
        if (skipped > 0)
            Show($"logged: {skipped} more before these (--verbose shows all)");
        foreach (string text in texts.Skip(skipped))
            Show("logged: " + text);
    }

    static void Show(string text) => Console.WriteLine("     " + text.TrimEnd().ReplaceLineEndings("\n     "));
}
