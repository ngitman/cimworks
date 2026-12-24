// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace HotReload
{
    /// <summary>
    /// Where `cimworks dev` leaves new builds for this run of the game. The folder is named after the game's process, made
    /// at the start and removed at the end, so nobody has to choose one or clean it up, and nothing is left for the next run.
    /// A build arrives as one folder, renamed to *.build once it is complete. It is read into memory and deleted right away;
    /// a text file with the outcome takes its place. src/Cimworks/Dev/GameInbox.cs is the other end.
    /// </summary>
    sealed class BuildInbox : IDisposable
    {
        const string kPrefix = "run-";

        /// <summary>In a build's folder: start over with empty data.</summary>
        public const string FreshMarker = "fresh";

        public string Folder { get; }

        readonly HashSet<string> m_Taken = new HashSet<string>();

        /// <param name="parent">Shared by every run of the game.</param>
        public BuildInbox(string parent, int process)
        {
            Folder = Path.Combine(parent, kPrefix + process);
            foreach (string old in Directory.Exists(parent) ? Directory.GetDirectories(parent, kPrefix + "*") : new string[0])
                if (int.TryParse(Path.GetFileName(old).Substring(kPrefix.Length), out int owner) && (owner == process || !IsRunning(owner, old)))
                    Delete(old); // the game crashed that time
            Directory.CreateDirectory(Folder);
        }

        /// <summary>Windows gives process numbers out again, so a process that is younger than the folder isn't its owner.</summary>
        static bool IsRunning(int process, string folder)
        {
            try
            {
                using (Process owner = Process.GetProcessById(process))
                    return !owner.HasExited && owner.StartTime.ToUniversalTime() <= Directory.GetCreationTimeUtc(folder);
            }
            catch (Exception e) when (e is ArgumentException || e is InvalidOperationException || e is Win32Exception) { return false; }
        }

        /// <summary>Takes the oldest build that is waiting. False if there is none.</summary>
        /// <param name="unreadable">Files in it that aren't .NET assemblies.</param>
        public bool TryTake(out string id, out List<DllFile> files, out List<string> unreadable, out bool fresh)
        {
            (id, files, unreadable, fresh) = (null, new List<DllFile>(), new List<string>(), false);
            string build = null;
            foreach (string found in Directory.Exists(Folder) ? Directory.GetDirectories(Folder, "*.build").OrderBy(Directory.GetCreationTimeUtc).ToArray() : new string[0])
            {
                if (m_Taken.Contains(found))
                    Delete(found); // a virus scanner still had it open the last time
                else
                    build = build ?? found;
            }
            if (build == null)
                return false;
            id = Path.GetFileNameWithoutExtension(build);
            fresh = File.Exists(Path.Combine(build, FreshMarker));
            foreach (string path in Directory.GetFiles(build, "*.dll"))
            {
                try { files.Add(DllFile.Read(path)); }
                catch (BadImageFormatException) { unreadable.Add(Path.GetFileName(path)); }
            }
            m_Taken.Add(build);
            Delete(build);
            return true;
        }

        /// <summary>Tells `cimworks dev` what became of a build.</summary>
        public void Answer(string id, bool worked, IEnumerable<string> lines)
        {
            string file = Path.Combine(Folder, id + ".txt");
            File.WriteAllLines(file + ".tmp", new[] { worked ? "ok" : "failed" }.Concat(lines));
            File.Move(file + ".tmp", file);
        }

        public void Dispose() => Delete(Folder);

        static void Delete(string folder)
        {
            try { Directory.Delete(folder, true); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { } // the next start tries again
        }
    }
}
