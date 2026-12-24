// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace HotReload
{
    /// <summary>
    /// The folder that DLLs can be copied to without `cimworks dev`. A build can be several files, so nothing is read until
    /// the whole folder has been quiet for a moment; then everything that changed counts as one change.
    /// Polling is used instead of FileSystemWatcher because the game's own UILiveReload also polls
    /// (BufferedFileSystemWatcher with a PollingMode), which suggests the event-based watcher is unreliable under its Mono.
    /// </summary>
    sealed class HotFolder
    {
        const double kSettleSeconds = 1.0;

        readonly string m_Path;
        readonly Dictionary<string, (DateTime, long)> m_Stamps = new Dictionary<string, (DateTime, long)>(StringComparer.OrdinalIgnoreCase);
        HashSet<string> m_Changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        DateTime m_LastChange;
        bool m_Looked;

        /// <summary>DLLs that were already there at the first look and haven't changed since: builds from before this run.</summary>
        public HashSet<string> Leftovers { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public HotFolder(string path) => m_Path = path;

        /// <summary>Notes what changed since the last call. Returns the names of DLLs that were removed.</summary>
        public List<string> Look(DateTime now)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in Directory.Exists(m_Path) ? Directory.GetFiles(m_Path) : new string[0])
            {
                if (!IsDll(path) && !path.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase))
                    continue;
                var info = new FileInfo(path);
                var stamp = (info.LastWriteTimeUtc, info.Exists ? info.Length : 0);
                string name = Path.GetFileName(path);
                seen.Add(name);
                if (m_Stamps.TryGetValue(name, out var old) && old == stamp)
                    continue;
                m_Stamps[name] = stamp;
                Change(name, now);
            }
            m_Looked = true;
            List<string> gone = m_Stamps.Keys.Where(name => !seen.Contains(name)).ToList();
            foreach (string name in gone)
            {
                m_Stamps.Remove(name);
                Change(name, now);
            }
            return gone.Where(IsDll).ToList();
        }

        void Change(string name, DateTime now)
        {
            m_LastChange = now;
            if (!IsDll(name))
                return;
            m_Changed.Add(name);
            if (m_Looked)
                Leftovers.Remove(name);
            else
                Leftovers.Add(name);
        }

        static bool IsDll(string path) => path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);

        /// <summary>Reads every DLL in the folder once something has changed and nothing is being written any more.</summary>
        /// <param name="changed">Names of the ones that are new, different or gone since the last time.</param>
        public bool TryRead(DateTime now, out List<DllFile> files, out List<string> unreadable, out HashSet<string> changed)
        {
            (files, unreadable, changed) = (new List<DllFile>(), new List<string>(), m_Changed);
            if (m_Changed.Count == 0 || (now - m_LastChange).TotalSeconds < kSettleSeconds)
                return false;
            foreach (string name in m_Stamps.Keys.Where(IsDll))
            {
                try { files.Add(DllFile.Read(Path.Combine(m_Path, name))); }
                catch (BadImageFormatException) { unreadable.Add(name); }
                catch (IOException)
                {
                    m_LastChange = now; // still being written after all
                    return false;
                }
            }
            m_Changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return true;
        }
    }
}
