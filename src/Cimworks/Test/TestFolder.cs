// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

namespace Cimworks.Test;

/// <summary>
/// The temporary folder of one test run. Every folder that the game's code, the mod or a test can ask for is in here,
/// so that nothing of the user's is read or changed.
/// </summary>
sealed class TestFolder(string root)
{
    public string Root => root;
    /// <summary>What the toolchain takes for the game's user data folder. It deploys the mod to its Mods folder.</summary>
    public string Build => Path.Combine(root, "build");
    /// <summary>The game's user data folder, as far as the tests know: settings, saves, logs.</summary>
    public string UserData => Path.Combine(root, "user-data");
    /// <summary>In place of the installed game's Cities2_Data. Empty.</summary>
    public string GameData => Path.Combine(root, "game-data");
    public string Temp => Path.Combine(root, "temp");
    /// <summary>In place of Documents, AppData and the other folders Windows has for a user.</summary>
    public string Windows => Path.Combine(root, "windows");
    /// <summary>
    /// Holds the name of the running test, until all are done. This is how a crash is noticed, and <see cref="Crash"/> adds
    /// what was running.
    /// </summary>
    public string Running => Path.Combine(root, "running.txt");

    public static TestFolder Create()
    {
        var folder = new TestFolder(Directory.CreateTempSubdirectory("cimworks-test-").FullName);
        foreach (string path in new[] { folder.Build, folder.UserData, folder.GameData, folder.Temp, folder.Windows })
            Directory.CreateDirectory(path);
        return folder;
    }

    /// <summary>Removes it with all that was written. A file can stay in use for a moment after its process has ended.</summary>
    public void Delete()
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                    if ((File.GetAttributes(file) & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(root, recursive: true);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt == 20)
                {
                    Console.Error.WriteLine($"Couldn't remove {root}: {e.Message}");
                    return;
                }
                Thread.Sleep(100);
            }
        }
    }
}
