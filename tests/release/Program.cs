// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

// Runs `cimworks release` on a throwaway mod, with a stand-in for the modding toolchain and for the game's ModPublisher.
// Nothing here can reach Paradox Mods: the stand-in only prints what the real one prints. Needs Windows, Git and the
// .NET SDK, but not the game:  dotnet run --project tests/release

using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Cimworks;
using Cimworks.Release;

string root = Path.Combine(Path.GetTempPath(), "cimworks-release-test-" + Guid.NewGuid().ToString("N")[..8]);
string repo = Path.Combine(root, "My Mods, v2"); // a space and a comma, which MSBuild and cmd are picky about
string mod = Path.Combine(repo, "ToyMod");
string config = Path.Combine(mod, "Properties", "PublishConfiguration.xml");
string userData = Path.Combine(root, "userdata");
string calls = Path.Combine(root, "publisher-calls.txt");
int failures = 0;

Directory.CreateDirectory(userData);
File.WriteAllText(Path.Combine(userData, "version"), "1.7.0f1 (1452.d68f) [1.1]");
Environment.SetEnvironmentVariable("CS2DEV_TEST_SANDBOX", "1"); // the real game may be running meanwhile
try
{
    WriteMod();
    UsePublisher("New mod version published", 0);
    Listing();
    Building();
    Publishing();
    WithoutGit();
}
finally
{
    foreach (string file in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
        File.SetAttributes(file, FileAttributes.Normal); // Git marks its objects read-only
    Directory.Delete(root, recursive: true);
}
Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;

// ----------------------------------------------------------------------------------------------------- the checks

void Listing()
{
    Console.WriteLine("== the listing");
    string original = File.ReadAllText(config);
    PublishConfig c = PublishConfig.Read(config);
    c.Set("ModVersion", "2.0");
    c.Set("ChangeLog", "a < b & \"c\"\nsecond line");
    c.Save();
    Check("an edit keeps comments, the byte order mark and the rest",
        File.ReadAllText(config).Contains("<!--<ChangeLog>old example</ChangeLog>-->") && File.ReadAllBytes(config)[0] == 0xEF
        && File.ReadAllText(config).Split('\n').Length == original.Split('\n').Length);
    c = PublishConfig.Read(config);
    Check("edited values read back exactly", c.Version == "2.0" && c.ChangeLog == "a < b & \"c\"\nsecond line");
    Check("game versions", PublishConfig.Covers("1.7.*", "1.7.0f1") && PublishConfig.Covers("1.7.0", "1.7.0f1") && !PublishConfig.Covers("1.0.*", "1.7.0f1") && !PublishConfig.Covers("1.1", "1.10"));
    File.WriteAllText(config, original, new UTF8Encoding(true));

    Edit("Properties/Thumbnail.png", "Properties/Missing.png");
    Expect(1, "stock picture", "a missing thumbnail stops the build", "release", mod);
    File.WriteAllText(config, original, new UTF8Encoding(true));
}

void Building()
{
    Console.WriteLine("== building");
    Expect(0, "is ready to test", "a mod builds from the repository's folder", "release", repo);
    string stage = Path.Combine(repo, "dist", "ToyMod-1.0.0");
    string content = Path.Combine(stage, "Mods", "ToyMod");
    Check("the game's Mods folder wasn't touched", !Directory.Exists(Path.Combine(userData, "Mods")));
    Check("symbols are kept apart", !File.Exists(Path.Combine(content, "ToyMod.pdb")) && File.Exists(Path.Combine(stage, "symbols", "ToyMod.pdb")));
    byte[] burst = File.ReadAllBytes(Path.Combine(content, "ToyMod_win_x86_64.dll"));
    Check("the Burst library's path is blanked, and its size kept",
        Encoding.UTF8.GetString(burst).TrimEnd() == "MZ" + new string('_', Encoding.UTF8.GetByteCount(repo)) + "END.");
    string[] zip;
    using (ZipArchive archive = ZipFile.OpenRead(Path.Combine(stage, "ToyMod-1.0.0.zip")))
        zip = archive.Entries.Select(e => e.FullName).ToArray();
    Check("the zip unpacks to one folder", zip.Length == 2 && zip.All(e => e.StartsWith("ToyMod/")));
    Check("Git doesn't see the build", Git("status", "--porcelain").Trim().Length == 0);

    File.WriteAllText(Path.Combine(mod, "Leak.cs"), $"class Leak {{ public const string Where = @\"{repo}\"; }}");
    Expect(1, "can give away your Windows user name", "a path from this computer stops the build", "release", mod);
    File.Delete(Path.Combine(mod, "Leak.cs"));
    File.WriteAllText(Path.Combine(mod, "Bad.cs"), "class Bad {");
    Expect(1, "error CS", "a build error is shown", "release", mod);
    File.Delete(Path.Combine(mod, "Bad.cs"));

    string mine = Path.Combine(root, "mine", "ToyMod-1.0.0");
    Directory.CreateDirectory(mine);
    File.WriteAllText(Path.Combine(mine, "precious.txt"), "");
    Expect(1, "cimworks didn't make it", "a folder cimworks didn't make isn't replaced", "release", mod, "--out", Path.Combine(root, "mine"));
    Check("and its file is still there", File.Exists(Path.Combine(mine, "precious.txt")));
}

void Publishing()
{
    Console.WriteLine("== publishing a new mod");
    Expect(1, "nobody to ask", "no prompt, no upload", "release", "publish", mod);
    Ask("no");
    Expect(1, "Not uploaded", "any other answer stops", "release", "publish", mod);
    Ask("1.0.0");
    Expect(1, "Not uploaded", "a new page needs \"new <version>\"", "release", "publish", mod);
    Check("the publisher never ran", !File.Exists(calls));
    UsePublisher("Could not auto log in: You were not logged in before", 1);
    Ask("new 1.0.0");
    Expect(1, "The upload failed", "a refused upload is a failure", "release", "publish", mod);
    UsePublisher("something unexpected", 0);
    Ask("new 1.0.0");
    Expect(1, "without saying the upload worked", "success without the publisher saying so isn't success", "release", "publish", mod);
    File.Delete(calls);

    Expect(0, "is ready to test", "(a build to test)", "release", mod);
    DateTime built = File.GetLastWriteTimeUtc(Path.Combine(repo, "dist", "ToyMod-1.0.0", "ToyMod-1.0.0.zip"));
    Edit("A toy.", "A better toy."); // the listing's text can change after the test
    UsePublisher("Mod published with Id=4242", 0);
    Ask("new 1.0.0", "y");
    string output = Expect(0, "Saved the new ModId 4242", "the first upload saves the new ID", "release", "publish", mod);
    Check("the tested build was uploaded, not a new one",
        output.Contains("the source hasn't changed") && File.GetLastWriteTimeUtc(Path.Combine(repo, "dist", "ToyMod-1.0.0", "ToyMod-1.0.0.zip")) == built);
    string call = File.ReadAllText(calls);
    Check("with the right command", call.StartsWith("Publish ") && call.Contains(@"ToyMod-1.0.0\listing\PublishConfiguration.xml") && call.Contains(@"-c") && call.Contains(@"Mods\ToyMod"));
    PublishConfig sent = PublishConfig.Read(Path.Combine(repo, "dist", "ToyMod-1.0.0", "listing", "PublishConfiguration.xml"));
    Check("and the current text and picture", sent.Get("ShortDescription") == "A better toy." && sent.Get("Thumbnail") == "Thumbnail.png");
    Check("ModId is in the project", PublishConfig.Read(config).ModId == "4242");
    Check("the commit is tagged, and the listing committed", Git("tag").Trim() == "v1.0.0" && Git("status", "--porcelain").Trim().Length == 0);
    Ask("1.0.0");
    Expect(1, "already uploaded", "the same version can't go up twice", "release", "publish", mod);

    Console.WriteLine("== publishing an update");
    Commit("A.cs", "Merge pull request #7 from someone/fix\n\nFix the toy's wheels");
    Commit("B.cs", "Add a horn (#8)");
    Expect(1, "isn't newer", "a version has to go up", "release", "version", "1.0", mod);
    Expect(0, "Fix the toy's wheels", "a new version lists what was merged", "release", "version", "1.1.0", mod);
    Check("and drafts the change log", PublishConfig.Read(config) is { Version: "1.1.0", ChangeLog: "DRAFT: Fix the toy's wheels; Add a horn" });
    Ask("1.1.0");
    Expect(1, "still the draft", "a draft change log can't be published", "release", "publish", mod);
    Edit("DRAFT: Fix the toy's wheels; Add a horn", "New horn, and the wheels work.");

    File.Delete(calls);
    UsePublisher("New mod version published", 0);
    Expect(0, "Dry run: nothing was uploaded", "a dry run needs no prompt", "release", "publish", mod, "--dry-run");
    Check("and doesn't start the publisher", !File.Exists(calls));

    File.WriteAllText(Path.Combine(mod, "C.cs"), "class C { }");
    Ask("1.1.0");
    output = Expect(0, "is uploaded", "an update goes up", "release", "publish", mod);
    Check("rebuilt, because the source changed, and it says so", output.Contains("hasn't been tested in the game"));
    Check("as a new version of the same page", File.ReadAllText(calls).StartsWith("NewVersion ") && output.Contains("page 4242"));
    Check("no tag while a file isn't committed", output.Contains("Not offering to tag") && Git("tag").Trim() == "v1.0.0");

    Expect(0, "", "(next version)", "release", "version", "1.2.0", mod);
    Edit("ModId Value=\"4242\"", "ModId Value=\"\"");
    Edit("DRAFT:", "");
    Ask("new 1.2.0");
    Expect(1, "second page", "a lost ModId doesn't create a second page", "release", "publish", mod);
}

void WithoutGit()
{
    Console.WriteLine("== without Git");
    string plain = Path.Combine(root, "plain");
    Directory.CreateDirectory(Path.Combine(plain, "Properties"));
    foreach (string file in new[] { "ToyMod.csproj", "Mod.cs", "Properties/PublishConfiguration.xml", "Properties/Thumbnail.png" })
        File.Copy(Path.Combine(mod, file), Path.Combine(plain, file));
    Expect(0, "", "a version can be set", "release", "version", "3.0.0", plain);
    Expect(0, "is ready to test", "a build works", "release", plain);
    Expect(0, "the source hasn't changed", "and is recognized as current", "release", "publish", plain, "--dry-run");
}

// --------------------------------------------------------------------------------------------------- the props

void WriteMod()
{
    Directory.CreateDirectory(Path.Combine(mod, "Properties"));
    File.WriteAllText(Path.Combine(mod, "Mod.cs"), "namespace ToyMod { public class Mod { } }");
    File.WriteAllBytes(Path.Combine(mod, "Properties", "Thumbnail.png"), new byte[] { 1 });
    // Does what the toolchain's Mod.targets does: copies the output to $(LocalModsPath)\<mod>, plus a fake Burst library.
    File.WriteAllText(Path.Combine(mod, "ToyMod.csproj"), """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>netstandard2.0</TargetFramework>
            <GenerateDependencyFile>false</GenerateDependencyFile>
            <ModTargetsFile>stand-in</ModTargetsFile>
            <PublishConfigurationPath>Properties\PublishConfiguration.xml</PublishConfigurationPath>
            <FakePath>$([MSBuild]::EnsureTrailingSlash('$(MSBuildProjectDirectory)').Replace('\ToyMod\', ''))</FakePath>
          </PropertyGroup>
          <Target Name="DeployWIP" AfterTargets="AfterBuild">
            <ItemGroup><FilesToDeploy Include="$(OutDir)\**\*.*" /></ItemGroup>
            <Copy SourceFiles="@(FilesToDeploy)" DestinationFolder="$(LocalModsPath)\$(TargetName)" />
            <WriteLinesToFile File="$(LocalModsPath)\$(TargetName)\ToyMod_win_x86_64.dll" Lines="MZ$(FakePath)END." Overwrite="true" />
          </Target>
        </Project>
        """);
    File.WriteAllText(config, """
        <Publish>
        	<ModId Value="" />
        	<DisplayName Value="Toy Mod" />
        	<ShortDescription Value="A toy." />
        	<LongDescription>
        A toy to test with.
        	</LongDescription>
        	<Thumbnail Value="Properties/Thumbnail.png" />
        	<Tag Value="" />
        	<ModVersion Value="1.0.0" />
        	<GameVersion Value="1.7.*" />
        	<ChangeLog Value="" />
        	<!--<ChangeLog>old example</ChangeLog>-->
        </Publish>
        """, new UTF8Encoding(true));
    File.WriteAllText(Path.Combine(repo, ".gitignore"), "bin/\nobj/\n");
    Git("init", "-q", "-b", "main");
    Git("add", "-A");
    Git("commit", "-q", "-m", "Start");
}

void UsePublisher(string says, int exitCode)
{
    string script = Path.Combine(root, $"publisher{exitCode}{says.Length}.cmd");
    File.WriteAllText(script, $"@echo off\r\necho %*>>\"{calls}\"\r\necho {says}\r\nexit /b {exitCode}\r\n");
    Environment.SetEnvironmentVariable("CSII_MODPUBLISHERPATH", script);
}

void Commit(string file, string message)
{
    File.WriteAllText(Path.Combine(mod, file), "");
    Git("add", "-A");
    Git("commit", "-q", "-m", message);
}

void Edit(string from, string to)
{
    string text = File.ReadAllText(config);
    if (!text.Contains(from))
        throw new Exception($"'{from}' isn't in the configuration");
    File.WriteAllText(config, text.Replace(from, to), new UTF8Encoding(true));
}

string Git(params string[] args)
{
    var start = new ProcessStartInfo("git") { WorkingDirectory = repo, RedirectStandardOutput = true };
    foreach (string arg in new[] { "-c", "core.safecrlf=false" }.Concat(args))
        start.ArgumentList.Add(arg);
    start.Environment["GIT_AUTHOR_NAME"] = start.Environment["GIT_COMMITTER_NAME"] = "Test";
    start.Environment["GIT_AUTHOR_EMAIL"] = start.Environment["GIT_COMMITTER_EMAIL"] = "test@example.com";
    using Process process = Process.Start(start)!;
    string output = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    return output;
}

void Ask(params string[] next) => Answers.Next = new Queue<string>(next);

string Expect(int exitCode, string text, string what, params string[] args)
{
    var output = new StringWriter();
    (TextWriter o, TextWriter e) = (Console.Out, Console.Error);
    Console.SetOut(output);
    Console.SetError(output);
    int actual;
    try
    {
        Func<string, string?>? ask = Answers.Next == null ? null : question =>
        {
            Console.WriteLine(question);
            return Answers.Next.TryDequeue(out string? answer) ? answer : null;
        };
        actual = ReleaseCommand.Run(args[1..], GamePaths.Resolve(userData, Path.Combine(root, "stash")), ask);
    }
    finally
    {
        Console.SetOut(o);
        Console.SetError(e);
        Answers.Next = null;
    }
    bool ok = actual == exitCode && output.ToString().Contains(text);
    Check(what, ok);
    if (!ok)
        Console.WriteLine($"     exit {actual}, expected {exitCode} and '{text}'. Output:\n{output}");
    return output.ToString();
}

void Check(string what, bool ok)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {what}");
    if (!ok)
        failures++;
}

static class Answers
{
    public static Queue<string>? Next;
}
