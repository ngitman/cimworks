// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Cimworks.Release;

/// <summary>
/// A mod's PublishConfiguration.xml: what its Paradox Mods page says. Read the way the game's ModPublisher reads it
/// (the Value attribute, else the element's text), and edited in place so comments and layout stay as they are.
/// </summary>
sealed class PublishConfig
{
    string m_Text;
    XElement m_Root;

    PublishConfig(string path, string text)
    {
        Path = path;
        m_Text = text;
        m_Root = Parse(path, text);
    }

    public string Path { get; }

    public static PublishConfig Read(string path) => new(path, File.ReadAllText(path));

    static XElement Parse(string path, string text)
    {
        try
        {
            return XDocument.Parse(text).Root!;
        }
        catch (System.Xml.XmlException e)
        {
            throw new ReleaseException($"{System.IO.Path.GetFileName(path)} isn't valid XML: {e.Message}");
        }
    }

    static string ValueOf(XElement element) => ((string?)element.Attribute("Value") ?? element.Value).Trim();

    public string Get(string element) => m_Root.Elements(element).Select(ValueOf).LastOrDefault() ?? "";

    public string[] GetAll(string element) => m_Root.Elements(element).Select(ValueOf).Where(v => v.Length > 0).ToArray();

    public string DisplayName => Get("DisplayName");
    public string Version => Get("ModVersion");
    public string ChangeLog => Get("ChangeLog");

    /// <summary>The listing's ID, or null for a mod that was never published.</summary>
    public string? ModId => Get("ModId") is { Length: > 0 } id && id != "0" ? id : null;

    public bool ChangeLogIsDraft => ChangeLog.StartsWith("DRAFT", StringComparison.OrdinalIgnoreCase);

    /// <summary>The element as written, so a multi-line change log stays multi-line.</summary>
    public bool IsMultiLine(string element) => m_Root.Elements(element).LastOrDefault() is { } e && e.Attribute("Value") == null && !e.IsEmpty;

