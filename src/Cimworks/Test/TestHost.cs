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

    /// <param name="IsGames">In a test city, most comes from the game's own systems.</param>
    /// <param name="IsSettingUp">Before the city was ready.</param>
    readonly record struct Entry(string Text, bool IsError, bool IsGames, bool IsSettingUp);

    static readonly List<Entry> s_Logged = new();
    static TestFolder s_Folder = null!;
    static EngineCalls s_Engine = null!;
    static nint s_Runner;
    static TestOptions s_Options = null!;
    static string s_Test = "";
    static int s_Passed, s_Failed, s_Skipped;

    /// <param name="tests">The DLL with the tests. The mod's DLL is next to it.</param>
    /// <param name="project">The folder of their project, where the test cities are.</param>
    /// <param name="managed">The game's folder with its DLLs.</param>
    /// <param name="paths">Where the player's own files are.</param>
    /// <param name="folder">The run's temporary folder.</param>
    /// <param name="shownFrom">Files in this folder are shown with a relative path.</param>
    /// <param name="options">From the command line.</param>
    public static ProcessStartInfo Start(string tests, string project, string managed, GamePaths paths, TestFolder folder, string shownFrom, TestOptions options)
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, WorkingDirectory = folder.Temp };
        foreach (string arg in new[]
                 {
                     "exec", typeof(TestHost).Assembly.Location, Command, tests, managed, folder.Root, shownFrom,
                     options.Only, options.Verbose.ToString(), options.GameLog.ToString(),
                 })
            start.ArgumentList.Add(arg);
        foreach (string name in new[] { "TEMP", "TMP" })
            start.Environment[name] = folder.Temp;
        foreach (string name in new[] { "USERPROFILE", "HOME", "APPDATA", "LOCALAPPDATA" })
            start.Environment[name] = folder.Windows;
        start.Environment["CSII_USERDATAPATH"] = folder.UserData;
        start.Environment["CSII_LOCALMODSPATH"] = Path.Combine(folder.UserData, "Mods");
        start.Environment["CIMWORKS_CITIES"] = Path.Combine(project, "Cities");
        start.Environment["CIMWORKS_SAVES"] = Path.Combine(paths.UserData, "Saves"); // only for reading
        start.Environment["UNITY_BURST_DISABLE_COMPILATION"] = "1"; // Burst's own switch: everything runs as C#
        return start;
    }

    public static int Run(string[] args)
    {
        string tests = args[0], managed = args[1], shownFrom = args[3];
        s_Folder = new TestFolder(args[2]);
        s_Options = new TestOptions(args[4], bool.Parse(args[5]), bool.Parse(args[6]));
        File.WriteAllText(s_Folder.Running, "");

        string mono = Path.Combine(managed, "..", "..", "MonoBleedingEdge");
        Mono.Load(Path.GetFullPath(Path.Combine(mono, "EmbedRuntime", "mono-2.0-bdwgc.dll")));
        Mono.mono_set_dirs(managed, Path.GetFullPath(Path.Combine(mono, "etc")));
        Mono.mono_set_assemblies_path($"{managed};{Path.GetDirectoryName(tests)}");
        Mono.mono_debug_init(1);
        nint domain = Mono.mono_jit_init_version("cimworks test", "v4.0.30319");
        Mono.mono_domain_set_config(domain, s_Folder.GameData, "");
        Crash.WriteTo(s_Folder.Running, shownFrom);
        // The game's own compression, for saved cities. None of its other plugins is found here, which is as well.
        string plugins = Path.GetFullPath(Path.Combine(managed, "..", "Plugins", "x86_64"));
        NativeLibrary.Load(Path.Combine(plugins, "PipelinePlugin.dll"));

        s_Engine = new EngineCalls(managed);
        EngineMemory.Register(s_Engine);
        EngineAnswers.Register(s_Engine, s_Folder);
        EngineJobs.Register(s_Engine);
        EngineObjects.Register(s_Engine);
        CompiledJobs.Load(plugins, s_Engine);
        Mono.mono_add_internal_call($"{kRunner}.Host::Started", (nint)(delegate* unmanaged<nint, void>)&Started);
        Mono.mono_add_internal_call($"{kRunner}.Host::Finished", (nint)(delegate* unmanaged<nint, void>)&Finished);
        Mono.mono_add_internal_call($"{kRunner}.Host::Skipped", (nint)(delegate* unmanaged<nint, void>)&Skipped);
        Mono.mono_add_internal_call($"{kRunner}.Host::Logged", (nint)(delegate* unmanaged<nint, byte, byte, void>)&Logged);
        Mono.mono_add_internal_call($"{kRunner}.Host::TakeJobException", (nint)(delegate* unmanaged<nint>)&TakeJobException);
        if (s_Options.GameLog)
            foreach (string name in s_Engine.Outdated)
                Console.WriteLine($"This version of the game no longer has {name}.");

        nint assembly = Mono.mono_domain_assembly_open(domain, Path.Combine(AppContext.BaseDirectory, kRunner + ".dll"));
        s_Runner = Mono.mono_class_from_name(Mono.mono_assembly_get_image(assembly), kRunner, "Runner");
        CallRunner("Run", out nint exception, Mono.NewString(tests), Mono.NewString(string.Join('|', DllsWithComponents(managed))),
            Mono.NewString(shownFrom), Mono.NewString(s_Options.Only), Mono.NewString(s_Options.Verbose ? "verbose" : ""));

        File.Delete(s_Folder.Running);
        if (exception != 0)
        {
            Console.Error.WriteLine($"Couldn't run the tests: {Mono.ReadObject(exception)}");
            ShowLog(hasFailed: true);
            return 1;
        }
        if (s_Passed + s_Failed + s_Skipped == 0)
        {
            Console.Error.WriteLine(s_Options.Only != "" ? $"No test in {Path.GetFileName(tests)} has '{s_Options.Only}' in its name."
                : $"No tests in {Path.GetFileName(tests)}. A test is a method with [Test], from the game's Colossal.TestFramework.");
            return 1;
        }
        Console.WriteLine();
        Console.WriteLine($"{s_Passed} passed, {s_Failed} failed{(s_Skipped == 0 ? "" : $", {s_Skipped} skipped")}");
        return s_Failed == 0 ? 0 : 1;
    }

    /// <summary>Calls a static method of src/Cimworks.TestRunner/Runner.cs with these objects. It must not throw.</summary>
    public static nint CallRunner(string method, params nint[] args) => CallRunner(method, out _, args);

    /// <summary>The same for a method that may throw. The code that asked the engine gets the exception.</summary>
    public static nint CallRunnerOrThrow(string method, params nint[] args)
    {
        nint result = CallRunner(method, out nint exception, args);
        if (exception != 0)
            Mono.mono_runtime_set_pending_exception(exception, overwrite: 1);
        return result;
    }

    static nint CallRunner(string method, out nint exception, params nint[] args)
    {
        fixed (nint* first = args)
        fixed (nint* thrown = &exception)
            return Mono.mono_runtime_invoke(Mono.mono_class_get_method_from_name(s_Runner, method, args.Length), 0, (void**)first, thrown);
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
        File.WriteAllText(s_Folder.Running, s_Test + "\n");
        EngineAnswers.Reset();
        EngineMemory.EndTest();
        EngineObjects.EndTest();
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
        ShowLog(hasFailed: problem != null);
        foreach ((string name, bool isGames, int times) in s_Engine.TakeUnanswered())
            if (!isGames || s_Options.GameLog)
                Show($"only the game can answer: {name.Replace("::", ".").Replace('/', '.')}{(times == 1 ? "" : $" ({times} times)")}{(isGames ? ", for its own code" : "")}");
    }

    /// <param name="why">What the test needs isn't on this PC.</param>
    [UnmanagedCallersOnly]
    static void Skipped(nint why)
    {
        s_Skipped++;
        Console.WriteLine($"SKIP {s_Test}");
        Show(Mono.ReadString(why)!);
    }

    /// <summary>Something was logged, by a test, the mod or the game.</summary>
    [UnmanagedCallersOnly]
    static void Logged(nint text, byte isError, byte isGames) => Log(Mono.ReadString(text)!, isError != 0, isGames != 0);

    /// <param name="isGames">Whether neither the mod nor a test has called what logged it.</param>
    public static void Log(string text, bool isError, bool isGames)
    {
        lock (s_Logged)
            s_Logged.Add(new Entry(text, isError, isGames && EngineAnswers.IsInCity, EngineAnswers.IsSettingUp));
    }

    [UnmanagedCallersOnly]
    static nint TakeJobException() => EngineJobs.TakeException();

    static void ShowLog(bool hasFailed)
    {
        List<string> texts;
        lock (s_Logged)
            texts = s_Logged.Where(entry => s_Options.GameLog || IsOfInterest(entry, hasFailed)).GroupBy(entry => (entry.Text, entry.IsGames))
                .Select(same => $"logged{(same.Key.IsGames ? " by the game" : "")}{(same.Count() == 1 ? "" : $" {same.Count()} times")}: {same.Key.Text}").ToList();
        int skipped = s_Options.Verbose ? 0 : Math.Max(0, texts.Count - kMaxLogged);
        if (skipped > 0)
            Show($"logged: {skipped} more before these (--verbose shows all)");
        foreach (string text in texts.Skip(skipped))
            Show(text);
    }

    /// <summary>
    /// Errors, even if the test passed. One in a system of the game can be the mod's fault, too. But while the game sets up a
    /// city, some are normal here, because it can't draw or play sounds. They only tell something if it didn't get further.
    /// </summary>
    static bool IsOfInterest(Entry entry, bool hasFailed) => entry.IsGames
        ? entry.IsError && (!entry.IsSettingUp || hasFailed && EngineAnswers.IsSettingUp)
        : entry.IsError || hasFailed || s_Options.Verbose;

    static void Show(string text) => Console.WriteLine("     " + text.TrimEnd().ReplaceLineEndings("\n     "));
}
