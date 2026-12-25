// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;
using Cimworks.Release;

namespace Cimworks.Dev;

/// <summary>
/// `cimworks dev`: everything between saving a file and seeing it in the running game. The mod's project says nothing about
/// hot reload; what a hot build needs is passed on the command line of the ordinary build.
/// </summary>
sealed class DevCommand
{
    public const string Help = """
              cimworks dev [project]      start the game and swap in every change you save, without a restart
                                          (in the mod's folder; keys: R start over with empty data, Q stop)
            """;

    const string kLoader = "HotReload.Loader";
    /// <summary>The loader that came with this copy of cimworks.</summary>
    static readonly string s_Loader = Path.Combine(AppContext.BaseDirectory, kLoader + ".dll");

    readonly GamePaths m_Paths;
    readonly ModProject m_Project;
    readonly SourceWatch m_Watch;
    readonly QuickBuild m_Quick;
    readonly BlockingCollection<char> m_Keys = new();
    string m_LastBuild = "";

    DevCommand(GamePaths paths, ModProject project, SourceWatch watch)
    {
        m_Paths = paths;
        m_Project = project;
        m_Watch = watch;
        m_Quick = new QuickBuild(project, watch);
        new Thread(ReadKeys) { IsBackground = true }.Start();
    }

    public static int Run(string[] args, GamePaths paths)
    {
        try
        {
            if (args.Length > 1 || args.Length == 1 && args[0].StartsWith('-'))
                throw new ReleaseException("Usage: cimworks dev [the mod's project or folder]");
            ModProject project = ModProject.Open(args.FirstOrDefault());
            using var watch = new SourceWatch(project.ProjectFolders(), project.UiFolder());
            return new DevCommand(paths, project, watch).Run();
        }
        catch (ReleaseException e)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }

