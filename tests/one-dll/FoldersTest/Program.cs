// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later

// Checks the two ways a build gets into the game: the folder that `cimworks dev` uses, and the one to copy DLLs to.
//   FoldersTest <some DLL>
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using HotReload;

static class Program
{
    static int s_Failed;

    static int Main(string[] args)
    {
        try { return Folders(args[0]); }
        catch (Exception e)
        {
            Console.WriteLine("THREW " + e);
            return 2;
        }
    }

    static void Is(string what, object got, object want)
    {
        bool ok = Equals(got, want);
        s_Failed += ok ? 0 : 1;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {what}{(ok ? "" : $": {got}, not {want}")}");
    }

    static int Folders(string dll)
    {
        string root = Path.Combine(Path.GetTempPath(), "cimworks-folders-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            Process Start() => Process.Start(new ProcessStartInfo("ping", "-n 5 127.0.0.1") { UseShellExecute = false, RedirectStandardOutput = true });
            string Make(string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            Make("run-mine");
            Make("my-dlls");
            BuildInbox inbox;
            string Left() => string.Join(" ", Directory.GetDirectories(root).Select(Path.GetFileName).Where(n => n != Path.GetFileName(inbox.Folder)).OrderBy(n => n, StringComparer.Ordinal));
            using (Process crashed = Start(), other = Start(), unrelated = Start())
            {
                Make("run-" + crashed.Id);
                crashed.Kill();
                crashed.WaitForExit();
                Make("run-" + other.Id);
                Directory.SetCreationTimeUtc(Make("run-" + unrelated.Id), DateTime.UtcNow.AddHours(-1));
                inbox = new BuildInbox(root, Process.GetCurrentProcess().Id);
                Is("a crashed game's folder is removed", Left().Contains("run-" + crashed.Id), false);
                Is("also when another program has its process number now", Left().Contains("run-" + unrelated.Id), false);
                Is("another running game's folder and other folders stay", Left(), string.Join(" ", new[] { "my-dlls", "run-mine", "run-" + other.Id }.OrderBy(n => n, StringComparer.Ordinal)));
            }
            string build = Path.Combine(inbox.Folder, "1.tmp");
            Directory.CreateDirectory(build);
            File.Copy(dll, Path.Combine(build, "A.dll"));
            Is("an unfinished build isn't taken", inbox.TryTake(out _, out _, out _, out _), false);
            File.WriteAllText(Path.Combine(build, "B.dll"), "not a DLL");
            Directory.Move(build, Path.Combine(inbox.Folder, "1.build"));
            Is("a finished one is, whole", inbox.TryTake(out string id, out var files, out var unreadable, out _) && files.Count == 1 && unreadable.Single() == "B.dll" && id == "1", true);
            Is("and its files are gone", Directory.GetFileSystemEntries(inbox.Folder).Length, 0);
            inbox.Dispose();
            Is("nothing is left after the game", Directory.Exists(inbox.Folder), false);

            string hot = Path.Combine(root, "my-dlls");
            void Put(string name) { File.Copy(dll, Path.Combine(hot, name), true); File.SetLastWriteTimeUtc(Path.Combine(hot, name), DateTime.UtcNow); }
            Put("Old.dll");
            var folder = new HotFolder(hot);
            DateTime now = DateTime.UtcNow;
            int reloads = 0;
            string seen = null;
            void Poll(double seconds)
            {
                now = now.AddSeconds(seconds);
                folder.Look(now);
                if (!folder.TryRead(now, out var read, out _, out var changed))
                    return;
                reloads++;
                seen = $"{read.Count} read, changed {string.Join(" ", changed.OrderBy(c => c))}, leftover {string.Join(" ", folder.Leftovers)}";
            }
            Poll(0); Poll(2);
            Is("DLLs from before the start", seen, "1 read, changed Old.dll, leftover Old.dll");
            Put("Lib.dll"); Poll(0.5); Put("Mod.dll"); Poll(0.5); Poll(0.5); Poll(0.6); Poll(5);
            Is("two DLLs copied one after the other are one reload", reloads - 1 + ": " + seen, "1: 3 read, changed Lib.dll Mod.dll, leftover Old.dll");
            using (new FileStream(Path.Combine(hot, "Mod.dll"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                File.SetLastWriteTimeUtc(Path.Combine(hot, "Lib.dll"), DateTime.UtcNow.AddSeconds(9));
                Poll(1); Poll(2);
                Is("nothing is read while a file is being written", reloads, 2);
            }
            Poll(2);
            Is("but afterwards", reloads, 3);
        }
        finally { Directory.Delete(root, true); }
        return s_Failed;
    }
}
