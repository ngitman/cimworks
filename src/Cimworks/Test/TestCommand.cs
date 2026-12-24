// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System.Diagnostics;
using Cimworks.Release;

namespace Cimworks.Test;

/// <summary>
/// `cimworks test`: build a mod and its tests, and run the tests on the game's own code without starting the game.
/// The mod's project isn't involved: everything a test build needs is added from outside (build/Cimworks.Test.*).
/// </summary>
static class TestCommand
{
    public const string Help = """
          cimworks test [project]     build a mod's tests and run them, without starting the game
            [project]            the tests, their mod, or a folder with them (default: the current folder)
            --verbose            show what every test logged, not only the failed ones
        """;

    static volatile bool s_Stopped;

    public static int Run(string[] args)
    {
        string? where = null;
        bool verbose = false;
        foreach (string arg in args)
        {
            if (arg == "--verbose")
                verbose = true;
            else if (arg == "--help")
            {
                Console.WriteLine(Help);
                return 0;
            }
            else if (arg.StartsWith('-') || where != null)
            {
                Console.Error.WriteLine($"Don't know what to do with '{arg}'.\n\n{Help}");
                return 2;
            }
            else
                where = arg;
        }

        // Ctrl+C also reaches the build and the tests, which end. This process stays to clean up after them.
        Console.CancelKeyPress += (_, e) => e.Cancel = s_Stopped = true;
        try
        {
            // Every project runs, whether or not one before it failed.
            return FindTests(where).Select(tests => BuildAndRun(tests, verbose)).ToList().All(passed => passed) ? 0 : 1;
        }
        catch (ReleaseException e)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }

    static bool BuildAndRun(string tests, bool verbose)
    {
        TestFolder folder = TestFolder.Create();
        try
        {
            string name = Path.GetFileNameWithoutExtension(tests);
            Console.WriteLine($"Building {name}");
            (string dll, string managed) = Build(tests, folder);

            Console.WriteLine($"Running {name}");
            using Process process = Process.Start(TestHost.Start(dll, managed, folder, Environment.CurrentDirectory, verbose))!;
            process.WaitForExit();
            if (File.Exists(folder.Running))
                throw new ReleaseException(WhyEnded(File.ReadAllText(folder.Running), process.ExitCode));
            return process.ExitCode == 0;
        }
        catch (ReleaseException e) when (!s_Stopped)
        {
            Console.Error.WriteLine(e.Message);
            return false;
        }
        finally
        {
            folder.Delete();
        }
    }

    /// <param name="test">The test that was running, or an empty text if none had started.</param>
    static string WhyEnded(string test, int exitCode)
    {
        const uint kAccessViolation = 0xC0000005;
        string when = test == "" ? "before the first test" : $"while {test} ran";
        if (s_Stopped)
            return $"Stopped {when}.";
        return (uint)exitCode == kAccessViolation
            ? $"The process crashed {when}. The game's code uses memory without checks, so a wrong index or an array that was already disposed can do this, in the game too."
            : $"The process ended {when}, with exit code 0x{exitCode:X}.";
    }

    /// <returns>The DLL with the tests, and the folder with the game's DLLs it was built against.</returns>
    static (string Dll, string Managed) Build(string tests, TestFolder folder)
    {
        string result = Path.Combine(folder.Root, "build.txt");
        // Next to the normal build, not in it: a test build is different, and both can stay up to date this way.
        string output = Path.Combine(Path.GetDirectoryName(tests)!, "obj", "cimworks");
        RunResult build = Tool.Run("dotnet", new[]
        {
            "build", tests, "-c", "Debug", "-nologo", "-clp:ErrorsOnly;NoSummary",
            Property("ArtifactsPath", output), // like --artifacts-path, which can't take every path
            Property("CustomBeforeMicrosoftCommonTargets", Path.Combine(AppContext.BaseDirectory, "Cimworks.Test.props")),
            Property("CustomAfterMicrosoftCommonTargets", Path.Combine(AppContext.BaseDirectory, "Cimworks.Test.targets")),
            Property("CimworksTests", tests),
            Property("CimworksResult", result),
            // The toolchain deploys what it builds. This keeps it out of the game's Mods folder.
            Property("LocalModsPath", Path.Combine(folder.Build, "Mods")),
            Property("UserDataPath", folder.Build),
        }, Path.GetDirectoryName(tests)!, new Dictionary<string, string> { ["CSII_USERDATAPATH"] = folder.Build });
        if (build.ExitCode != 0)
            throw new ReleaseException(s_Stopped ? "Stopped." : $"The build failed:\n{build.Output.Trim()}");
        string[] lines = File.ReadAllLines(result);
        if (lines.Length < 2 || !File.Exists(Path.Combine(lines[1], "Game.dll")))
            throw new ReleaseException("Didn't find the game's DLLs. Install the modding toolchain in the game: Options > Modding.");
        return (lines[0], Path.GetFullPath(lines[1]));

        static string Property(string name, string value) =>
            $"-p:{name}={value.Replace("%", "%25").Replace(";", "%3B").Replace(",", "%2C")}";
    }

    /// <summary>The test projects in a folder, or those for the mod in it.</summary>
    static List<string> FindTests(string? where)
    {
        string path = Path.GetFullPath(where ?? ".");
        if (File.Exists(path) && IsTests(path))
            return new List<string> { path };
        string folder = Directory.Exists(path) ? path : File.Exists(path) ? Path.GetDirectoryName(path)!
            : throw new ReleaseException($"{path} doesn't exist.");

        List<string> found = Projects(folder).Where(IsTests).ToList();
        if (found.Count == 0 && (GitRepo.Find(folder)?.Root ?? Path.GetDirectoryName(folder)) is { } around)
            found = Projects(around).Where(IsTests).Where(tests => ModProject.References(tests).Any(mod => IsIn(mod, folder))).ToList();
        if (found.Count == 0)
            throw new ReleaseException($"No tests for {path}. Tests are a project of their own that references the mod's project and "
                + "the game's Colossal.TestFramework.");
        return found;

        static IEnumerable<string> Projects(string folder) =>
            ModProject.Walk(folder, depth: 4).Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase));
        static bool IsTests(string project) => File.ReadAllText(project).Contains("Colossal.TestFramework", StringComparison.OrdinalIgnoreCase);
        static bool IsIn(string file, string folder) =>
            file.StartsWith(folder.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
