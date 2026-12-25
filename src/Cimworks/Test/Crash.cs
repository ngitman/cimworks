// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System.Runtime.InteropServices;

namespace Cimworks.Test;

/// <summary>
/// Notes which code was running when it reached for memory that isn't its own. That ends the process at once, so otherwise
/// nobody would know more than the name of the test.
/// </summary>
static unsafe partial class Crash
{
    public const uint ExitCode = 0xC0000005; // Windows' own number for it

    const int kMaxCallers = 8;

    /// <summary>EXCEPTION_RECORD in Windows.</summary>
    [StructLayout(LayoutKind.Sequential)]
    struct Record
    {
        public uint Code;
        public uint Flags;
        public Record* Next;
        public nint Instruction;
        public uint Count;
        public ulong IsWriting;
        public ulong Address;
    }

    /// <summary>EXCEPTION_POINTERS in Windows.</summary>
    [StructLayout(LayoutKind.Sequential)]
    struct Problem
    {
        public Record* Record;
        public void* Registers;
    }

    static string s_File = "", s_ShownFrom = "";
    static readonly List<string> s_Running = new();

    [LibraryImport("kernel32")]
    private static partial nint AddVectoredExceptionHandler(uint first, delegate* unmanaged<Problem*, int> handler);
    [LibraryImport("kernel32")]
    private static partial nint GetCurrentProcess();
    [LibraryImport("kernel32")]
    private static partial int TerminateProcess(nint process, uint exitCode);

    /// <summary>Call it after Mono has started, to be asked before Mono and .NET.</summary>
    /// <param name="file">Gets a line for each method, from the innermost, after one with the reason if there is another.</param>
    /// <param name="shownFrom">Files in this folder are shown with a relative path.</param>
    public static void WriteTo(string file, string shownFrom)
    {
        s_File = file;
        s_ShownFrom = shownFrom.TrimEnd('\\') + "\\";
        AddVectoredExceptionHandler(1, &Look);
    }

    [UnmanagedCallersOnly]
    static int Look(Problem* problem)
    {
        const int kNotMine = 0;
        const ulong kNull = 0x10000; // below this, nothing was there at all: Mono throws a NullReferenceException
        if (problem->Record->Code != ExitCode || problem->Record->Address < kNull && EngineJobs.Compiled == null)
            return kNotMine;
        Mono.mono_stack_walk_async_safe(&Visit, problem->Registers, null);
        End(null);
        return kNotMine;
    }

    /// <param name="why">The reason, for code that knows it.</param>
    public static void End(string? why)
    {
        if (why != null)
            Mono.mono_stack_walk_no_il(&VisitCaller, null);
        if (EngineJobs.Compiled is { } job)
            s_Running.Insert(0, "at " + job);
        File.AppendAllLines(s_File, (why == null ? [] : new[] { why.ReplaceLineEndings(" ") }).Concat(s_Running.Take(kMaxCallers)));
        TerminateProcess(GetCurrentProcess(), ExitCode);
    }

    [UnmanagedCallersOnly]
    static int Visit(nint method, nint domain, nint code, int offset, void* data) => Add(method, offset);

    [UnmanagedCallersOnly]
    static int VisitCaller(nint method, int offset, int ilOffset, int managed, void* data) => Add(method, offset);

    static int Add(nint method, int offset)
    {
        const int kGoOn = 0;
        if (method != 0 && Name(method) is { } name)
            s_Running.Add($"at {name}{Place(Mono.mono_debug_lookup_source_location(method, offset, Mono.mono_domain_get()))}");
        return kGoOn;
    }

    static string Place(Mono.SourceLine* line)
    {
        if (line == null)
            return "";
        string file = Marshal.PtrToStringUTF8(line->File)!;
        return $" in {(file.StartsWith(s_ShownFrom, StringComparison.OrdinalIgnoreCase) ? file[s_ShownFrom.Length..] : file)}:{line->Row}";
    }

    /// <returns>Null for what a mod's author doesn't look at: how Unity runs a job, and what runs the tests.</returns>
    static string? Name(nint method)
    {
        string name = Marshal.PtrToStringUTF8(Mono.mono_method_full_name(method, signature: 0)) ?? "";
        return new[] { "Unity.", "System.", "(wrapper", "Cimworks." }.Any(start => name.StartsWith(start, StringComparison.Ordinal)) ? null
            : name.Replace(':', '.').Replace('/', '.');
    }
}
