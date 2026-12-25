// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System.Diagnostics;
using System.Xml.Linq;
using Cimworks.Dev;
using Cimworks.Release;

namespace Cimworks.Test;

/// <param name="Only">Leave out the tests without this text in their name. Empty for none.</param>
/// <param name="Verbose">Show what all tests logged, and every call that led to a problem.</param>
/// <param name="GameLog">Also what the game's own code logged in a test city.</param>
sealed record TestOptions(string Only, bool Verbose, bool GameLog);

/// <summary>
/// `cimworks test`: build a mod and its tests, and run the tests on the game's own code without starting the game.
/// The mod's project isn't involved: everything a test build needs is added from outside (build/Cimworks.Test.*).
/// </summary>
static class TestCommand
{
    public const string Help = """
          cimworks test [project]     build a mod's tests and run them, without starting the game
            [project]            the tests, their mod, or a folder with them (default: the current folder)
            --only <text>        run only the tests with this text in their name
            --verbose            show what every test logged, not only the failed ones, and all calls that led to a problem
            --game-log           the same, with what the game's own code logged in a test city
        """;

    static volatile bool s_Stopped;

    public static int Run(string[] args, GamePaths paths)
    {
        string? where = null;
        var options = new TestOptions("", false, false);
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--only" && i + 1 < args.Length)
                options = options with { Only = args[++i] };
            else if (arg == "--verbose")
                options = options with { Verbose = true };
            else if (arg == "--game-log")
                options = options with { Verbose = true, GameLog = true };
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
            if (FindTests(where).Select(tests => BuildAndRun(tests, options, paths)).ToList().All(passed => passed))
                return 0;
            if (!s_Stopped && DevCommand.LoaderGameVersion() is { } builtFor && paths.GameVersion() is { } version && version != builtFor)
                Console.WriteLine($"Your game is version {version}, but this cimworks was made for {builtFor}. Test cities in particular may not work until you update it.");
            return 1;
        }
        catch (ReleaseException e)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }

    static bool BuildAndRun(string tests, TestOptions options, GamePaths paths)
    {
        TestFolder folder = TestFolder.Create();
        try
        {
            string name = Path.GetFileNameWithoutExtension(tests);
            Console.WriteLine($"Building {name}");
            (string dll, string managed) = Build(tests, folder);

            Console.WriteLine($"Running {name}");
            using Process process = Process.Start(TestHost.Start(dll, Path.GetDirectoryName(tests)!, managed, paths, folder, Environment.CurrentDirectory, options))!;
            process.WaitForExit();
            if (File.Exists(folder.Running))
                throw new ReleaseException(WhyEnded(File.ReadAllLines(folder.Running), process.ExitCode));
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

    /// <param name="running">The test that was running, unless none had started, and what <see cref="Crash"/> has added.</param>
    /// <param name="exitCode">Of the process with the tests.</param>
    static string WhyEnded(string[] running, int exitCode)
    {
        string when = running.Length == 0 ? "before the first test" : $"while {running[0]} ran";
        if (s_Stopped)
            return $"Stopped {when}.";
        if ((uint)exitCode != Crash.ExitCode)
            return $"The process ended {when}, with exit code 0x{exitCode:X}.";
        string[] methods = running.Skip(1).SkipWhile(line => !line.StartsWith("at ", StringComparison.Ordinal)).ToArray();
        string why = running.Skip(1).SkipLast(methods.Length).FirstOrDefault()
            ?? "The game's code uses memory without checks, so a wrong index or an array that was already disposed can do this, in the game too.";
        return $"The process crashed {when}. {why}{string.Concat(methods.Select(method => $"\n       {method}"))}";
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
        TellEditor(tests);
        string[] lines = File.ReadAllLines(result);
        if (lines.Length < 2 || !File.Exists(Path.Combine(lines[1], "Game.dll")))
            throw new ReleaseException("Didn't find the game's DLLs. Install the modding toolchain in the game: Options > Modding.");
        return (lines[0], Path.GetFullPath(lines[1]));

        static string Property(string name, string value) =>
            $"-p:{name}={value.Replace("%", "%25").Replace(";", "%3B").Replace(",", "%2C")}";
    }

    /// <summary>
    /// An editor builds the tests without this command and wouldn't know TestCity. MSBuild adds files with such a name in a
    /// project's obj folder by itself. That is how packages get into a project, too.
    /// </summary>
    static void TellEditor(string tests)
    {
        string dll = Path.Combine(AppContext.BaseDirectory, "Cimworks.TestCity.dll");
        if (!File.Exists(dll))
            return;
        string path = string.Concat(dll.Select(c => "%$@';()".Contains(c) ? $"%{(int)c:X2}" : c.ToString()));
        string text = new XElement("Project", new XComment(" Made by `cimworks test`. It lets an editor know the class TestCity. "),
            new XElement("ItemGroup", new XAttribute("Condition", $"Exists('{path}')"),
                new XElement("Reference", new XAttribute("Include", "Cimworks.TestCity"), new XAttribute("HintPath", path), new XAttribute("Private", "false")))).ToString();
        string file = Path.Combine(Path.GetDirectoryName(tests)!, "obj", Path.GetFileName(tests) + ".cimworks.g.targets");
        if (!File.Exists(file) || File.ReadAllText(file) != text)
            File.WriteAllText(file, text);
    }

    /// <summary>The test projects in a folder, or those for the mod in it.</summary>
    static List<string> FindTests(string? where)
    {
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(where ?? "."));
        if (File.Exists(path) && IsTests(path))
            return new List<string> { path };
        string folder = Directory.Exists(path) ? path : File.Exists(path) ? Path.GetDirectoryName(path)!
            : throw new ReleaseException($"{path} doesn't exist.");

        List<string> found = Projects(folder).Where(IsTests).ToList();
        if (found.Count == 0)
            found = ProjectsAround(folder).Where(IsTests).Where(tests => ModProject.References(tests).Any(mod => IsIn(mod, folder))).ToList();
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

    /// <summary>
    /// The projects where the tests for a mod can be: anywhere in its repository, or next to its folder if that is all of the
    /// repository. The folder around it can be anything, up to a whole drive, so that search doesn't go deep.
    /// </summary>
    static IEnumerable<string> ProjectsAround(string folder)
    {
        string? repository = GitRepo.Find(folder)?.Root, around = Path.GetDirectoryName(folder);
        IEnumerable<string> files = repository != null && !repository.Equals(folder, StringComparison.OrdinalIgnoreCase) ? ModProject.Walk(repository, depth: 4)
            : around != null ? ModProject.Walk(around, depth: 2) : Array.Empty<string>();
        return files.Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase));
    }
}
