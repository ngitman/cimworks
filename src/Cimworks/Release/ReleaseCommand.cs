// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System.Text.RegularExpressions;

namespace Cimworks.Release;

/// <summary>
/// `cimworks release`: check and build a mod into a candidate folder, then upload that folder to Paradox Mods with the
/// game's own ModPublisher, which signs in with the account you use in the game. cimworks never sees a password.
/// Nothing is uploaded until someone types the version at a prompt; there's no option to skip that.
/// </summary>
sealed class ReleaseCommand
{
    public const string Help = """
          cimworks release [mod]             check a mod, build it and package it, ready to test
          cimworks release publish [mod]     upload that build to Paradox Mods, after you confirm
          cimworks release version <x.y.z> [mod]
                                             set the next version and draft its change log
            [mod]                a .csproj or a folder to look in (default: the current folder)
            --out <dir>          where builds go (default: dist, in the repository or next to the mod)
            --dry-run            with publish: do everything except the upload, and show the upload command
            --skip-tests         don't run the repository's test projects
            --allow-local-paths  release even if a file holds a folder path from this computer
        """;

    readonly GamePaths m_Paths;
    readonly Func<string, string?>? m_Ask;

    string? m_Where;
    string? m_Out;
    bool m_DryRun;
    bool m_SkipTests;
    bool m_AllowLocalPaths;

    ReleaseCommand(GamePaths paths, Func<string, string?>? ask)
    {
        m_Paths = paths;
        m_Ask = ask;
    }

    /// <param name="ask">Shows a question and returns what was typed, or null if there's nobody to ask.</param>
    public static int Run(string[] args, GamePaths paths, Func<string, string?>? ask)
    {
        try
        {
            return new ReleaseCommand(paths, ask).Run(args);
        }
        catch (ReleaseException e)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }

