// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using Cimworks;
using Cimworks.Dev;
using Cimworks.Release;
using Cimworks.Test;

// cimworks: dev tools for Cities: Skylines II modders.
var rest = new List<string>();
string? userData = null;
string? stash = null;
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--user-data" && i + 1 < args.Length)
        userData = args[++i];
    else if (args[i] == "--stash" && i + 1 < args.Length)
        stash = args[++i];
    else
        rest.Add(args[i]);
}

GamePaths paths = GamePaths.Resolve(userData, stash);
string command = rest.Count > 0 ? rest[0].ToLowerInvariant() : "help";
string[] commandArgs = rest.Skip(1).ToArray();

switch (command)
{
    case "dev":
        return DevCommand.Run(commandArgs, paths);
    case "mode":
        return ModeCommand.Run(commandArgs, paths);
    case "launch":
        if (paths.GameIsRunning())
        {
            Console.Error.WriteLine("The game is already running.");
            return 1;
        }
        GamePaths.LaunchThroughSteam(commandArgs.Length > 0 ? string.Join(" ", commandArgs) : null);
        Console.WriteLine(commandArgs.Length > 0
            ? "Launching through Steam (Steam asks you to allow the extra arguments)."
            : "Launching through Steam with the game's Steam launch options.");
        return 0;
    case "logs":
        return LogsCommand.Run(commandArgs, paths);
    case "release":
        return ReleaseCommand.Run(commandArgs, paths, Console.IsInputRedirected ? null : question =>
        {
            Console.Write(question);
            return Console.ReadLine();
        });
    case "test":
        return TestCommand.Run(commandArgs, paths);
    case TestHost.Command:
        return TestHost.Run(commandArgs);
    case "--version":
        Console.WriteLine($"cimworks {typeof(GamePaths).Assembly.GetName().Version!.ToString(3)}, "
            + (DevCommand.LoaderGameVersion() is { } game ? $"hot reload loader for game version {game}" : "without a hot reload loader"));
        return 0;
    default:
        Console.WriteLine($"""
            cimworks: dev tools for Cities: Skylines II modders

            {DevCommand.Help}

              cimworks mode               which copy of each local mod the game will load
              cimworks mode dev [mod...]  move stashed local builds back into Mods (all if none named)
              cimworks mode store [mod...] move local builds out of Mods into the stash (all if none named)
              cimworks launch [flags]     start the game through Steam
              cimworks logs [mod]         follow a mod's logs and errors while the game runs (more: cimworks logs --help)

            {TestCommand.Help}

            {ReleaseCommand.Help}

            Dev mode needs a playset with the store copies disabled (e.g. "Dev"); switch playsets in the
            launcher or the game's Playsets menu. cimworks reads playsets but never changes them.

            cimworks --version says which version this is, and which version of the game its hot reload loader was made for.

            Options: --user-data <dir>  the game's user data folder (default: CSII_USERDATAPATH, then LocalLow)
                     --stash <dir>      where stashed builds go (default: CS2DEV_STASH, then %LOCALAPPDATA%\cs2dev\stash);
                                        must be outside the user data folder, which the game scans for mods
            """);
        return command == "help" ? 0 : 2;
}
