// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System.Runtime.InteropServices;

namespace Cimworks.Test;

/// <summary>
/// Unity's memory, which ECS, native containers and jobs live in. Neither Unity nor the game checks how a mod uses it, so
/// an index that is too high would change something else, and the test would fail or crash later for no visible reason.
/// Here, each block ends where a page of memory ends, and nothing may touch the next page. The same goes for a block that
/// was given back. So the mistake itself ends the process, and <see cref="Crash"/> tells where it was. Nothing in here may
/// throw, because Mono can't pass a .NET exception on.
/// While the game sets up a test city, its blocks aren't guarded: a big city has some hundred thousand small ones, and a page
/// for each would fill the PC's memory. The large ones come straight from Windows even then, which puts them at a multiple
/// of 64 KB. The game saves a city in an order that depends on where in such blocks ECS has its archetypes, so otherwise a
/// city that was saved and loaded would have its entities in another order in every run.
/// </summary>
static unsafe partial class EngineMemory
{
    const int kTemp = 2; // Unity.Collections.Allocator.Temp
    const nint kPage = 4096;
    const nint kLarge = 65536;
    const int kKept = 100_000; // blocks that were given back. Windows has to remember each.
    const string kWindows = "ucrtbase"; // its C library

    static readonly Dictionary<(ulong, ulong), nint> s_Shared = new();
    static readonly HashSet<nint> s_Ordinary = new();
    static readonly Queue<nint> s_GivenBack = new();
    static readonly List<nint> s_Temporary = new();
    static int s_BeforeFrame;
    static bool s_IsGuarding = true;

    public static void Register(EngineCalls engine)
    {
        const string kMemory = "Unity.Collections.LowLevel.Unsafe.UnsafeUtility::";
        engine.Answer(kMemory + "Malloc", (delegate* unmanaged<long, int, int, void*>)&Malloc);
        engine.Answer(kMemory + "MallocTracked", (delegate* unmanaged<long, int, int, int, void*>)&MallocTracked);
        engine.Answer(kMemory + "Free", (delegate* unmanaged<void*, int, void>)&Free);
        engine.Answer(kMemory + "FreeTracked", (delegate* unmanaged<void*, int, void>)&Free);
        nint windows = NativeLibrary.Load(kWindows);
        engine.Answer(kMemory + "MemCpy", (void*)NativeLibrary.GetExport(windows, "memmove"));
        engine.Answer(kMemory + "MemMove", (void*)NativeLibrary.GetExport(windows, "memmove"));
        engine.Answer(kMemory + "MemSet", (void*)NativeLibrary.GetExport(windows, "memset"));
        engine.Answer(kMemory + "MemCmp", (void*)NativeLibrary.GetExport(windows, "memcmp"));
        engine.Answer(kMemory + "MemCpyReplicate", (delegate* unmanaged<byte*, byte*, int, int, void>)&MemCpyReplicate);
        engine.Answer(kMemory + "MemCpyStride", (delegate* unmanaged<byte*, int, byte*, int, int, int, void>)&MemCpyStride);
        engine.Answer("Unity.Burst.LowLevel.BurstCompilerService::GetOrCreateSharedMemory", (delegate* unmanaged<ulong*, uint, uint, void*>)&SharedMemory);
    }

    /// <summary>Allocator.Temp needn't be given back: what a frame takes ends with it, and what a test takes ends with the test.</summary>
    public static void StartFrame() => s_BeforeFrame = s_Temporary.Count;
    public static void EndFrame() => FreeTemporary(s_BeforeFrame);

    public static void EndTest()
    {
        FreeTemporary(0);
        s_IsGuarding = true;
    }

    /// <summary>For the blocks that are taken from now on.</summary>
    public static void Guard(bool on) => s_IsGuarding = on;

    static void FreeTemporary(int first)
    {
        lock (s_Temporary)
        {
            for (int i = first; i < s_Temporary.Count; i++)
                Free(s_Temporary[i]);
            s_Temporary.RemoveRange(first, s_Temporary.Count - first);
        }
    }

