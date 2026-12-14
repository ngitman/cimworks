// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Game;
using UnityEngine;

namespace HotReload
{
    /// <summary>
    /// Polls the hot-module folder (outside the game's Mods folder) and reloads a DLL once it has
    /// stopped changing. Polling is used instead of FileSystemWatcher because the game's own
    /// UILiveReload also polls (BufferedFileSystemWatcher with a PollingMode), which suggests the
    /// event-based watcher is unreliable under the game's Mono.
    /// </summary>
    public sealed class ReloadDriver : MonoBehaviour
    {
        const float kPollSeconds = 0.5f;
        const double kSettleSeconds = 1.0;

        readonly Dictionary<string, (DateTime, long)> m_Stamps = new Dictionary<string, (DateTime, long)>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, DateTime> m_Pending = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        Reloader m_Reloader;
        string m_Dir;
        float m_Timer;
        bool m_CheckedDuplicates;

        public void Init(UpdateSystem updateSystem)
        {
            m_Dir = Environment.GetEnvironmentVariable("CS2_HOTRELOAD_DIR");
            if (string.IsNullOrEmpty(m_Dir))
                m_Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cs2dev", "hot");
            m_Dir = Path.GetFullPath(m_Dir);

            // The game's 'User' asset database covers its whole user-data folder (not just Mods), and loads any
            // mod DLL it finds there at startup. A hot folder inside it would load every module twice.
            string userData = Path.GetFullPath(Application.persistentDataPath).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            if ((m_Dir.TrimEnd('\\', '/') + Path.DirectorySeparatorChar).StartsWith(userData, StringComparison.OrdinalIgnoreCase))
            {
                Mod.Loud.ErrorFormat("Hot reload is off: the hot folder {0} is inside the game's user-data folder, so the game itself "
                    + "would load its DLLs at startup. Point CS2_HOTRELOAD_DIR somewhere else (the default is %LOCALAPPDATA%\\cs2dev\\hot).", m_Dir);
                return;
            }
            Directory.CreateDirectory(m_Dir);
            m_Reloader = new Reloader(updateSystem, gameObject.AddComponent<ReloadNotice>().Show);
            Mod.Log.InfoFormat("Watching {0} for hot modules", m_Dir);
        }

        void Update()
        {
            if (!m_CheckedDuplicates)
            {
                // First frame after OnLoad: every mod has loaded by now. Runs even when hot reload is off.
                m_CheckedDuplicates = true;
                DuplicateModCheck.Run();
            }
            if (m_Reloader == null)
                return;
            m_Reloader.Tick();
            m_Timer += Time.unscaledDeltaTime;
            if (m_Timer < kPollSeconds)
                return;
            m_Timer = 0f;

            DateTime now = DateTime.UtcNow;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in Directory.GetFiles(m_Dir, "*.dll"))
            {
                seen.Add(path);
                var info = new FileInfo(path);
                var stamp = (info.LastWriteTimeUtc, info.Length);
                if (!m_Stamps.TryGetValue(path, out var old) || old != stamp)
                {
                    m_Stamps[path] = stamp;
                    m_Pending[path] = now;
                }
            }

            foreach (string gone in m_Stamps.Keys.Where(k => !seen.Contains(k)).ToList())
            {
                m_Stamps.Remove(gone);
                m_Pending.Remove(gone);
                m_Reloader.Unload(gone);
            }

            foreach (var entry in m_Pending.ToList())
            {
                if ((now - entry.Value).TotalSeconds < kSettleSeconds)
                    continue;
                byte[] image;
                byte[] symbols;
                try
                {
                    image = File.ReadAllBytes(entry.Key);
                    string pdb = Path.ChangeExtension(entry.Key, ".pdb");
                    symbols = File.Exists(pdb) ? File.ReadAllBytes(pdb) : null;
                }
                catch (IOException)
                {
                    m_Pending[entry.Key] = now; // still being written; try again next poll
                    continue;
                }
                m_Pending.Remove(entry.Key);
                m_Reloader.Reload(entry.Key, image, symbols);
            }
        }

        /// <summary>
        /// Tears down every hot module now. Called from Mod.OnDispose, which the game runs on quit before it
        /// destroys the world; Object.Destroy alone would only reach OnDestroy a frame later, after the world
        /// (and the modules' systems) are gone.
        /// </summary>
        public void Shutdown()
        {
            if (m_Reloader == null)
                return;
            try { m_Reloader.UnloadAll(); }
            catch (Exception e) { Mod.Log.ErrorFormat(e, "Unloading hot modules at shutdown failed"); }
            m_Reloader = null;
        }

        void OnDestroy()
        {
            Shutdown();
        }
    }
}
