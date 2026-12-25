// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace Cimworks.Release;

/// <summary>A mod's C# project, made with the game's modding toolchain, and where its pieces are.</summary>
sealed class ModProject
{
    /// <summary>Folders that tools fill. Library and Logs come from the toolchain's post processor.</summary>
    static readonly string[] s_Skip = { "bin", "obj", "node_modules", "dist", "Library", "Logs", ".git", ".vs", ".idea", ".claude" };

    /// <summary>True for a path (relative to the source) inside one of those folders.</summary>
    public static bool IsGenerated(string relativePath) =>
        relativePath.Split('/', '\\').SkipLast(1).Any(part => s_Skip.Contains(part, StringComparer.OrdinalIgnoreCase));

    ModProject(string file, IReadOnlyDictionary<string, string> properties)
    {
        File = file;
        m_Properties = properties;
        Config = PublishConfig.Read(ConfigPath);
        Repo = GitRepo.Find(Folder);
    }

    readonly IReadOnlyDictionary<string, string> m_Properties;

    public string File { get; }
    public string Folder => Path.GetDirectoryName(File)!;
    /// <summary>The main DLL's name without ".dll", which is also the mod's folder name.</summary>
    public string Name => m_Properties["TargetName"];
    public string ConfigPath => Path.GetFullPath(
        m_Properties["PublishConfigurationPath"] is { Length: > 0 } path ? path : @"Properties\PublishConfiguration.xml", Folder);
    public PublishConfig Config { get; private set; }
    public GitRepo? Repo { get; }

    /// <summary>The environment wins, as a way to point at another publisher; normally both say the same.</summary>
    public string Publisher => Environment.GetEnvironmentVariable("CSII_MODPUBLISHERPATH") is { Length: > 0 } path
        ? path : m_Properties["ModPublisherPath"];
    public string ManagedPath => m_Properties["ManagedPath"];
    public bool HidesLocalPaths => m_Properties["PathMap"].Length > 0 || m_Properties["DeterministicSourcePaths"] == "true";

    public void ReloadConfig() => Config = PublishConfig.Read(ConfigPath);

    /// <param name="where">A project file, a folder to look in, or null for the current folder.</param>
    public static ModProject Open(string? where)
    {
        string path = Path.GetFullPath(where ?? ".");
        if (!System.IO.File.Exists(path) && !Directory.Exists(path))
            throw new ReleaseException($"{path} doesn't exist.");
        string file = System.IO.File.Exists(path) ? path : FindIn(path);

        string[] names = { "TargetName", "PublishConfigurationPath", "ModTargetsFile", "ModPublisherPath", "ManagedPath", "PathMap", "DeterministicSourcePaths" };
        RunResult result = Tool.Run("dotnet",
            new[] { "msbuild", file, "-nologo", "-p:Configuration=Release" }.Concat(names.Select(n => $"-getProperty:{n}")),
            Path.GetDirectoryName(file)!);
        int json = result.Out.IndexOf('{');
        if (result.ExitCode != 0 || json < 0)
            throw new ReleaseException($"Couldn't read {Path.GetFileName(file)} (this needs the .NET 8 SDK or newer):\n{result.Output.Trim()}");
        using JsonDocument document = JsonDocument.Parse(result.Out[json..]);
        JsonElement values = document.RootElement.GetProperty("Properties");
        var properties = names.ToDictionary(n => n, n => values.TryGetProperty(n, out JsonElement v) ? v.GetString() ?? "" : "");
        if (properties["ModTargetsFile"].Length == 0)
            throw new ReleaseException($"{Path.GetFileName(file)} doesn't use the game's modding toolchain, or it isn't installed. "
                + "Install it in the game: Options > Modding.");

        string config = Path.GetFullPath(properties["PublishConfigurationPath"] is { Length: > 0 } p ? p : @"Properties\PublishConfiguration.xml",
            Path.GetDirectoryName(file)!);
        if (!System.IO.File.Exists(config))
            throw new ReleaseException($"No publish configuration at {config}. The toolchain's mod template has one to start from.");
        return new ModProject(file, properties);
    }

    static string FindIn(string folder)
    {
        List<string> found = Walk(folder, depth: 4)
            .Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            .Where(f => System.IO.File.Exists(Path.Combine(Path.GetDirectoryName(f)!, "Properties", "PublishConfiguration.xml"))
                || System.IO.File.ReadAllText(f).Contains("<PublishConfigurationPath>", StringComparison.Ordinal))
            .ToList();
        return found.Count switch
        {
            1 => found[0],
            0 => throw new ReleaseException($"No mod project in {folder}. Looked for a .csproj with Properties\\PublishConfiguration.xml."),
            _ => throw new ReleaseException("Several mods here. Name one:\n"
                + string.Join("\n", found.Select(f => "  " + Path.GetRelativePath(folder, f)))),
        };
    }

