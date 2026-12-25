// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

namespace Cimworks;

sealed record Playset(string Id, string Name, bool IsActive);

sealed record StoreMod(string Id, string? PdxId, string Name, string? Version, string? DirPath);

/// <summary>
/// Playsets and subscribed Paradox Mods, read from a copy of the launcher's database
/// (launcher-v2.sqlite). cimworks never writes to the real file: switching playsets stays a click in the
/// launcher or the game's Playsets menu.
/// </summary>
sealed class LauncherState
{
    readonly Dictionary<(string Playset, string Mod), bool> m_Enabled = new();

    public List<Playset> Playsets { get; } = new();
    public List<StoreMod> Mods { get; } = new();
    public Playset? Active => Playsets.FirstOrDefault(p => p.IsActive);

    public bool IsEnabled(Playset playset, StoreMod mod) =>
        m_Enabled.TryGetValue((playset.Id, mod.Id), out bool enabled) && enabled;

    public static LauncherState? TryRead(string dbPath, out string? error)
    {
        error = null;
        if (!File.Exists(dbPath))
        {
            error = $"{dbPath} not found";
            return null;
        }

        string copy = Path.Combine(Path.GetTempPath(), $"cimworks-launcher-{Guid.NewGuid():N}.sqlite");
        try
        {
            // Copy the database with its write-ahead log, if any, so a launcher that has it open can't
            // block us or be disturbed by us.
            File.Copy(dbPath, copy);
            foreach (string suffix in new[] { "-wal", "-shm" })
                if (File.Exists(dbPath + suffix))
                    File.Copy(dbPath + suffix, copy + suffix);

            var state = new LauncherState();
            using (var database = new WindowsSqlite(copy))
            {
                database.Query("select id, name, isActive from playsets where coalesce(isRemoved, 0) = 0",
                    column => state.Playsets.Add(new Playset(column(0)!, column(1) ?? "(unnamed)", IsTrue(column(2)))));
                database.Query("select id, pdxId, coalesce(displayName, name), version, dirPath from mods",
                    column => state.Mods.Add(new StoreMod(column(0)!, column(1), column(2) ?? "(unnamed)", column(3), column(4))));
                database.Query("select playsetId, modId, enabled from playsets_mods",
                    column => state.m_Enabled[(column(0)!, column(1)!)] = IsTrue(column(2)));
            }
            return state;
        }
        catch (Exception e)
        {
            error = e.Message;
            return null;
        }
        finally
        {
            foreach (string path in new[] { copy, copy + "-wal", copy + "-shm" })
                try { File.Delete(path); } catch { /* temp file; harmless if it stays */ }
        }
    }

    static bool IsTrue(string? column) => column is not (null or "0");
}