    public void Set(string element, string value)
    {
        // Blank out comments first: the toolchain's template has commented-out examples of the same elements.
        string visible = Regex.Replace(m_Text, "<!--.*?-->", m => new string(' ', m.Length), RegexOptions.Singleline);
        string name = Regex.Escape(element);
        string attribute = value.Replace("&", "&amp;").Replace("<", "&lt;").Replace("\"", "&quot;").Replace("\r", "").Replace("\n", "&#10;");

        if (Last(visible, $@"<{name}\b[^>]*?\bValue\s*=\s*(""[^""]*""|'[^']*')") is { } quoted)
            Replace(quoted.Groups[1], $"\"{attribute}\"");
        else if (Last(visible, $@"<{name}\s*>(.*?)</{name}\s*>") is { } body)
            Replace(body.Groups[1], value.Contains('\n') ? $"\n{Text(value)}\n\t" : Text(value));
        else if (Last(visible, $@"<{name}\s*/>") is { } empty)
            Replace(empty.Groups[0], $"<{element} Value=\"{attribute}\" />");
        else if (Last(visible, "()</Publish>") is { } end)
            Replace(end.Groups[1], $"\t<{element} Value=\"{attribute}\" />\n");
        else
            throw new ReleaseException($"Couldn't set {element} in {Path}.");
        m_Root = Parse(Path, m_Text);

        static string Text(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;");
        static Match? Last(string text, string pattern) => Regex.Matches(text, pattern, RegexOptions.Singleline).LastOrDefault();
        void Replace(Group at, string with) => m_Text = m_Text[..at.Index] + with + m_Text[(at.Index + at.Length)..];
    }

    public void SaveAs(string path)
    {
        bool bom = File.Exists(Path) && File.ReadAllBytes(Path).AsSpan().StartsWith(Encoding.UTF8.Preamble);
        File.WriteAllText(path, m_Text, new UTF8Encoding(bom));
    }

    public void Save() => SaveAs(Path);

    /// <summary>
    /// Copies the listing into a folder of its own: the configuration with its images next to it. Uploading from there
    /// means the upload can't pick up a file that changes or goes missing in the meantime.
    /// </summary>
    public string CopyListing(string projectDirectory, string folder)
    {
        Directory.CreateDirectory(folder);
        foreach (string old in Directory.GetFiles(folder))
            File.Delete(old);
        var copy = new PublishConfig(Path, m_Text);
        // Last first, so each edit leaves the positions of those before it alone.
        var images = new List<(int Index, int Length, string With)>();
        string visible = Regex.Replace(m_Text, "<!--.*?-->", m => new string(' ', m.Length), RegexOptions.Singleline);
        foreach (Match m in Regex.Matches(visible, @"<(Thumbnail|Screenshot)\b[^>]*?\bValue\s*=\s*[""']([^""']+)[""']"))
        {
            string source = System.IO.Path.GetFullPath(System.Net.WebUtility.HtmlDecode(m.Groups[2].Value), projectDirectory);
            string name = m.Groups[1].Value + (m.Groups[1].Value == "Screenshot" ? $"-{images.Count + 1}" : "") + System.IO.Path.GetExtension(source);
            File.Copy(source, System.IO.Path.Combine(folder, name), overwrite: true);
            images.Add((m.Groups[2].Index, m.Groups[2].Length, name));
        }
        foreach ((int index, int length, string with) in images.OrderByDescending(i => i.Index))
            copy.m_Text = copy.m_Text[..index] + with + copy.m_Text[(index + length)..];
        string target = System.IO.Path.Combine(folder, "PublishConfiguration.xml");
        copy.SaveAs(target);
        return target;
    }

    /// <param name="problems">What would stop the upload, or put something wrong on the page.</param>
    /// <param name="warnings">Worth a look, but it may be intended.</param>
    public void Check(string projectDirectory, string? gameVersion, List<string> problems, List<string> warnings)
    {
        foreach (string required in new[] { "DisplayName", "ShortDescription", "LongDescription", "Thumbnail", "ModVersion", "GameVersion" })
            if (Get(required).Length == 0)
                problems.Add($"{required} is empty.");
        if (Get("ShortDescription") is "This is a short description" or "_SHORTDESCRIPTION_")
            problems.Add("ShortDescription is still the template's placeholder.");
        if (Get("LongDescription") is "This is a long description" or "_LONGDESCRIPTION_")
            problems.Add("LongDescription is still the template's placeholder.");
        if (ModId is { } id && !id.All(char.IsAsciiDigit))
            problems.Add($"ModId '{id}' isn't a number.");
        if (Version.Length > 0 && !Regex.IsMatch(Version, @"^[\w.+\-]+$"))
            problems.Add($"ModVersion '{Version}' has characters that don't belong in a version.");
        if (Get("Disclosure").Length > 1000)
            problems.Add($"Disclosure is {Get("Disclosure").Length} characters long; Paradox Mods allows 1000.");

        // The publisher swaps a missing thumbnail for a stock picture without a word.
        if (Get("Thumbnail") is { Length: > 0 } thumbnail && !File.Exists(System.IO.Path.GetFullPath(thumbnail, projectDirectory)))
            problems.Add($"The thumbnail {thumbnail} doesn't exist. It would be published with a stock picture instead.");
        foreach (string screenshot in GetAll("Screenshot").Where(s => !File.Exists(System.IO.Path.GetFullPath(s, projectDirectory))))
            problems.Add($"The screenshot {screenshot} doesn't exist.");

        if (gameVersion != null && Get("GameVersion") is { Length: > 0 } wanted && !Covers(wanted, gameVersion))
            warnings.Add($"GameVersion is {wanted}, but your game is {gameVersion}.");
    }

    /// <summary>True if a pattern such as "1.7.*" covers a version such as "1.7.0f1".</summary>
    internal static bool Covers(string pattern, string version) =>
        Regex.IsMatch(version, "^" + Regex.Escape(pattern).Replace(@"\*", ".*") + @"([a-z]\d*)?$", RegexOptions.IgnoreCase);

    public void CheckChangeLog(List<string> problems)
    {
        if (ChangeLogIsDraft)
            problems.Add("ChangeLog is still the draft. Rewrite it for players and delete \"DRAFT: \".");
        else if (ChangeLog.Length == 0 && ModId != null)
            problems.Add("ChangeLog is empty. Say what's new in this version.");
    }
}
