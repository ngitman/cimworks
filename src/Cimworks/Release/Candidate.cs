// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Cimworks.Release;

/// <summary>
/// A finished build of one version, in a folder of its own: the files players get, the symbols kept out of them, a zip,
/// and a record of what it was built from. What gets uploaded is this folder, not a new build.
/// </summary>
sealed class Candidate
{
    sealed class Record
    {
        public string Mod { get; set; } = "";
        public string Version { get; set; } = "";
        public string? Source { get; set; }
        public string? Commit { get; set; }
        public DateTimeOffset? Built { get; set; }
        public DateTimeOffset? Uploaded { get; set; }
        public string? ModId { get; set; }
    }

    const string kRecord = "cimworks-release.json";
    static readonly JsonSerializerOptions s_Json = new() { WriteIndented = true };

    readonly Record m_Record;

    Candidate(string folder, Record record)
    {
        Folder = folder;
        m_Record = record;
    }

    public string Folder { get; }
    public string Mod => m_Record.Mod;
    public string Version => m_Record.Version;
    public string? Commit => m_Record.Commit;
    public DateTimeOffset? Uploaded => m_Record.Uploaded;
    public string? UploadedAs => m_Record.Uploaded == null ? null : m_Record.ModId;
    public string ModsFolder => Path.Combine(Folder, "Mods");
    /// <summary>What players get.</summary>
    public string Content => Path.Combine(ModsFolder, Mod);
    public string Listing => Path.Combine(Folder, "listing");
    public string Symbols => Path.Combine(Folder, "symbols");
    public string BuildLog => Path.Combine(Folder, "build.log");
    public string UploadLog => Path.Combine(Folder, "upload.log");
    public string Zip => Path.Combine(Folder, $"{Mod}-{Version}.zip");
    string Sums => Path.Combine(Folder, "SHA256SUMS");

    static string FolderFor(string outRoot, string mod, string version) => Path.Combine(outRoot, $"{mod}-{version}");

    public static Candidate? Find(string outRoot, string mod, string version) => Load(FolderFor(outRoot, mod, version));

    static Candidate? Load(string folder)
    {
        string file = Path.Combine(folder, kRecord);
        if (!File.Exists(file))
            return null;
        try
        {
            return JsonSerializer.Deserialize<Record>(File.ReadAllText(file)) is { } record ? new Candidate(folder, record) : null;
        }
        catch (JsonException)
        {
            throw new ReleaseException($"{file} is damaged. Delete or move {folder}, then run again.");
        }
    }

    /// <summary>Every earlier build of this mod that was uploaded.</summary>
    public static IEnumerable<Candidate> UploadedOnes(string outRoot, string mod) =>
        !Directory.Exists(outRoot) ? Enumerable.Empty<Candidate>()
            : Directory.EnumerateDirectories(outRoot, $"{mod}-*").Select(Load).OfType<Candidate>().Where(c => c.Mod == mod && c.Uploaded != null);

