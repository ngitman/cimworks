// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System.Diagnostics;
using System.Text;

namespace Cimworks.Release;

/// <summary>A problem the user has to fix. Its message is shown as is, without a stack trace.</summary>
sealed class ReleaseException(string message) : Exception(message);

/// <param name="Output">Everything it printed.</param>
/// <param name="Out">Only its standard output, without warnings and errors.</param>
sealed record RunResult(int ExitCode, string Output, string Out);

/// <summary>Runs other programs: dotnet, npm, git and the game's ModPublisher.</summary>
static class Tool
{
    /// <summary>A property for the command line of dotnet build. MSBuild reads ; and , as the start of another one.</summary>
    public static string Property(string name, string value) => $"-p:{name}={value.Replace("%", "%25").Replace(";", "%3B").Replace(",", "%2C")}";

    /// <param name="log">Also append everything to this file.</param>
    /// <param name="echo">Also show everything as it arrives.</param>
    public static RunResult Run(string exe, IEnumerable<string> args, string workingDirectory,
        IReadOnlyDictionary<string, string>? environment = null, string? log = null, bool echo = false)
    {
        var start = new ProcessStartInfo(exe)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true, // nothing we run may wait for an answer the user can't see being asked
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string arg in args)
            start.ArgumentList.Add(arg);
        start.Environment["DOTNET_CLI_FORCE_UTF8_ENCODING"] = "1";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        // The toolchain's post processor and publisher target .NET 6. This lets them run when only a newer one is installed.
        start.Environment["DOTNET_ROLL_FORWARD"] = "Major";
        foreach ((string name, string value) in environment ?? new Dictionary<string, string>())
            start.Environment[name] = value;

        var output = new StringBuilder();
        var standard = new StringBuilder();
        using StreamWriter? file = log == null ? null : new StreamWriter(log, append: true, new UTF8Encoding(false));
        void Take(string? line, bool isError)
        {
            if (line == null)
                return;
            lock (output)
            {
                output.AppendLine(line);
                if (!isError)
                    standard.AppendLine(line);
                file?.WriteLine(line);
                if (echo)
                    Console.WriteLine("   " + line);
            }
        }

        using var process = new Process { StartInfo = start };
        process.OutputDataReceived += (_, e) => Take(e.Data, isError: false);
        process.ErrorDataReceived += (_, e) => Take(e.Data, isError: true);
        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new ReleaseException($"Couldn't start {exe}: {e.Message}");
        }
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.WaitForExit();
        lock (output)
            return new RunResult(process.ExitCode, output.ToString(), standard.ToString());
    }

    /// <summary>npm is a script on Windows, so it needs the command prompt to start it.</summary>
    public static RunResult Npm(string[] args, string workingDirectory, IReadOnlyDictionary<string, string>? environment, string log) =>
        OperatingSystem.IsWindows()
            ? Run("cmd.exe", new[] { "/c", "npm" }.Concat(args), workingDirectory, environment, log)
            : Run("npm", args, workingDirectory, environment, log);
}
