// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

namespace Cimworks.Dev;

/// <summary>
/// The folder that the loader makes for one run of the game, takes builds from, and removes when the game quits.
/// src/HotReload.Loader/BuildInbox.cs is the other end.
/// </summary>
sealed class GameInbox
{
    readonly string m_Folder;
    int m_Count;

    GameInbox(string folder) => m_Folder = folder;

    /// <summary>Null while the loader isn't ready, or if that game runs without it.</summary>
    public static GameInbox? Of(int gameProcess)
    {
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cs2dev", "hot", $"run-{gameProcess}");
        return Directory.Exists(folder) ? new GameInbox(folder) : null;
    }

    /// <summary>False once the game has started to close.</summary>
    public bool IsThere => Directory.Exists(m_Folder);

    /// <summary>A new folder to build into. The loader doesn't look at it before it is sent.</summary>
    public string NewBuild() => Directory.CreateDirectory(Path.Combine(m_Folder, $"{Environment.ProcessId}-{++m_Count}.tmp")).FullName;

    /// <summary>Hands a finished build over, in one step.</summary>
    /// <param name="fresh">Start over with empty data.</param>
    /// <returns>Where the answer will be.</returns>
    public string Send(string build, bool fresh)
    {
        if (fresh)
            File.WriteAllText(Path.Combine(build, "fresh"), "");
        Directory.Move(build, Path.ChangeExtension(build, ".build"));
        return Path.ChangeExtension(build, ".txt");
    }

    /// <summary>What the loader said about a build, or null if it hasn't yet.</summary>
    public static (bool Worked, string[] Lines)? TakeAnswer(string file)
    {
        if (!File.Exists(file))
            return null;
        string[] lines = File.ReadAllLines(file);
        File.Delete(file);
        return (lines.FirstOrDefault() == "ok", lines.Skip(1).ToArray());
    }

    public static void Discard(string build)
    {
        try { Directory.Delete(build, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // gone already, or it goes with the game's folder
    }

    /// <summary>The loader does this when the game quits, but not when it crashes.</summary>
    public void Remove() => Discard(m_Folder);
}
