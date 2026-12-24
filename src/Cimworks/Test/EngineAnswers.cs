// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System.Runtime.InteropServices;

namespace Cimworks.Test;

/// <summary>
/// What the engine would do for the calls that ECS and ordinary logic can't do without: memory, facts about types and
/// folders. Nothing here may throw, because Mono can't pass a .NET exception on.
/// </summary>
static unsafe class EngineAnswers
{
    static readonly Dictionary<(ulong, ulong), nint> s_Shared = new();
    static readonly Dictionary<nint, bool> s_Unmanaged = new();
    static TestFolder s_Folder = null!;

    public static void Register(EngineCalls engine, TestFolder folder)
    {
        s_Folder = folder;

        const string kMemory = "Unity.Collections.LowLevel.Unsafe.UnsafeUtility::";
        engine.Answer(kMemory + "Malloc", (delegate* unmanaged<long, int, int, void*>)&Malloc);
        engine.Answer(kMemory + "MallocTracked", (delegate* unmanaged<long, int, int, int, void*>)&MallocTracked);
        engine.Answer(kMemory + "Free", (delegate* unmanaged<void*, int, void>)&Free);
        engine.Answer(kMemory + "FreeTracked", (delegate* unmanaged<void*, int, void>)&Free);
        engine.Answer(kMemory + "MemCpy", (delegate* unmanaged<void*, void*, long, void>)&MemMove);
        engine.Answer(kMemory + "MemMove", (delegate* unmanaged<void*, void*, long, void>)&MemMove);
        engine.Answer(kMemory + "MemCpyReplicate", (delegate* unmanaged<byte*, byte*, int, int, void>)&MemCpyReplicate);
        engine.Answer(kMemory + "MemCpyStride", (delegate* unmanaged<byte*, int, byte*, int, int, int, void>)&MemCpyStride);
        engine.Answer(kMemory + "MemSet", (delegate* unmanaged<void*, byte, long, void>)&MemSet);
        engine.Answer(kMemory + "MemCmp", (delegate* unmanaged<byte*, byte*, long, int>)&MemCmp);
        engine.Answer(kMemory + "PinSystemArrayAndGetAddress", (delegate* unmanaged<nint, ulong*, void*>)&PinArray);
        engine.Answer(kMemory + "PinSystemObjectAndGetAddress", (delegate* unmanaged<nint, ulong*, void*>)&PinObject);
        engine.Answer(kMemory + "ReleaseGCObject", (delegate* unmanaged<ulong, void>)&Release);
        engine.Answer("Unity.Burst.LowLevel.BurstCompilerService::GetOrCreateSharedMemory", (delegate* unmanaged<ulong*, uint, uint, void*>)&SharedMemory);

        engine.Answer(kMemory + "SizeOf", (delegate* unmanaged<nint, int>)&SizeOf);
        engine.Answer(kMemory + "GetFieldOffsetInStruct", (delegate* unmanaged<nint, int>)&FieldOffset);
        engine.Answer(kMemory + "IsBlittable", (delegate* unmanaged<nint, byte>)&IsBlittable);
        engine.Answer(kMemory + "IsUnmanaged", (delegate* unmanaged<nint, byte>)&IsUnmanaged);
        engine.Answer(kMemory + "GetScriptingTypeFlags", (delegate* unmanaged<nint, int>)&TypeFlags);

        // Every folder is the test's own, so whatever the game's code writes ends up there. A call without an answer
        // is as bad as a wrong one: null + "/name" is the root of the drive.
        engine.Answer("UnityEngine.Application::get_persistentDataPath", (delegate* unmanaged<nint>)&UserData);
        engine.Answer("UnityEngine.Application::get_temporaryCachePath", (delegate* unmanaged<nint>)&Temp);
        engine.Answer("UnityEngine.Application::get_dataPath", (delegate* unmanaged<nint>)&GameData);
        engine.Answer("UnityEngine.Application::get_streamingAssetsPath", (delegate* unmanaged<nint>)&StreamingAssets);
        engine.Answer("UnityEngine.Application::get_consoleLogPath", (delegate* unmanaged<nint>)&PlayerLog);
        engine.Answer("UnityEngine.Application::get_isPlaying", (delegate* unmanaged<byte>)&Yes);
        // Mono's own: Documents, AppData and the like.
        Mono.mono_add_internal_call("System.Environment::GetWindowsFolderPath", (nint)(delegate* unmanaged<int, nint>)&WindowsFolder);

        engine.Ignore("UnityEngine.DebugLogHandler::"); // the runner listens to the game's own log
        engine.Ignore("Unity.Profiling.");
        engine.Ignore("UnityEngine.Profiling.");
    }

    [UnmanagedCallersOnly]
    static void* Malloc(long size, int align, int allocator) => NativeMemory.AlignedAlloc((nuint)Math.Max(size, 1), (nuint)Math.Max(align, 16));