    int Run(string[] args)
    {
        var words = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--out" when i + 1 < args.Length: m_Out = Path.GetFullPath(args[++i]); break;
                case "--dry-run": m_DryRun = true; break;
                case "--skip-tests": m_SkipTests = true; break;
                case "--allow-local-paths": m_AllowLocalPaths = true; break;
                case { } option when option.StartsWith('-'): return Usage($"Unknown option {option}.");
                default: words.Add(args[i]); break;
            }
        }

        string action = words.FirstOrDefault()?.ToLowerInvariant() ?? "";
        if (action is "publish" or "version")
            words.RemoveAt(0);
        else
            action = "build";
        string? version = null;
        if (action == "version")
        {
            version = words.FirstOrDefault();
            if (version == null || !Regex.IsMatch(version, @"^\d+(\.\d+){1,3}$"))
                return Usage("Say which version, for example: cimworks release version 1.2.0");
            words.RemoveAt(0);
        }
        if (words.Count > 1)
            return Usage($"Don't know what to do with '{words[1]}'.");
        if (m_DryRun && action != "publish")
            return Usage("--dry-run goes with publish. A plain `cimworks release` never uploads anything.");
        m_Where = words.FirstOrDefault();

        return action switch
        {
            "version" => SetVersion(version!),
            "publish" => Publish(),
            _ => Build(),
        };

        static int Usage(string problem)
        {
            Console.Error.WriteLine(problem);
            Console.Error.WriteLine();
            Console.Error.WriteLine(Help);
            return 2;
        }
    }

    string OutRoot(ModProject mod) => m_Out ?? Path.Combine(mod.SourceRoot, "dist");

    static void Step(string text)
    {
        Console.WriteLine();
        Console.WriteLine($"== {text}");
    }

    static void Note(string text) => Console.WriteLine($"   {text}");

    static void Report(List<string> problems, List<string> warnings)
    {
        foreach (string warning in warnings)
            Console.WriteLine($"   note: {warning}");
        if (problems.Count > 0)
            throw new ReleaseException("Fix this first:\n" + string.Join("\n", problems.Select(p => $"  - {p}")));
    }

    // ------------------------------------------------------------------------------------------------ version

    int SetVersion(string version)
    {
        ModProject mod = ModProject.Open(m_Where);
        PublishConfig config = mod.Config;
        string old = config.Version;
        if (Version.TryParse(old, out Version? current) && Compare(Version.Parse(version), current) <= 0)
            throw new ReleaseException($"{version} isn't newer than the current {old}.");

        var changes = new List<MergedChange>();
        string since = "";
        if (mod.Repo is { } repo)
        {
            string prefix = repo.TagPrefix(mod.Name);
            if (repo.TagExists(prefix + version))
                throw new ReleaseException($"The tag {prefix}{version} already exists.");
            changes = repo.MergedSince(prefix, mod.ConfigPath, out since);
        }

        bool multiLine = config.IsMultiLine("ChangeLog");
        string draft = changes.Count == 0 ? "DRAFT: what's new for players"
            : multiLine ? "DRAFT:\n" + string.Join("\n", changes.Select(c => $"- {c.Title}"))
            : "DRAFT: " + string.Join("; ", changes.Select(c => c.Title));
        config.Set("ModVersion", version);
        config.Set("ChangeLog", draft);
        config.Save();

        Step($"{config.DisplayName} {old} -> {version}");
        if (changes.Count > 0)
        {
            Note($"Changes since {since}:");
            foreach (MergedChange change in changes)
                Note($"  {(change.Number.Length > 0 ? $"#{change.Number}" : ""),-6} {change.Title}");
        }
        Note($"Written to {mod.ConfigPath}");
        Console.WriteLine();
        Console.WriteLine("Next: rewrite ChangeLog there for players and delete \"DRAFT: \". Then run: cimworks release");
        return 0;

        // "1.2" and "1.2.0" are the same version.
        static int Compare(Version a, Version b) => Full(a).CompareTo(Full(b));
        static Version Full(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));
    }

    // -------------------------------------------------------------------------------------------------- build

    int Build()
    {
        ModProject mod = ModProject.Open(m_Where);
        PublishConfig config = mod.Config;
        Step($"Checking {config.DisplayName} {config.Version}");
        var problems = new List<string>();
        var warnings = new List<string>();
        config.Check(mod.Folder, m_Paths.GameVersion(), problems, warnings);
        CheckRepo(mod, warnings);
        // These matter only for the upload, so here they're a heads-up.
        config.CheckChangeLog(warnings);
        CheckNotReleased(mod, warnings);
        Report(problems, warnings);

        Candidate candidate = BuildCandidate(mod, mod.SourceStamp());
        Step($"{config.DisplayName} {config.Version} is ready to test");
        Note($"Files  {candidate.Content}");
        Note($"Zip    {candidate.Zip}");
        Console.WriteLine();
        Console.WriteLine($"To test it, copy that {mod.Name} folder into {m_Paths.Mods} with the game closed.");
        Console.WriteLine("Then upload exactly this build with: cimworks release publish");
        return 0;
    }

    static void CheckRepo(ModProject mod, List<string> warnings)
    {
        if (mod.Repo is not { } repo)
            return;
        string[] changes = repo.Changes(exceptPath: mod.ConfigPath);
        if (changes.Length > 0)
            warnings.Add($"{changes.Length} file(s) have changes that aren't committed: {string.Join(", ", changes.Take(5))}{(changes.Length > 5 ? ", ..." : "")}");
        if (repo.Unpushed is > 0 and int unpushed)
            warnings.Add($"{unpushed} commit(s) aren't pushed yet.");
    }

    void CheckNotReleased(ModProject mod, List<string> problems)
    {
        string version = mod.Config.Version;
        string next = "Start the next one with: cimworks release version <x.y.z>";
        if (Candidate.Find(OutRoot(mod), mod.Name, version) is { Uploaded: { } when })
            problems.Add($"{version} was already uploaded on {when.LocalDateTime:yyyy-MM-dd}. {next}");
        else if (mod.Repo is { } repo && repo.TagExists(repo.TagPrefix(mod.Name) + version))
            problems.Add($"{version} is already tagged in Git. {next}");
        // Losing the ID would create a second page for the same mod.
        if (mod.Config.ModId == null && Candidate.UploadedOnes(OutRoot(mod), mod.Name).FirstOrDefault() is { } earlier)
            problems.Add($"ModId is empty, but {earlier.Version} was uploaded as {earlier.UploadedAs}. Put that in ModId, or this would become a second page.");
    }

    Candidate BuildCandidate(ModProject mod, string source)
    {
        var warnings = new List<string>();
        var problems = new List<string>();
        Candidate candidate = Candidate.Start(OutRoot(mod), mod.Name, mod.Config.Version);

        if (!m_SkipTests)
            foreach (string tests in mod.TestProjects())
            {
                Step($"Testing {Path.GetFileNameWithoutExtension(tests)}");
                RunResult result = Tool.Run("dotnet", new[] { "test", tests, "--nologo", "-v", "q" }, Path.GetDirectoryName(tests)!, log: candidate.BuildLog);
                if (result.ExitCode != 0)
                    throw new ReleaseException($"The tests failed:\n{Tail(result.Output)}\nFull log: {candidate.BuildLog}");
                Note(result.Output.Split('\n').LastOrDefault(l => l.Contains("Passed!"))?.Trim() ?? "passed");
            }

        Step("Building (Release)");
        // The toolchain deploys to $(LocalModsPath)\<mod>. Pointing it here leaves the game's Mods folder alone.
        var args = new List<string> { "build", mod.File, "-c", "Release", "-nologo", $"-p:LocalModsPath={Escape(candidate.ModsFolder)}", $"-p:UserDataPath={Escape(candidate.Folder)}" };
        if (!mod.HidesLocalPaths)
            args.Add($"-p:PathMap={Escape(mod.SourceRoot.TrimEnd('\\', '/').Replace(",", ",,").Replace("=", "=="))}=/_"); // the compiler's own escapes
        // The toolchain's UI template builds into %CSII_USERDATAPATH%\Mods\<id>.
        var environment = new Dictionary<string, string> { ["CSII_USERDATAPATH"] = candidate.Folder };
        RunResult build = Tool.Run("dotnet", args, mod.Folder, environment, candidate.BuildLog);
        if (build.ExitCode != 0)
            throw new ReleaseException($"The build failed:\n{Tail(build.Output)}\nFull log: {candidate.BuildLog}");
        if (!Directory.Exists(candidate.Content))
            throw new ReleaseException($"The build finished but put nothing in {candidate.Content}. "
                + "The project has to deploy through the toolchain's Mod.targets, or copy to $(LocalModsPath).");

        if (mod.UiFolder() is { } ui && !File.Exists(Path.Combine(candidate.Content, $"{mod.Name}.mjs")))
        {
            Step("Building the UI");
            if (!Directory.Exists(Path.Combine(ui, "node_modules")))
                throw new ReleaseException($"The UI's packages aren't installed. Run npm ci in {ui} first.");
            RunResult npm = Tool.Npm(new[] { "run", "build" }, ui, environment, candidate.BuildLog);
            if (npm.ExitCode != 0)
                throw new ReleaseException($"The UI build failed:\n{Tail(npm.Output)}\nFull log: {candidate.BuildLog}");
            if (!File.Exists(Path.Combine(candidate.Content, $"{mod.Name}.mjs")))
                throw new ReleaseException($"The UI build made no {mod.Name}.mjs in {candidate.Content}. "
                    + "It has to write to %CSII_USERDATAPATH%\\Mods\\<id>, as the toolchain's UI template does.");
        }
        foreach (string other in Directory.GetDirectories(candidate.ModsFolder).Where(d => Path.GetFileName(d) != mod.Name))
            warnings.Add($"The build also made {Path.GetFileName(other)}, which isn't part of {mod.Name} and won't be uploaded.");

        Step("Checking the files");
        var localPaths = new[] { Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), mod.SourceRoot, candidate.Folder };
        if (candidate.MoveSymbolsOut() is > 0 and int symbols)
            Note($"Kept {symbols} .pdb file(s) out, in {candidate.Symbols}");
        if (candidate.HidePathsInNativeLibraries(localPaths) is > 0 and int cleaned)
            Note($"Removed this computer's folder paths from {cleaned} Burst librar{(cleaned == 1 ? "y" : "ies")}");
        candidate.Check(localPaths, mod.ManagedPath, m_AllowLocalPaths, problems, warnings);
        foreach (string file in candidate.Files())
            Note($"{file,-44} {new FileInfo(Path.Combine(candidate.Content, file)).Length,12:N0} bytes");
        Report(problems, warnings);
        candidate.Finish(source, mod.Repo?.Head);
        return candidate;

        // MSBuild reads ; and , as the start of another property.
        static string Escape(string value) => value.Replace("%", "%25").Replace(";", "%3B").Replace(",", "%2C");
    }

    static string Tail(string output)
    {
        string[] lines = output.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).ToArray();
        // "The command exited with code 1" says nothing; the reason is in the lines the command printed before it.
        int command = Array.FindIndex(lines, l => l.Contains("error MSB3073"));
        if (command > 0)
            return string.Join("\n", lines.Take(command + 1).TakeLast(8).Select(l => "  " + l.Trim()));
        string[] errors = lines.Where(l => l.Contains(": error ") || l.Contains("ERROR in")).Select(l => l.Trim()).Distinct().ToArray();
        return string.Join("\n", (errors.Length > 0 ? errors.Take(15) : lines.TakeLast(15)).Select(l => "  " + l));
    }

    // ------------------------------------------------------------------------------------------------ publish

    int Publish()
    {
        if (m_Ask == null && !m_DryRun)
            throw new ReleaseException("Uploading needs you to confirm at a prompt, and there's nobody to ask here. "
                + "Run it in a terminal window, or add --dry-run to see what would happen.");

        ModProject mod = ModProject.Open(m_Where);
        PublishConfig config = mod.Config;
        bool isNew = config.ModId == null;
        Step($"Checking {config.DisplayName} {config.Version}");
        var problems = new List<string>();
        var warnings = new List<string>();
        config.Check(mod.Folder, m_Paths.GameVersion(), problems, warnings);
        config.CheckChangeLog(problems);
        CheckNotReleased(mod, problems);
        CheckRepo(mod, warnings);
        if (!File.Exists(mod.Publisher))
            problems.Add($"The game's ModPublisher isn't at '{mod.Publisher}'. Update the toolchain in the game: Options > Modding.");
        // It signs in with the game's login, from files the running game also uses.
        if (m_Paths.GameIsRunning())
            problems.Add("The game is running. Close it first.");
        if (m_DryRun)
        {
            warnings.AddRange(problems.Select(p => $"this would stop a real upload: {p}"));
            problems.Clear();
        }
        Report(problems, warnings);

        string source = mod.SourceStamp();
        Candidate? candidate = Candidate.Find(OutRoot(mod), mod.Name, config.Version);
        bool tested = candidate != null && candidate.IsCurrent(source);
        if (tested)
            Note($"Using the build from {candidate!.Folder}; the source hasn't changed since.");
        else
            candidate = BuildCandidate(mod, source);

        string listing = config.CopyListing(mod.Folder, candidate!.Listing);
        string[] command = { isNew ? "Publish" : "NewVersion", listing, "-c", candidate.Content, "-v" };

        Step(isNew ? "Upload a NEW mod to Paradox Mods" : "Upload a new version to Paradox Mods");
        Note($"Mod         {config.DisplayName}{(isNew ? " (not on Paradox Mods yet, as ModId is empty)" : $", page {config.ModId}")}");
        Note($"Version     {config.Version}, for game version {config.Get("GameVersion")}");
        Note($"Change log  {(config.ChangeLog.Length > 0 ? config.ChangeLog.Replace("\n", "\n               ") : "(none)")}");
        Note($"Files       {string.Join(", ", candidate.Files())}");
        Note($"Zip SHA-256 {Candidate.Sha256(candidate.Zip)}");
        Note("Account     the Paradox account you last used in the game");
        if (!tested)
            Note("This build was made just now, so it hasn't been tested in the game.");

        if (m_DryRun)
        {
            Console.WriteLine();
            Console.WriteLine("Dry run: nothing was uploaded. The upload would run:");
            Console.WriteLine($"  \"{mod.Publisher}\" {string.Join(" ", command.Select(c => c.Contains(' ') ? $"\"{c}\"" : c))}");
            return 0;
        }

        Console.WriteLine();
        string expected = isNew ? $"new {config.Version}" : config.Version;
        string? answer = m_Ask!(isNew
            ? $"This creates a new page on Paradox Mods. Type \"{expected}\" to upload; anything else stops: "
            : $"Type {expected} to upload; anything else stops: ");
        if (answer?.Trim() != expected)
        {
            Console.WriteLine("Not uploaded. The build stays where it is; run this again when you're ready.");
            return 1;
        }
        if (!candidate.IsIntact())
            throw new ReleaseException($"The files in {candidate.Content} changed while waiting. Nothing was uploaded. Run it again.");

        Step("Uploading");
        RunResult result = Tool.Run(mod.Publisher, command, candidate.Listing, log: candidate.UploadLog, echo: true);
        // What the publisher prints once Paradox Mods has accepted the upload.
        Match created = Regex.Match(result.Output, @"Mod published with Id=(\d+)");
        bool accepted = isNew ? created.Success : result.Output.Contains("New mod version published", StringComparison.Ordinal);
        if (!accepted)
            throw new ReleaseException(result.ExitCode != 0
                ? $"The upload failed, for the reason above. Log: {candidate.UploadLog}"
                : $"The publisher stopped without saying the upload worked. Look at the mod's page before trying again. Log: {candidate.UploadLog}");

        string id = isNew ? created.Groups[1].Value : config.ModId!;
        candidate.MarkUploaded(id); // first, so a later problem can't lead to a second upload
        Step($"{config.DisplayName} {config.Version} is uploaded");
        Note($"Page  https://mods.paradoxplaza.com/mods/{id}/Windows");
        Note($"Log   {candidate.UploadLog}");
        if (isNew)
        {
            mod.ReloadConfig();
            mod.Config.Set("ModId", id);
            mod.Config.Save();
            Note($"Saved the new ModId {id} in {mod.ConfigPath}. Keep it: updates need it.");
        }
        OfferTag(mod);
        return 0;
    }

    /// <summary>After an upload, marks the commit it came from. Local only; pushing stays a command for the user.</summary>
    void OfferTag(ModProject mod)
    {
        if (mod.Repo is not { Head: not null } repo)
            return;
        string version = mod.Config.Version;
        string tag = repo.TagPrefix(mod.Name) + version;
        if (repo.TagExists(tag))
            return;
        Console.WriteLine();
        if (repo.Changes(exceptPath: mod.ConfigPath).Length > 0)
        {
            Console.WriteLine($"Not offering to tag {tag}: some files have changes that aren't committed, so no commit matches this release.");
            return;
        }
        string what = repo.HasChanges(mod.ConfigPath) ? $"Commit {Path.GetFileName(mod.ConfigPath)} and tag it {tag}" : $"Tag this commit {tag}";
        if (m_Ask!($"{what} in Git? Nothing is pushed. [y/N] ")?.Trim().ToLowerInvariant() is not ("y" or "yes"))
            return;
        try
        {
            repo.CommitAndTag(mod.ConfigPath, tag, mod.Config.DisplayName, version);
            Console.WriteLine($"Tagged. To share it: git push --follow-tags");
        }
        catch (ReleaseException e)
        {
            // The release itself is done, so this isn't a failure.
            Console.WriteLine($"Couldn't tag it: {e.Message}");
        }
    }
}
