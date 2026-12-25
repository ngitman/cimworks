// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace Cimworks.Test;

/// <summary>
/// The game's own jobs as machine code. When the game was built, Unity's Burst compiler made lib_burst_generated.dll out of
/// them. That is what the game runs, and it's many times faster than the same C#. A mod's jobs aren't in there. They run as
/// C#, and so a stack trace has their lines.
/// </summary>
static unsafe class CompiledJobs
{
    static nint s_Library;
    static string s_Plugins = "";
    static EngineCalls s_Engine = null!;

    /// <param name="plugins">The game's folder with it.</param>
    /// <param name="engine">Already with all answers.</param>
    public static void Load(string plugins, EngineCalls engine)
    {
        (s_Plugins, s_Engine) = (plugins, engine);
        s_Library = NativeLibrary.Load(Path.Combine(plugins, "lib_burst_generated.dll"));
        ((delegate* unmanaged<void*, void>)NativeLibrary.GetExport(s_Library, "burst.initialize"))((delegate* unmanaged<byte*, nint>)&Resolve);
    }

    /// <param name="signature">Of the method that runs the job, from src/Cimworks.TestRunner/Runner.cs.</param>
    /// <returns>Its machine code, or 0 if the game has none.</returns>
    public static nint Find(string signature) => NativeLibrary.TryGetExport(s_Library, Hash(signature), out nint code) ? code : 0;

    /// <summary>What the machine code needs. It asks for the same methods of the engine as the C#, by the same names.</summary>
    [UnmanagedCallersOnly]
    static nint Resolve(byte* name)
    {
        const string kFromDll = "#dllimport:"; // then its name, "|" and the function
        string wanted = Marshal.PtrToStringUTF8((nint)name)!;
        if (wanted == "burst_abort")
            return (nint)(delegate* unmanaged<byte*, byte*, void>)&GiveUp;
        if (!wanted.StartsWith(kFromDll, StringComparison.Ordinal))
            return s_Engine.Find(wanted);
        string[] parts = wanted[kFromDll.Length..].Split('|');
        return NativeLibrary.GetExport(NativeLibrary.Load(Path.Combine(s_Plugins, parts[0] + ".dll")), parts[1]);
    }

    /// <summary>Machine code can't throw. In the game, this ends the game.</summary>
    [UnmanagedCallersOnly]
    static void GiveUp(byte* exception, byte* message) =>
        Crash.End($"{Marshal.PtrToStringUTF8((nint)exception)}: {Marshal.PtrToStringUTF8((nint)message)}");

    /// <summary>
    /// The name of the function in the DLL: SpookyHash V2, 128 bits, by Bob Jenkins, who gave it to the public domain. This is
    /// the version for messages of at least 192 bytes, and a signature always has more.
    /// </summary>
    static string Hash(string signature)
    {
        const int kNumbers = 12, kBlock = kNumbers * sizeof(ulong);
        ReadOnlySpan<int> mixing = [11, 32, 43, 31, 17, 28, 39, 57, 55, 54, 22, 46];
        ReadOnlySpan<int> ending = [44, 15, 34, 21, 38, 33, 10, 13, 38, 53, 42, 54];
        Span<ulong> h = stackalloc ulong[kNumbers];
        for (int i = 2; i < kNumbers; i += 3)
            h[i] = 0xdeadbeefdeadbeef;

        ReadOnlySpan<byte> text = Encoding.UTF8.GetBytes(signature);
        for (; text.Length >= kBlock; text = text[kBlock..])
            for (int i = 0; i < kNumbers; i++)
            {
                h[i] += BinaryPrimitives.ReadUInt64LittleEndian(text[(i * sizeof(ulong))..]);
                h[(i + 2) % kNumbers] ^= h[(i + 10) % kNumbers];
                h[(i + 11) % kNumbers] ^= h[i];
                h[i] = BitOperations.RotateLeft(h[i], mixing[i]);
                h[(i + 11) % kNumbers] += h[(i + 1) % kNumbers];
            }

        Span<byte> rest = stackalloc byte[kBlock];
        rest.Clear();
        text.CopyTo(rest);
        rest[^1] = (byte)text.Length;
        for (int i = 0; i < kNumbers; i++)
            h[i] += BinaryPrimitives.ReadUInt64LittleEndian(rest[(i * sizeof(ulong))..]);
        for (int round = 0; round < 3; round++)
            for (int i = 0; i < kNumbers; i++)
            {
                h[(i + 11) % kNumbers] += h[(i + 1) % kNumbers];
                h[(i + 2) % kNumbers] ^= h[(i + 11) % kNumbers];
                h[(i + 1) % kNumbers] = BitOperations.RotateLeft(h[(i + 1) % kNumbers], ending[i]);
            }
        return Convert.ToHexString(MemoryMarshal.AsBytes(h[..2])).ToLowerInvariant();
    }
}