    /// <summary>An empty folder to build into. Replaces an earlier build of the same version, unless it was uploaded.</summary>
    public static Candidate Start(string outRoot, string mod, string version)
    {
        string folder = FolderFor(outRoot, mod, version);
        if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
        {
            Candidate old = Load(folder) ?? throw new ReleaseException($"{folder} exists but cimworks didn't make it. Move it, or choose another folder with --out.");
            if (old.Uploaded != null)
                throw new ReleaseException($"{version} was already uploaded; {folder} is its record.");
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new ReleaseException($"Couldn't replace the earlier build in {folder}: {e.Message}");
            }
        }
        var candidate = new Candidate(folder, new Record { Mod = mod, Version = version });
        Directory.CreateDirectory(candidate.ModsFolder);
        File.WriteAllText(Path.Combine(folder, ".gitignore"), "# Made by cimworks release; nothing here belongs in the repository.\n*\n");
        candidate.Save();
        return candidate;
    }

    void Save() => File.WriteAllText(Path.Combine(Folder, kRecord), JsonSerializer.Serialize(m_Record, s_Json));

    /// <summary>Symbols hold paths from this computer, and players don't need them.</summary>
    public int MoveSymbolsOut()
    {
        string[] symbols = Directory.GetFiles(Content, "*.pdb", SearchOption.AllDirectories);
        foreach (string file in symbols)
        {
            string target = Path.Combine(Symbols, Path.GetRelativePath(Content, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Move(file, target, overwrite: true);
        }
        return symbols.Length;
    }

    public string[] Files() => Directory.GetFiles(Content, "*", SearchOption.AllDirectories)
        .Select(f => Path.GetRelativePath(Content, f).Replace('\\', '/')).OrderBy(f => f, StringComparer.Ordinal).ToArray();

    /// <summary>
    /// Burst writes the build folder's path into the native libraries. Nothing reads it, so overwrite it with the same
    /// number of other characters, which leaves everything else in the file where it was.
    /// </summary>
    public int HidePathsInNativeLibraries(IEnumerable<string> localPaths)
    {
        int changed = 0;
        foreach (string suffix in new[] { "_win_x86_64.dll", "_mac_x86_64.bundle", "_linux_x86_64.so" })
        {
            string file = Path.Combine(Content, Mod + suffix);
            if (!File.Exists(file))
                continue;
            byte[] bytes = File.ReadAllBytes(file);
            bool found = false;
            foreach ((_, byte[] needle, bool wide) in Needles(localPaths))
            {
                for (int at; (at = IndexOf(bytes, needle)) >= 0; found = true)
                    for (int i = 0; i < needle.Length; i++)
                        bytes[at + i] = wide && i % 2 == 1 ? (byte)0 : (byte)'_';
            }
            if (!found)
                continue;
            File.WriteAllBytes(file, bytes);
            changed++;
        }
        return changed;
    }

    static int IndexOf(byte[] bytes, byte[] needle)
    {
        // Paths can differ in case: "C:\Users" and "c:\users" are the same folder.
        for (int i = 0; i + needle.Length <= bytes.Length; i++)
        {
            int j = 0;
            while (j < needle.Length && Lower(bytes[i + j]) == Lower(needle[j]))
                j++;
            if (j == needle.Length)
                return i;
        }
        return -1;

        static byte Lower(byte b) => b is >= (byte)'A' and <= (byte)'Z' ? (byte)(b + 32) : b;
    }

    /// <summary>Each path as it could appear in a file: with \, \\ or / between folders, as UTF-8 or UTF-16.</summary>
    static IEnumerable<(string Path, byte[] Bytes, bool Wide)> Needles(IEnumerable<string> paths) =>
        from path in paths
        let trimmed = path.TrimEnd('\\', '/')
        where trimmed.Length > 3
        orderby trimmed.Length descending // so the user's folder doesn't hide a longer path that starts with it
        from form in new[] { trimmed, trimmed.Replace(@"\", @"\\"), trimmed.Replace('\\', '/') }.Distinct()
        from wide in new[] { false, true }
        select (trimmed, (wide ? Encoding.Unicode : Encoding.UTF8).GetBytes(form), wide);

    /// <summary>Looks at what would go to players.</summary>
    public void Check(IEnumerable<string> localPaths, string managedPath, bool allowLocalPaths, List<string> problems, List<string> warnings)
    {
        string[] files = Files();
        if (!files.Contains($"{Mod}.dll"))
            problems.Add($"The build has no {Mod}.dll.");
        foreach (string file in files)
        {
            string name = Path.GetFileName(file);
            if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && name != $"{Mod}.dll" && File.Exists(Path.Combine(managedPath, name)))
                problems.Add($"{name} is one of the game's own files. Add <Private>false</Private> to its reference so it isn't copied.");
            if (Path.GetExtension(name).ToLowerInvariant() is ".log" or ".cs" or ".ts" or ".tsx" or ".user" or ".suo" or ".env" or ".key" or ".pem" or ".pfx")
                warnings.Add($"{file} would be uploaded too.");
        }

        var needles = Needles(localPaths).ToList();
        var leaks = files.Where(f =>
        {
            byte[] bytes = File.ReadAllBytes(Path.Combine(Content, f));
            return needles.Any(n => IndexOf(bytes, n.Bytes) >= 0);
        }).ToList();
        if (leaks.Count > 0)
            (allowLocalPaths ? warnings : problems).Add($"{string.Join(", ", leaks)} contain{(leaks.Count == 1 ? "s" : "")} a folder path from this computer, "
                + "which can give away your Windows user name." + (allowLocalPaths ? "" : " Use --allow-local-paths to accept that."));
    }

    public void Finish(string source, string? commit)
    {
        File.WriteAllText(Sums, string.Concat(Files().Select(f => $"{Sha256(Path.Combine(Content, f))} *Mods/{Mod}/{f}\n")));
        WriteZip();
        m_Record.Source = source;
        m_Record.Commit = commit;
        m_Record.Built = DateTimeOffset.Now;
        Save();
    }

    /// <summary>Unpacks to one folder named after the mod. The same files always give the same zip.</summary>
    void WriteZip()
    {
        using FileStream stream = File.Create(Zip);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (string file in Files())
        {
            ZipArchiveEntry entry = archive.CreateEntry($"{Mod}/{file}", CompressionLevel.Optimal);
            entry.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
            using Stream to = entry.Open();
            using FileStream from = File.OpenRead(Path.Combine(Content, file));
            from.CopyTo(to);
        }
    }

    /// <summary>True if this is a finished build of exactly this source.</summary>
    public bool IsCurrent(string source) => m_Record.Built != null && m_Record.Source == source && IsIntact();

    /// <summary>True if the files are still the ones that were built: none changed, missing or added.</summary>
    public bool IsIntact()
    {
        if (!File.Exists(Sums) || !Directory.Exists(Content))
            return false;
        string[] now = Files().Select(f => $"{Sha256(Path.Combine(Content, f))} *Mods/{Mod}/{f}").ToArray();
        return now.SequenceEqual(File.ReadAllLines(Sums));
    }

    public void MarkUploaded(string modId)
    {
        m_Record.Uploaded = DateTimeOffset.Now;
        m_Record.ModId = modId;
        Save();
    }

    public static string Sha256(string file)
    {
        using FileStream stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
