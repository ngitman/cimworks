// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System.Text;

namespace Cimworks.Release;

sealed record MergedChange(string Number, string Title);

/// <summary>
/// The Git repository a mod is in, if any. Everything here is optional: a mod without Git, or a computer without it,
/// releases the same way minus the notes, the change log draft and the tag. Never fetches or pushes.
/// </summary>
sealed class GitRepo
{
    GitRepo(string root) => Root = root;

    public string Root { get; }

    public static GitRepo? Find(string directory)
    {
        try
        {
            RunResult result = Tool.Run("git", new[] { "rev-parse", "--show-toplevel" }, directory);
            return result.ExitCode == 0 ? new GitRepo(Path.GetFullPath(result.Out.Trim())) : null;
        }
        catch (ReleaseException)
        {
            return null; // Git isn't installed
        }
    }

    RunResult Try(params string[] args) => Tool.Run("git", args, Root);

    string Git(params string[] args)
    {
        RunResult result = Try(args);
        return result.ExitCode == 0 ? result.Out : throw new ReleaseException($"git {args[0]} failed: {result.Output.Trim()}");
    }

    static string[] Lines(string output) => output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Null in a repository without a commit.</summary>
    public string? Head => Try("rev-parse", "HEAD") is { ExitCode: 0 } result ? result.Out.Trim() : null;

    string Relative(string path) => Path.GetRelativePath(Root, path).Replace('\\', '/');

    /// <summary>Changed and new files, with '/' separators, relative to the repository.</summary>
    public string[] Changes(string exceptPath)
    {
        string except = Relative(exceptPath);
        // -z: paths come unquoted, each ended by a NUL. A rename is followed by its old path, which has no status.
        string[] entries = Git("status", "--porcelain=v1", "-z", "--untracked-files=all").TrimEnd('\r', '\n').Split('\0');
        var changes = new List<string>();
        for (int i = 0; i < entries.Length; i++)
        {
            if (entries[i].Length < 4)
                continue;
            bool isNew = entries[i].StartsWith("??", StringComparison.Ordinal);
            if (!isNew || !ModProject.IsGenerated(entries[i][3..]))
                changes.Add(entries[i][3..]);
            if (entries[i][0] is 'R' or 'C')
                i++;
        }
        return changes.Where(c => !string.Equals(c, except, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    public bool HasChanges(string path) => Git("status", "--porcelain", "--", Relative(path)).Trim().Length > 0;

    /// <summary>Files Git knows or would add, in these folders.</summary>
    public IEnumerable<string> Files(IEnumerable<string> directories) =>
        Git(new[] { "ls-files", "-z", "--cached", "--others", "--exclude-standard", "--" }.Concat(directories.Select(Relative)).ToArray())
            .TrimEnd('\r', '\n').Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(f => Path.GetFullPath(f, Root)).Where(File.Exists).Distinct();

    /// <summary>How many commits aren't on the branch's remote, going by the last fetch. 0 without a remote branch.</summary>
    public int Unpushed => Try("rev-list", "--count", "@{upstream}..HEAD") is { ExitCode: 0 } r && int.TryParse(r.Out.Trim(), out int n) ? n : 0;

    /// <summary>"v1.2.0", or "MyMod-v1.2.0" in a repository with several mods.</summary>
    public string TagPrefix(string mod) =>
        Lines(Git("ls-files", "--", "*PublishConfiguration.xml")).Length > 1 ? $"{mod}-v" : "v";

    public bool TagExists(string tag) => Try("rev-parse", "-q", "--verify", $"refs/tags/{tag}").ExitCode == 0;

    /// <summary>What was merged since the last release: the newest tag, or else the last time ModVersion changed.</summary>
    public List<MergedChange> MergedSince(string tagPrefix, string configPath, out string since)
    {
        since = "the start of the history";
        var changes = new List<MergedChange>();
        if (Head == null)
            return changes;
        string? start = Lines(Git("tag", "--list", $"{tagPrefix}[0-9]*", "--merged", "HEAD", "--sort=-v:refname")).FirstOrDefault();
        if (start != null)
            since = $"tag {start}";
        else
        {
            start = Lines(Git("log", "-1", "--first-parent", "--diff-merges=first-parent", "-s", "--format=%H", "-G<ModVersion ", "--", Relative(configPath))).FirstOrDefault();
            if (start != null)
                since = $"the last ModVersion change ({start[..7]})";
        }

        string log = Git("log", start == null ? "HEAD" : $"{start}..HEAD", "--first-parent", "--reverse", "--format=%s%x1f%b%x1e");
        foreach (string entry in log.Split('\u001e', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] parts = entry.Split('\u001f');
            string subject = parts[0].Trim();
            var merge = System.Text.RegularExpressions.Regex.Match(subject, @"^Merge pull request #(\d+) from ");
            var squash = System.Text.RegularExpressions.Regex.Match(subject, @"^(.*?)\s*\(#(\d+)\)$");
            if (merge.Success)
                changes.Add(new MergedChange(merge.Groups[1].Value, Lines(parts.ElementAtOrDefault(1) ?? "").FirstOrDefault() ?? subject));
            else if (squash.Success)
                changes.Add(new MergedChange(squash.Groups[2].Value, squash.Groups[1].Value));
            else if (!subject.StartsWith("Merge branch ", StringComparison.Ordinal) && !subject.StartsWith("Merge remote-tracking ", StringComparison.Ordinal))
                changes.Add(new MergedChange("", subject));
        }
        return changes;
    }

    /// <summary>Commits the publish configuration if it changed, then tags. Both stay on this computer.</summary>
    public void CommitAndTag(string configPath, string tag, string mod, string version)
    {
        if (HasChanges(configPath))
        {
            Git("add", "--", Relative(configPath));
            Git("commit", "-q", "-m", $"Release {mod} {version}", "--", Relative(configPath));
        }
        Git("tag", "-a", tag, "-m", $"{mod} {version}");
    }
}
