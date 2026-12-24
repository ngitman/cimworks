// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;
using Cimworks.Release;

namespace Cimworks.Dev;

/// <summary>
/// Builds a save by calling the C# compiler the way MSBuild did in the last whole build. MSBuild takes most of its time to find
/// out that only the code changed, and here a look at the dates of all files is enough for that. Any other change needs a whole
/// build, and so does a project whose build does more than compile.
/// </summary>
sealed class QuickBuild(ModProject project, SourceWatch watch)
{
    /// <summary>MSBuild and the compiler look for these in every folder above the code.</summary>
    static readonly string[] s_Settings =
    {
        "Directory.Build.props", "Directory.Build.targets", "Directory.Build.rsp", "Directory.Packages.props",
        "nuget.config", "global.json", ".editorconfig", ".globalconfig",
    };

    static readonly Regex s_Output = new("^(/(?:out|pdb|doc):)\"?(.*?)\"?$");
    static readonly Regex s_Reference = new("^(/reference:(?:\\w+=)?)\"?(.*?)\"?$");

    /// <summary>How a project was compiled, from the note that Cimworks.Hot.targets left.</summary>
    sealed class Compile
    {
        public readonly string Project, Compiler, Dll;
        /// <summary>Reads are the other files: references, resources, analyzers.</summary>
        public readonly string[] Sources, Reads, Arguments;
        /// <summary>The compile server that every build uses, unless someone turned it off.</summary>
        public readonly bool UsesServer;
        /// <summary>The dates of its sources when it was compiled last.</summary>
        public string Compiled = "";

        public Compile(string note)
        {
            ILookup<string, string> lines = File.ReadLines(note).Select(l => l.Split('=', 2)).Where(l => l.Length == 2).ToLookup(l => l[0], l => l[1]);
            (Project, Compiler, Dll) = (lines["project"].First(), lines["compiler"].First(), lines["dll"].First());
            (Sources, Reads, Arguments) = (lines["source"].ToArray(), lines["read"].ToArray(), lines["arg"].ToArray());
            UsesServer = !IsSame(lines["server"].First(), "false");
        }

        public string Name => Path.GetFileNameWithoutExtension(Dll);
        /// <summary>What other projects can see of it, and nothing else. MSBuild does the same for newer versions of .NET.</summary>
        public string Outside => Name + ".ref";
        public bool Makes(string file) => IsSame(Path.GetFileNameWithoutExtension(file), Name);
        public bool References(Compile other) => Arguments.Any(a => s_Reference.Match(a) is { Success: true } match && IsSame(match.Groups[2].Value, other.Dll));
    }

    /// <summary>The mod's project and those it references, which come first.</summary>
    readonly List<Compile> m_Compiles = new();
    /// <summary>The latest DLLs with their .pdb and .ref files. The game deletes a build when it has read it.</summary>
    Dictionary<string, byte[]> m_Files = new();
    HashSet<string> m_Code = new();
    string[] m_Other = Array.Empty<string>();
    DateTime m_Started;
    /// <summary>Null until <see cref="Check"/> has found that this makes the same DLLs.</summary>
    string? m_Setup;
    bool m_NeverSame;