    /// <summary>The files in a folder, without those that tools make, and without folders that Windows doesn't let us see.</summary>
    public static IEnumerable<string> Walk(string folder, int depth)
    {
        foreach (string file in Directory.EnumerateFiles(folder, "*", s_Accessible))
            yield return file;
        if (depth == 0)
            yield break;
        foreach (string sub in Directory.EnumerateDirectories(folder, "*", s_Accessible).Where(d => !s_Skip.Contains(Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)))
            foreach (string file in Walk(sub, depth - 1))
                yield return file;
    }

    static readonly EnumerationOptions s_Accessible = new() { IgnoreInaccessible = true, AttributesToSkip = 0 };

    /// <summary>The folder that holds everything the mod is built from: the repository, or else what its projects share.</summary>
    public string SourceRoot => Repo?.Root ?? ProjectFolders().Aggregate((a, b) =>
    {
        while (!(b + Path.DirectorySeparatorChar).StartsWith(a + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            a = Path.GetDirectoryName(a) ?? throw new ReleaseException("The mod's projects are on different drives.");
        return a;
    });

    /// <summary>This project's folder and those of the projects it references, directly or not.</summary>
    public List<string> ProjectFolders()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>(new[] { File });
        while (queue.TryDequeue(out string? project))
        {
            if (!System.IO.File.Exists(project) || !seen.Add(project))
                continue;
            foreach (string reference in References(project))
                queue.Enqueue(reference);
        }
        return seen.Select(p => Path.GetDirectoryName(p)!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The projects that a project references itself.</summary>
    public static IEnumerable<string> References(string project) => XDocument.Load(project).Descendants()
        .Where(e => e.Name.LocalName == "ProjectReference")
        .Select(e => (string?)e.Attribute("Include"))
        .Where(include => include != null && !include.Contains("$("))
        .Select(include => Path.GetFullPath(include!, Path.GetDirectoryName(project)!));

    /// <summary>Test projects in the repository (or next to the mod), found by the package every one of them references.</summary>
    public List<string> TestProjects() => Walk(SourceRoot, depth: 4)
        .Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        .Where(f => System.IO.File.ReadAllText(f).Contains("\"Microsoft.NET.Test.Sdk\"", StringComparison.OrdinalIgnoreCase))
        .ToList();

    /// <summary>A UI project (the toolchain's template has a mod.json next to package.json), or null.</summary>
    public string? UiFolder() => Walk(SourceRoot, depth: 4)
        .Where(f => Path.GetFileName(f).Equals("mod.json", StringComparison.OrdinalIgnoreCase))
        .Select(f => Path.GetDirectoryName(f)!)
        .FirstOrDefault(d => System.IO.File.Exists(Path.Combine(d, "package.json")) && UiId(d) == Name);

    static string? UiId(string folder)
    {
        try
        {
            using JsonDocument mod = JsonDocument.Parse(System.IO.File.ReadAllText(Path.Combine(folder, "mod.json")));
            return mod.RootElement.TryGetProperty("id", out JsonElement id) ? id.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// One value for everything the build reads, so a build can tell whether it's still current. The listing isn't part
    /// of it: its text can change after a test without making the tested files any different.
    /// </summary>
    public string SourceStamp()
    {
        List<string> folders = ProjectFolders();
        string root = SourceRoot;
        bool tracked = Repo != null && folders.All(f => !Path.GetRelativePath(root, f).StartsWith("..", StringComparison.Ordinal));
        IEnumerable<string> files = (tracked ? Repo!.Files(folders) : folders.SelectMany(f => Walk(f, depth: 20)))
            .Concat(Directory.EnumerateFiles(root, "Directory.*.props")).Concat(Directory.EnumerateFiles(root, "Directory.*.targets"));
        var listing = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ConfigPath };
        foreach (string image in Config.GetAll("Thumbnail").Concat(Config.GetAll("Screenshot")))
            listing.Add(Path.GetFullPath(image, Folder));

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string file in files.Where(f => !listing.Contains(f) && !IsGenerated(Path.GetRelativePath(root, f))).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(f => f, StringComparer.Ordinal))
            hash.AppendData(Encoding.UTF8.GetBytes($"{Path.GetRelativePath(root, file)}\n{Candidate.Sha256(file)}\n"));
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }
}
