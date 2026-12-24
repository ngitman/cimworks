// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using Cimworks.Release;

namespace Cimworks.Dev;

/// <summary>Notices when a source file of the mod is saved.</summary>
sealed class SourceWatch : IDisposable
{
    /// <summary>Editors save in several steps, and "save all" or a branch switch changes many files. But this is part of every wait.</summary>
    static readonly TimeSpan s_Settle = TimeSpan.FromMilliseconds(100);

    readonly List<FileSystemWatcher> m_Watchers = new();
    readonly Dictionary<string, string> m_Contents = new(StringComparer.OrdinalIgnoreCase);
    readonly string? m_Ui;
    DateTime? m_Changed;

    /// <param name="ui">The UI project, which npm builds and the game reloads by itself.</param>
    public SourceWatch(IEnumerable<string> folders, string? ui)
    {
        m_Ui = ui == null ? null : ui.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        foreach (string folder in folders)
        {
            var watcher = new FileSystemWatcher(folder)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            watcher.Changed += (_, e) => Look(folder, e.FullPath);
            watcher.Created += (_, e) => Look(folder, e.FullPath);
            watcher.Deleted += (_, e) => Look(folder, e.FullPath);
            watcher.Renamed += (_, e) => Look(folder, e.FullPath);
            watcher.Error += (_, _) => Note(); // too much at once to tell what it was
            watcher.EnableRaisingEvents = true;
            m_Watchers.Add(watcher);
        }
    }

    /// <summary>The files that it watches.</summary>
    public IEnumerable<string> Files() => m_Watchers.SelectMany(w => ModProject.Walk(w.Path, depth: 20)).Where(Counts);

    /// <summary>Not the UI, and not what editors keep for themselves.</summary>
    bool Counts(string path)
    {
        string name = Path.GetFileName(path);
        return !(m_Ui != null && path.StartsWith(m_Ui, StringComparison.OrdinalIgnoreCase)
            || name.StartsWith('.') || name.EndsWith('~') || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));
    }

    void Look(string folder, string path)
    {
        if (ModProject.IsGenerated(Path.Combine(Path.GetRelativePath(folder, path), "x")) || Directory.Exists(path) || !Counts(path))
            return;
        string now;
        try { now = File.Exists(path) ? Candidate.Sha256(path) : "gone"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { now = Guid.NewGuid().ToString(); } // still being written; there will be another event
        lock (m_Contents)
        {
            // Not for a file that was only touched, or that a build step writes anew each time.
            if (m_Contents.TryGetValue(path, out string? before) && before == now)
                return;
            m_Contents[path] = now;
        }
        Note();
    }

    void Note()
    {
        lock (m_Contents)
            m_Changed = DateTime.UtcNow;
    }

    /// <summary>True once after something was saved and nothing more has come for a moment.</summary>
    public bool TryTake()
    {
        lock (m_Contents)
        {
            if (m_Changed is not { } changed || DateTime.UtcNow - changed < s_Settle)
                return false;
            m_Changed = null;
            return true;
        }
    }

    public void Dispose() => m_Watchers.ForEach(w => w.Dispose());
}
