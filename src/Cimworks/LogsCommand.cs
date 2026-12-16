// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System.Diagnostics;

namespace Cimworks;

/// <summary>`cimworks logs`: starts cimworks-logs (src/cimworks-logs, in Rust), which does the work in this window.</summary>
static class LogsCommand
{
    public static int Run(string[] args, GamePaths paths)
    {
        // Cimworks.csproj puts it here if it was built.
        string program = Path.Combine(AppContext.BaseDirectory, "cimworks-logs.exe");
        if (!File.Exists(program))
        {
            Console.Error.WriteLine("The log viewer isn't built yet. It's a separate program, in Rust. In the cimworks repository, run:");
            Console.Error.WriteLine("  cargo build --release --manifest-path src/cimworks-logs/Cargo.toml");
            Console.Error.WriteLine("Then run this again. If you installed cimworks as a .NET tool, pack and install it again first.");
            return 1;
        }

        var start = new ProcessStartInfo(program) { UseShellExecute = false };
        start.ArgumentList.Add("--user-data");
        start.ArgumentList.Add(paths.UserData);
        foreach (string arg in args)
            start.ArgumentList.Add(arg);

        // Ctrl+C reaches both programs. Let the viewer stop first, so it can't print over the next prompt.
        Console.CancelKeyPress += (_, e) => e.Cancel = true;
        using Process viewer = Process.Start(start)!;
        viewer.WaitForExit();
        return viewer.ExitCode;
    }
}