    [UnmanagedCallersOnly]
    static void* MallocTracked(long size, int align, int allocator, int skippedFrames) =>
        NativeMemory.AlignedAlloc((nuint)Math.Max(size, 1), (nuint)Math.Max(align, 16));

    [UnmanagedCallersOnly]
    static void Free(void* memory, int allocator) => NativeMemory.AlignedFree(memory);

    [UnmanagedCallersOnly]
    static void MemMove(void* to, void* from, long size) => Buffer.MemoryCopy(from, to, size, size);

    [UnmanagedCallersOnly]
    static void MemCpyReplicate(byte* to, byte* from, int size, int count)
    {
        for (long i = 0; i < count; i++)
            Buffer.MemoryCopy(from, to + i * size, size, size);
    }

    [UnmanagedCallersOnly]
    static void MemCpyStride(byte* to, int toStride, byte* from, int fromStride, int size, int count)
    {
        for (long i = 0; i < count; i++)
            Buffer.MemoryCopy(from + i * fromStride, to + i * toStride, size, size);
    }

    [UnmanagedCallersOnly]
    static void MemSet(void* memory, byte value, long size) => NativeMemory.Fill(memory, (nuint)size, value);

    [UnmanagedCallersOnly]
    static int MemCmp(byte* a, byte* b, long size)
    {
        for (; size > 0; a += int.MaxValue, b += int.MaxValue, size -= int.MaxValue)
        {
            int length = (int)Math.Min(size, int.MaxValue);
            if (new ReadOnlySpan<byte>(a, length).SequenceCompareTo(new ReadOnlySpan<byte>(b, length)) is var order && order != 0)
                return order;
        }
        return 0;
    }

    [UnmanagedCallersOnly]
    static void* PinArray(nint array, ulong* handle)
    {
        *handle = Mono.mono_gchandle_new(array, pinned: 1);
        return Mono.mono_array_addr_with_size(array, 1, 0);
    }

    [UnmanagedCallersOnly]
    static void* PinObject(nint obj, ulong* handle)
    {
        *handle = Mono.mono_gchandle_new(obj, pinned: 1);
        return (void*)obj;
    }

    [UnmanagedCallersOnly]
    static void Release(ulong handle) => Mono.mono_gchandle_free((uint)handle);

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

    static nint TypeOf(nint reflectionType) => Mono.mono_reflection_type_get_type(reflectionType);

    [UnmanagedCallersOnly]
    static int SizeOf(nint type)
    {
        uint align;
        return Mono.mono_class_value_size(Mono.mono_class_from_mono_type(TypeOf(type)), &align);
    }

    [UnmanagedCallersOnly]
    static int FieldOffset(nint fieldInfo)
    {
        const int kFieldPointer = 24; // where a MonoField (System.Reflection's RuntimeFieldInfo) keeps it
        const int kObjectHeader = 16;
        return (int)Mono.mono_field_get_offset(*(nint*)(fieldInfo + kFieldPointer)) - kObjectHeader;
    }

    [UnmanagedCallersOnly]
    static byte IsBlittable(nint type) => (byte)(Mono.mono_class_is_blittable(Mono.mono_class_from_mono_type(TypeOf(type))) != 0 ? 1 : 0);

    [UnmanagedCallersOnly]
    static byte IsUnmanaged(nint type) => (byte)(IsUnmanagedType(TypeOf(type)) ? 1 : 0);

    /// <summary>The first bit says "holds references".</summary>
    [UnmanagedCallersOnly]
    static int TypeFlags(nint type) => IsUnmanagedType(TypeOf(type)) ? 0 : 1;

    static bool IsUnmanagedType(nint type)
    {
        if (!Mono.IsStruct(type))
            return Mono.mono_type_is_reference(type) == 0;
        nint key = Mono.mono_class_from_mono_type(type);
        lock (s_Unmanaged)
        {
            if (!s_Unmanaged.TryGetValue(key, out bool known))
                s_Unmanaged[key] = known = Mono.Fields(key).All(field => IsUnmanagedType(field.Type));
            return known;
        }
    }

    [UnmanagedCallersOnly]
    static nint UserData() => Mono.NewString(s_Folder.UserData);

    [UnmanagedCallersOnly]
    static nint Temp() => Mono.NewString(s_Folder.Temp);

    [UnmanagedCallersOnly]
    static nint GameData() => Mono.NewString(s_Folder.GameData);

    [UnmanagedCallersOnly]
    static nint StreamingAssets() => Mono.NewString(Path.Combine(s_Folder.GameData, "StreamingAssets"));

    [UnmanagedCallersOnly]
    static nint PlayerLog() => Mono.NewString(Path.Combine(s_Folder.UserData, "Player.log"));

    [UnmanagedCallersOnly]
    static nint WindowsFolder(int which) => Mono.NewString(Path.Combine(s_Folder.Windows, ((Environment.SpecialFolder)which).ToString()));

    [UnmanagedCallersOnly]
    static byte Yes() => 1;
}