    /// <summary>The game version that the loader was built for, such as "1.7.0f1". Null if it isn't there or doesn't say.</summary>
    public static string? LoaderGameVersion() => !File.Exists(s_Loader) ? null
        : Assembly.LoadFile(s_Loader).GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "GameVersion")?.Value;

    int Run()
    {
        using Process? running = GamePaths.Game();
        if (running == null)
        {
            InstallLoader();
            return StartAndFollow();
        }
        Say($"The game is already running. {m_Project.Name} gets your latest code now.");
        return Follow(running, swapNow: true) ? StartAndFollow() : 0;
    }

    int StartAndFollow()
    {
        while (true)
        {
            Say($"Building {m_Project.Name} the normal way...");
            while (!Build(null))
            {
                Say("Fix it and save; it is built again then. Q: stop");
                while (!m_Watch.TryTake())
                    if (NextKey(100) == 'q')
                        return 1;
            }
            m_Watch.TryTake();
            WarnAboutStoreCopy();
            Say("Starting the game through Steam...");
            GamePaths.LaunchThroughSteam(null);
            using Process? game = WaitForGame();
            if (game == null || !Follow(game, swapNow: false))
                return 0;
        }
    }

    Process? WaitForGame()
    {
        var waiting = Stopwatch.StartNew();
        bool hinted = false;
        while (true)
        {
            if (GamePaths.Game() is { } game)
                return game;
            if (NextKey(500) == 'q')
                return null;
            if (!hinted && waiting.Elapsed.TotalSeconds > 60)
            {
                Say("Still waiting for the game. If the Paradox launcher or a question from Steam is open, go on there. Q: stop");
                hinted = true;
            }
        }
    }

    /// <summary>Swaps in what is saved until the game closes. False if the user stops.</summary>
    bool Follow(Process game, bool swapNow)
    {
        GameInbox? inbox = WaitForLoader(game, out bool stopped);
        if (stopped)
            return false;
        if (inbox != null)
        {
            WarnAboutGameVersion();
            Say("Ready. Save a file to swap it in. R: start over with empty data, Q: stop");
            bool fresh = false;
            while (!game.HasExited)
            {
                if (swapNow || m_Watch.TryTake())
                    Swap(inbox, game, fresh);
                (swapNow, fresh) = (false, false);
                char key = NextKey(20);
                if (key == 'q')
                {
                    if (m_LastBuild.Length > 0)
                        Say("Stopped. The Mods folder still has the build that the game started with, so build the mod before the next start (cimworks dev does).");
                    return false;
                }
                if (key == 'r')
                    (swapNow, fresh, m_LastBuild) = (true, true, "");
            }
            inbox.Remove();
        }

        // The hot builds only ever were in memory.
        Say("The game closed. Building normally, so that the Mods folder has your latest code...");
        m_LastBuild = "";
        Build(null);
        Say("S: start the game again, Q: stop");
        while (true)
        {
            char key = NextKey(1000);
            if (key is 's' or 'q')
                return key == 's';
        }
    }

    GameInbox? WaitForLoader(Process game, out bool stopped)
    {
        stopped = false;
        if (GameInbox.Of(game.Id) is { } ready)
            return ready;
        Say("Waiting for the game to load its mods...");
        while (!game.HasExited)
        {
            if (GameInbox.Of(game.Id) is { } inbox)
                return inbox;
            if (DateTime.Now - game.StartTime > TimeSpan.FromMinutes(5))
            {
                WarnAboutGameVersion();
                throw new ReleaseException($"The running game doesn't have the loader, or an older one. Quit the game and run this again, which puts it into {m_Paths.Mods}.");
            }
            if (NextKey(500) == 'q')
            {
                stopped = true;
                return null;
            }
        }
        return null;
    }

    void Swap(GameInbox inbox, Process game, bool fresh)
    {
        try { BuildAndSend(inbox, game, fresh); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            m_LastBuild = "";
            if (inbox.IsThere) // or else the game is closing, which Follow notices in a moment
                Say($"The build didn't get to the game: {e.Message}", ConsoleColor.Red);
        }
    }

    void BuildAndSend(GameInbox inbox, Process game, bool fresh)
    {
        string folder = inbox.NewBuild();
        if (!Build(folder, quick: !fresh))
        {
            GameInbox.Discard(folder);
            return;
        }
        string build = string.Join(" ", Directory.GetFiles(folder, "*.dll").Order(StringComparer.Ordinal).Select(Candidate.Sha256));
        if (build == m_LastBuild)
        {
            GameInbox.Discard(folder);
            Say("Nothing in the code changed.");
            Check(inbox);
            return;
        }
        m_LastBuild = build;
        string file = inbox.Send(folder, fresh);
        Check(inbox); // while the game takes the build
        var waiting = Stopwatch.StartNew();
        bool hinted = false;
        while (!game.HasExited)
        {
            if (GameInbox.TakeAnswer(file) is { } answer)
            {
                Say(string.Join(Environment.NewLine + "         ", answer.Lines.DefaultIfEmpty("Done.")), answer.Worked ? ConsoleColor.Green : ConsoleColor.Red);
                return;
            }
            if (!hinted && waiting.Elapsed.TotalSeconds > 3)
            {
                Say("The game is busy. It takes the build when it is done.");
                hinted = true;
            }
            Thread.Sleep(50);
        }
    }

    void Check(GameInbox inbox)
    {
        if (!m_Quick.Check(inbox))
            Say("The C# compiler alone makes a different DLL than this project's build, so every save takes a whole build.");
    }

    /// <param name="hotFolder">Null for a normal build, which ends up in the Mods folder.</param>
    /// <param name="quick">Without MSBuild, if only the code changed.</param>
    bool Build(string? hotFolder, bool quick = false)
    {
        // What "dotnet build" runs too. But that leaves two empty folders and a log in the temp folder every time (seen with SDK 8.0.101).
        var args = new List<string> { "msbuild", m_Project.File, "-restore", "-p:Configuration=Debug", "-nologo", "-v:q", "-clp:NoSummary" };
        var environment = new Dictionary<string, string>();
        if (hotFolder != null)
        {
            args.Add(Tool.Property("CustomAfterMicrosoftCommonTargets", Path.Combine(AppContext.BaseDirectory, "Cimworks.Hot.targets")));
            args.Add(Tool.Property("HotDir", hotFolder));
            args.Add(Tool.Property("CimworksNotes", "true"));
        }
        else if (!string.Equals(m_Paths.Mods, Environment.GetEnvironmentVariable("CSII_LOCALMODSPATH", EnvironmentVariableTarget.User), StringComparison.OrdinalIgnoreCase))
        {
            // With --user-data. The toolchain deploys to the game's own folder unless it is told otherwise.
            args.Add(Tool.Property("LocalModsPath", m_Paths.Mods));
            args.Add(Tool.Property("UserDataPath", m_Paths.UserData));
            environment["CSII_USERDATAPATH"] = m_Paths.UserData; // for the UI
        }
        RunResult? result = quick ? m_Quick.Build(hotFolder!) : null;
        if (result == null)
        {
            DateTime started = DateTime.UtcNow;
            result = Tool.Run("dotnet", args, m_Project.Folder, environment);
            if (hotFolder != null && result.ExitCode == 0)
                m_Quick.Learn(hotFolder, started);
        }
        if (result.ExitCode == 0)
            return true;
        if (hotFolder != null && !Directory.Exists(hotFolder))
            return false; // the game is closing and took it along; that's no mistake in the code
        // "C:\...\File.cs(3,5): error CS0103: text [C:\...\MyMod.csproj]"
        List<string> errors = result.Output.Split('\n').Where(l => Regex.IsMatch(l, @"\berror\b"))
            .Select(l => Regex.Replace(l.Trim(), @" \[[^\]]*proj\]$", "").Replace(m_Project.SourceRoot + Path.DirectorySeparatorChar, "")).Distinct().ToList();
        Say("It doesn't build:", ConsoleColor.Red);
        foreach (string line in errors.Count > 0 ? errors.Take(10) : result.Output.Trim().Split('\n').TakeLast(10))
            Console.WriteLine("         " + line.TrimEnd());
        if (errors.Count > 10)
            Console.WriteLine($"         and {errors.Count - 10} more");
        return false;
    }

    /// <summary>Puts the loader that came with this tool into the Mods folder. Only while the game is closed.</summary>
    void InstallLoader()
    {
        string target = (Directory.Exists(m_Paths.Mods) ? Directory.GetFiles(m_Paths.Mods, kLoader + ".dll", SearchOption.AllDirectories).FirstOrDefault() : null)
            ?? Path.Combine(m_Paths.Mods, "HotReloadLoader", kLoader + ".dll");
        if (!File.Exists(s_Loader))
        {
            if (File.Exists(target))
                return;
            throw new ReleaseException("This copy of cimworks was built without the loader. Build it where the game's modding toolchain is installed (Options > Modding).");
        }
        if (File.Exists(target) && Candidate.Sha256(s_Loader) == Candidate.Sha256(target))
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(s_Loader, target, overwrite: true);
        Say($"Put the hot reload loader into {Path.GetDirectoryName(target)}");
    }

    /// <summary>The game writes its version down when it starts, so this is only right once it runs.</summary>
    void WarnAboutGameVersion()
    {
        if (LoaderGameVersion() is { } builtFor && m_Paths.GameVersion() is { } version && version != builtFor)
            Say($"Your game is version {version}, but this cimworks was made for {builtFor}, so hot reload may not work. "
                + "How to get a newer one: https://github.com/ngitman/cimworks/blob/main/docs/command-line.md#installing-it", ConsoleColor.Yellow);
    }

    /// <summary>The game loads what is in Mods and what the playset has, even if that is the same mod twice.</summary>
    void WarnAboutStoreCopy()
    {
        if (LauncherState.TryRead(m_Paths.LauncherDb, out _) is { Active: { } playset } launcher
            && ModInventory.Scan(m_Paths, launcher).Any(m => m.Place == LocalPlace.Mods && m.Assemblies.Contains(m_Project.Name + ".dll")
                && m.Store is { } store && launcher.IsEnabled(playset, store)))
            Say($"Careful: the playset \"{playset.Name}\" also has the store copy of {m_Project.Name}, so the game would load both. "
                + "Switch to a playset without it, in the launcher or the game's Playsets menu.", ConsoleColor.Yellow);
    }

    static void Say(string text, ConsoleColor? color = null)
    {
        Console.Write($"{DateTime.Now:HH:mm:ss} ");
        if (color != null && !Console.IsOutputRedirected)
            Console.ForegroundColor = color.Value;
        Console.WriteLine(text);
        if (color != null && !Console.IsOutputRedirected)
            Console.ResetColor();
    }

    void ReadKeys()
    {
        while (true)
        {
            int key = Console.IsInputRedirected ? Console.In.Read() : Console.ReadKey(intercept: true).KeyChar;
            if (key < 0)
                return;
            m_Keys.Add(char.ToLowerInvariant((char)key));
        }
    }

    /// <summary>The next key that was pressed, or '\0' if there is none within that time.</summary>
    char NextKey(int milliseconds) => m_Keys.TryTake(out char key, milliseconds) ? key : '\0';
}
