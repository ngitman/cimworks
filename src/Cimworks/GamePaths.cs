// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System.Diagnostics;

namespace Cimworks;

/// <summary>Where the game keeps user data, and the folders cimworks manages inside it.</summary>
sealed class GamePaths
{
    public const int SteamAppId = 949230;

    GamePaths(string userData, string stash)
    {
        UserData = userData;
        Stash = stash;
    }

    public string UserData { get; }
    /// <summary>Local mods. The game loads every folder here, whatever the active playset.</summary>
    public string Mods => Path.Combine(UserData, "Mods");
    /// <summary>
    /// Where `mode store` parks local builds. It must be outside the user-data folder: the game's 'User' asset
    /// database covers that whole folder, not just Mods, and loads any mod DLL it finds there.
    /// </summary>
    public string Stash { get; }
    public string LauncherDb => Path.Combine(UserData, "launcher-v2.sqlite");

    /// <summary>The installed game's version, such as "1.7.0f1", which the game writes at startup. Null if unknown.</summary>
    public string? GameVersion()
    {
        string file = Path.Combine(UserData, "version");
        return File.Exists(file) ? File.ReadAllText(file).Split(' ', 2)[0].Trim() is { Length: > 0 } version ? version : null : null;
    }

    public static GamePaths Resolve(string? overridePath, string? stashOverride = null)
    {
        string? dir = overridePath;
        if (string.IsNullOrEmpty(dir))
            dir = Environment.GetEnvironmentVariable("CSII_USERDATAPATH");
        if (string.IsNullOrEmpty(dir))
            dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "AppData", "LocalLow", "Colossal Order", "Cities Skylines II");
        string? stash = stashOverride;
        if (string.IsNullOrEmpty(stash))
            stash = Environment.GetEnvironmentVariable("CS2DEV_STASH");
        if (string.IsNullOrEmpty(stash))
            stash = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cs2dev", "stash");
        return new GamePaths(Path.GetFullPath(dir), Path.GetFullPath(stash));
    }

    /// <summary>True if the stash would be scanned by the game, which would defeat its purpose.</summary>
    public bool StashIsInsideUserData =>
        (Stash.TrimEnd('\\', '/') + Path.DirectorySeparatorChar)
            .StartsWith(UserData.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>Directory.Move, falling back to copy-then-delete when the two folders are on different drives.</summary>
    public static void MoveDirectory(string from, string to)
    {
        if (string.Equals(Path.GetPathRoot(from), Path.GetPathRoot(to), StringComparison.OrdinalIgnoreCase))
        {
            Directory.Move(from, to);
            return;
        }
        CopyDirectory(from, to);
        Directory.Delete(from, recursive: true);
    }

    static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string file in Directory.GetFiles(from))
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        foreach (string dir in Directory.GetDirectories(from))
            CopyDirectory(dir, Path.Combine(to, Path.GetFileName(dir)));
    }

    /// <summary>True when the game would see changes in this folder while it's running.</summary>
    public bool GameIsRunning()
    {
        // Test seam: lets the sandbox tests move folders while the real game is running. Honoured only for a
        // --user-data folder that isn't the game's own, so it can never touch a live Mods folder.
        if (Environment.GetEnvironmentVariable("CS2DEV_TEST_SANDBOX") == "1"
            && !string.Equals(UserData, Resolve(null).UserData, StringComparison.OrdinalIgnoreCase))
            return false;
        using Process? game = Game();
        return game != null;
    }

    public static Process? Game() => Process.GetProcessesByName("Cities2").FirstOrDefault();

    /// <summary>
    /// Always through Steam: starting Cities2.exe directly fails ("A platform service integration failed to
    /// initialize") and opens the Paradox Launcher instead.
    /// </summary>
    public static void LaunchThroughSteam(string? flags)
    {
        string url = string.IsNullOrWhiteSpace(flags)
            ? $"steam://rungameid/{SteamAppId}"
            : $"steam://run/{SteamAppId}//{flags}/";
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }
}