    static bool IsSame(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
    static bool IsSame(byte[]? a, byte[]? b) => a != null && a.AsSpan().SequenceEqual(b);

    /// <summary>Remembers what a whole build into this folder did.</summary>
    public void Learn(string folder, DateTime started)
    {
        m_Setup = null;
        m_Compiles.Clear();
        m_Started = started;
        m_Files = Read(Directory.GetFiles(folder)).GetAwaiter().GetResult();
        // One that isn't in the folder is a library that the mod doesn't bring along itself, or a tool for the build.
        List<Compile> all = Directory.GetFiles(folder, "*.compile").Select(f => new Compile(f)).Where(c => m_Files.ContainsKey(Path.GetFileName(c.Dll))).ToList();
        void Add(Compile compile)
        {
            foreach (Compile other in all.Where(compile.References))
                Add(other);
            if (!m_Compiles.Contains(compile))
                m_Compiles.Add(compile);
        }
        if (all.Find(c => IsSame(c.Project, project.File)) is { } mod)
            Add(mod);

        // Code of other projects counts like any other file, and so does code from outside the projects' folders.
        var watched = watch.Files().ToHashSet(StringComparer.OrdinalIgnoreCase);
        m_Code = m_Compiles.SelectMany(c => c.Sources).Where(watched.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase);
        m_Other = all.SelectMany(c => c.Sources.Concat(c.Reads))
            .Concat(watched.Select(f => Path.GetDirectoryName(f)!).Distinct().SelectMany(Above).Distinct().SelectMany(d => s_Settings.Select(s => Path.Combine(d, s))))
            .Concat(ModProject.Walk(project.SourceRoot, depth: 4).Where(f => Path.GetExtension(f) is ".props" or ".targets"))
            .Where(f => !watched.Contains(f) && !m_Compiles.Any(c => IsSame(c.Dll, f)))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>All at once, because a virus scanner takes its time for the first look at a new file.</summary>
    static async Task<Dictionary<string, byte[]>> Read(IEnumerable<string> files) =>
        (await Task.WhenAll(files.Where(f => Path.GetExtension(f) is ".dll" or ".pdb" or ".ref").Select(f => Task.Run(() => (Name: Path.GetFileName(f), Content: File.ReadAllBytes(f))))))
        .ToDictionary(f => f.Name, f => f.Content, StringComparer.OrdinalIgnoreCase);

    static IEnumerable<string> Above(string folder)
    {
        for (string? d = folder; d != null; d = Path.GetDirectoryName(d))
            yield return d;
    }

    /// <summary>
    /// After a whole build: makes its DLLs once more with the compiler alone, and compares. So it is certain, not just likely, that
    /// the compiler alone does for this project.
    /// </summary>
    /// <returns>False, once, if it doesn't. The project may have build steps of its own that change the DLL.</returns>
    public bool Check(GameInbox inbox)
    {
        if (m_Setup != null || m_NeverSame || m_Compiles.Count == 0)
            return true;
        string folder = inbox.NewBuild();
        try
        {
            string setup = Setup();
            Dictionary<string, byte[]> whole = m_Files;
            if (Run(folder, all: true)?.ExitCode != 0)
                return true;
            // Saved since then, so the two may have read different code. The next build is a whole one and gets its own check.
            string root = project.SourceRoot;
            if (watch.Files().Concat(m_Other.Where(f => !ModProject.IsGenerated(Path.GetRelativePath(root, f)))).Any(f => File.GetLastWriteTimeUtc(f) >= m_Started))
                return true;
            m_NeverSame = whole.Any(f => !IsSame(f.Value, m_Files.GetValueOrDefault(f.Key)));
            m_Setup = m_NeverSame ? null : setup;
            return !m_NeverSame;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; } // the game is closing
        finally { GameInbox.Discard(folder); }
    }

    /// <summary>Everything that decides how the code is compiled: which files there are, and the dates of those that aren't code.</summary>
    string Setup() => string.Join('\n', watch.Files().Select(f => m_Code.Contains(f) ? f : Dated(f)).Concat(m_Other.AsParallel().AsOrdered().Select(Dated)));

    static string Dated(string file)
    {
        var info = new FileInfo(file);
        return info.Exists ? $"{file}|{info.Length}|{info.LastWriteTimeUtc.Ticks}" : file + "|";
    }

    /// <returns>Null if this needs a whole build.</returns>
    public RunResult? Build(string folder)
    {
        try { return m_Setup != null && Setup() == m_Setup ? Run(folder, all: false) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Puts all files into the folder. Compiles what changed, and what uses something that looks different now.</summary>
    /// <returns>Null if the compiler had a problem with anything but the code.</returns>
    RunResult? Run(string folder, bool all)
    {
        // The dates first, so that a save during the compile isn't missed.
        Dictionary<Compile, string> dates = m_Compiles.ToDictionary(c => c, c => string.Join('\n', c.Sources.Select(Dated)));
        List<Compile> changed = m_Compiles.Where(c => all || dates[c] != c.Compiled).ToList(), different = new();
        var files = new Dictionary<string, byte[]>(m_Files, StringComparer.OrdinalIgnoreCase);
        string[] rest = files.Keys.Where(f => !changed.Any(c => c.Makes(f))).Select(f => Path.Combine(folder, f)).ToArray();
        foreach (string file in rest)
            File.WriteAllBytes(file, files[Path.GetFileName(file)]);
        Task look = Read(rest); // so that a virus scanner is done with them when the compiler is
        try
        {
            foreach (Compile compile in m_Compiles)
            {
                if (!changed.Contains(compile))
                {
                    if (!different.Any(compile.References))
                        continue;
                    look.GetAwaiter().GetResult();
                    changed.Add(compile);
                }
                string arguments = Path.Combine(folder, compile.Name + ".rsp");
                File.WriteAllLines(arguments, Arguments(compile, folder));
                string[] call = { "exec", compile.Compiler, compile.UsesServer ? "/shared" : "", "/noconfig", "@" + arguments };
                RunResult result = Tool.Run("dotnet", call.Where(a => a.Length > 0), Path.GetDirectoryName(compile.Project)!);
                if (result.ExitCode != 0)
                    return Regex.IsMatch(result.Output, @"\(\d+,\d+\): error ") ? result : null;
                foreach ((string file, byte[] content) in Read(Directory.GetFiles(folder).Where(compile.Makes)).GetAwaiter().GetResult())
                    files[file] = content;
                if (!IsSame(files.GetValueOrDefault(compile.Outside), m_Files.GetValueOrDefault(compile.Outside)))
                    different.Add(compile);
            }
        }
        finally { look.GetAwaiter().GetResult(); }
        // Not before all of them worked, or else the next build would leave out those that did.
        changed.ForEach(c => c.Compiled = dates[c]);
        m_Files = files;
        return new RunResult(0, "", "");
    }

    /// <summary>MSBuild's arguments, but into this folder, and with the DLLs in there. The project's own folders stay as MSBuild left them.</summary>
    IEnumerable<string> Arguments(Compile compile, string folder)
    {
        // A DLL says where its .pdb file is. For the same DLL, that has to stay the place where MSBuild compiled it.
        if (PdbFolder(m_Files[compile.Name + ".dll"]) is { } place)
            yield return $"/pathmap:\"{folder}\"=\"{place.Replace("=", "==").Replace(",", ",,")}\"";
        if (m_Compiles.Any(c => c.References(compile)))
            yield return $"/refout:\"{Path.Combine(folder, compile.Outside)}\"";
        foreach (string argument in compile.Arguments)
        {
            Match output = s_Output.Match(argument), reference = s_Reference.Match(argument);
            if (output.Success)
                yield return $"{output.Groups[1]}\"{Path.Combine(folder, Path.GetFileName(output.Groups[2].Value))}\"";
            else if (reference.Success && m_Compiles.Any(c => IsSame(c.Dll, reference.Groups[2].Value)))
                yield return $"{reference.Groups[1]}\"{Path.Combine(folder, Path.GetFileName(reference.Groups[2].Value))}\"";
            else if (argument != "/noconfig" && !argument.StartsWith("/refout:", StringComparison.Ordinal))
                yield return argument.Contains('"') || !argument.Contains(' ') ? argument : $"\"{argument}\"";
        }
    }

    static string? PdbFolder(byte[] dll)
    {
        using var file = new PEReader(new MemoryStream(dll));
        return file.ReadDebugDirectory().Where(e => e.Type == DebugDirectoryEntryType.CodeView)
            .Select(e => Regex.Match(file.ReadCodeViewDebugDirectoryData(e).Path, @"^(.*)[\\/]")).FirstOrDefault(m => m.Success)?.Groups[1].Value;
    }
}