    /// <summary>Always with zeros, or what the game reads before it's set would differ from run to run.</summary>
    static void* Allocate(long size, int align, int allocator)
    {
        align = Math.Max(align, 16);
        nint length = ((nint)Math.Max(size, 1) + align - 1) / align * align;
        nint memory;
        if (s_IsGuarding || length >= kLarge)
            memory = AllocatePages(length, s_IsGuarding);
        else
        {
            memory = (nint)NativeMemory.AlignedAlloc((nuint)length, (nuint)align);
            NativeMemory.Clear((void*)memory, (nuint)length);
            lock (s_Ordinary)
                s_Ordinary.Add(memory);
        }
        if (memory == 0)
            Environment.FailFast($"No memory left for {size:N0} bytes.");
        if (allocator == kTemp)
            lock (s_Temporary)
                s_Temporary.Add(memory);
        return (void*)memory;
    }

    static nint AllocatePages(nint length, bool isGuarded)
    {
        const uint kReserve = 0x2000, kCommit = 0x1000, kNoAccess = 1, kReadWrite = 4;
        nint pages = (length + kPage - 1) / kPage * kPage;
        nint start = VirtualAlloc(0, pages + kPage, kReserve, kNoAccess);
        return start == 0 || VirtualAlloc(start, isGuarded ? pages : pages + kPage, kCommit, kReadWrite) == 0 ? 0 : start + pages - length;
    }

    static void Free(nint memory)
    {
        const uint kDecommit = 0x4000, kRelease = 0x8000;
        if (memory == 0)
            return;
        bool isOrdinary;
        lock (s_Ordinary)
            isOrdinary = s_Ordinary.Remove(memory);
        if (isOrdinary)
        {
            NativeMemory.AlignedFree((void*)memory);
            return;
        }
        nint start = memory / kPage * kPage;
        VirtualFree(start, 0, kDecommit);
        lock (s_GivenBack)
        {
            s_GivenBack.Enqueue(start);
            if (s_GivenBack.Count > kKept)
                VirtualFree(s_GivenBack.Dequeue(), 0, kRelease);
        }
    }

    /// <summary>
    /// For memory that a mod may have given back. .NET code mustn't touch it: if it fails there, <see cref="Crash"/> isn't
    /// asked.
    /// </summary>
    [LibraryImport(kWindows, EntryPoint = "memmove")]
    public static partial void Copy(void* to, void* from, nint size);
    [LibraryImport("kernel32")]
    private static partial nint VirtualAlloc(nint address, nint size, uint type, uint access);
    [LibraryImport("kernel32")]
    private static partial int VirtualFree(nint address, nint size, uint type);

    [UnmanagedCallersOnly]
    static void* Malloc(long size, int align, int allocator) => Allocate(size, align, allocator);

    [UnmanagedCallersOnly]
    static void* MallocTracked(long size, int align, int allocator, int skippedFrames) => Allocate(size, align, allocator);

    [UnmanagedCallersOnly]
    static void Free(void* memory, int allocator)
    {
        if (allocator != kTemp)
            Free((nint)memory);
    }

    [UnmanagedCallersOnly]
    static void MemCpyReplicate(byte* to, byte* from, int size, int count)
    {
        for (long i = 0; i < count; i++)
            Copy(to + i * size, from, size);
    }

    [UnmanagedCallersOnly]
    static void MemCpyStride(byte* to, int toStride, byte* from, int fromStride, int size, int count)
    {
        for (long i = 0; i < count; i++)
            Copy(to + i * toStride, from + i * fromStride, size);
    }

    /// <summary>What a SharedStatic is kept in: one block for each key.</summary>
    [UnmanagedCallersOnly]
    static void* SharedMemory(ulong* key, uint size, uint align)
    {
        lock (s_Shared)
        {
            if (!s_Shared.TryGetValue((key[0], key[1]), out nint memory))
            {
                memory = (nint)NativeMemory.AlignedAlloc(size, Math.Max(align, 16));
                NativeMemory.Clear((void*)memory, size);
                s_Shared.Add((key[0], key[1]), memory);
            }
            return (void*)memory;
        }
    }
}
