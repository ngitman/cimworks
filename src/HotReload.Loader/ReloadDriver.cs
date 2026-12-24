// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Game;
using Game.SceneFlow;
using UnityEngine;

namespace HotReload
{
    /// <summary>Looks for new builds four times a second and hands them to the Reloader, between two frames of the game.</summary>
    public sealed class ReloadDriver : MonoBehaviour
    {
        const float kPollSeconds = 0.25f;

        Reloader m_Reloader;
        BuildInbox m_Inbox;
        HotFolder m_Folder;
        float m_Timer;
        bool m_CheckedDuplicates;

        public void Init(UpdateSystem updateSystem)
        {
            string standard = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cs2dev", "hot");
            string folder = Environment.GetEnvironmentVariable("CS2_HOTRELOAD_DIR");
            folder = Path.GetFullPath(string.IsNullOrEmpty(folder) ? standard : folder);
            m_Reloader = new Reloader(updateSystem, gameObject.AddComponent<ReloadNotice>().Show);
            try
            {
                m_Inbox = new BuildInbox(standard, Process.GetCurrentProcess().Id);
                Mod.Log.InfoFormat("Ready for builds from `cimworks dev` in {0}", m_Inbox.Folder);
            }
            catch (Exception e) { Mod.Loud.ErrorFormat(e, "`cimworks dev` won't work: its folder in {0} can't be made", standard); }

            // The game's 'User' asset database covers its whole user-data folder (not just Mods), and loads any
            // mod DLL it finds there at startup. A hot folder inside it would load every module twice.
            string userData = Path.GetFullPath(Application.persistentDataPath).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            if ((folder.TrimEnd('\\', '/') + Path.DirectorySeparatorChar).StartsWith(userData, StringComparison.OrdinalIgnoreCase))
            {
                Mod.Loud.ErrorFormat("Not watching {0}: it is inside the game's user-data folder, so the game itself would load its DLLs at "
                    + "startup. Point CS2_HOTRELOAD_DIR somewhere else (the default is %LOCALAPPDATA%\\cs2dev\\hot).", folder);
                return;
            }
            Directory.CreateDirectory(folder);
            m_Folder = new HotFolder(folder);
            m_Folder.Look(DateTime.UtcNow); // what is there already is from before the game started
            Mod.Log.InfoFormat("Also watching {0} for DLLs that are copied there", folder);
        }

        void Update()
        {
            if (!m_CheckedDuplicates)
            {
                // First frame after OnLoad: every mod has loaded by now.
                m_CheckedDuplicates = true;
                DuplicateModCheck.Run();
            }
            if (m_Reloader == null)
                return;
            m_Reloader.Tick();
            m_Timer += Time.unscaledDeltaTime;
            // While a city is loading or the game quits, its systems are in between, so a new build waits until that is over.
            if (m_Timer < kPollSeconds || GameManager.instance?.state != GameManager.State.WorldReady)
                return;
            m_Timer = 0f;
            try
            {
                TakeFromInbox();
                if (m_Folder != null)
                    TakeFromFolder(DateTime.UtcNow);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                Mod.Log.WarnFormat("Looking for new builds failed, trying again: {0}", e.Message);
            }
        }

        void TakeFromInbox()
        {
            if (m_Inbox == null || !m_Inbox.TryTake(out string id, out List<DllFile> files, out List<string> unreadable, out bool fresh))
                return;
            Reloader.Outcome outcome = m_Reloader.ReloadMod(files, unreadable, fresh);
            m_Inbox.Answer(id, outcome.Worked, outcome.Lines);
        }

        void TakeFromFolder(DateTime now)
        {
            foreach (string gone in m_Folder.Look(now))
                m_Reloader.Unload(gone);
            if (!m_Folder.TryRead(now, out List<DllFile> files, out List<string> unreadable, out HashSet<string> changed))
                return;
            m_Reloader.Reload(files, unreadable, changed, m_Folder.Leftovers);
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
            m_Inbox?.Dispose();
        }

        void OnDestroy()
        {
            Shutdown();
        }
    }
}
