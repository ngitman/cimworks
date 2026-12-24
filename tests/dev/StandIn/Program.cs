// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later

//   Cities2 <game's Managed folder> <folder of the mod as it was at startup> <mod>    until a file "crash" or "quit" appears there
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using HotReload;

static class Program
{
    static int Main(string[] args)
    {
        string parent = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cs2dev", "hot");
        var startup = Directory.GetFiles(args[1], "*.dll").Select(DllFile.Read).ToDictionary(f => f.Name);
        using (var inbox = new BuildInbox(parent, Process.GetCurrentProcess().Id))
        {
            Console.WriteLine(inbox.Folder);
            for (int n = 1; !File.Exists(Path.Combine(args[1], "quit")); Thread.Sleep(50))
            {
                if (File.Exists(Path.Combine(args[1], "crash")))
                    Process.GetCurrentProcess().Kill();
                if (!inbox.TryTake(out string id, out List<DllFile> files, out _, out bool fresh))
                    continue;
                List<ModSplitter.Dll> dlls = ModDlls.Choose(args[2], files.ToDictionary(f => f.Name), startup);
                ModSplitter.Result split = ModSplitter.Split(dlls, ".hot" + n++, args[0]);
                bool works = split.NeedsRestart.Count == 0;
                inbox.Answer(id, works, new[] { works ? $"Swapped {string.Join("+", split.Dlls.Select(d => d.Name))}{(fresh ? " from scratch" : "")}" : "restart: " + split.NeedsRestart[0] });
            }
        }
        Thread.Sleep(2000); // the game also goes on for a while after the loader has cleaned up
        return 0;
    }
}
