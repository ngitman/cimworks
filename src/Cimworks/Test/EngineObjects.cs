// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System.Runtime.InteropServices;

namespace Cimworks.Test;

/// <summary>
/// What a test city needs from the engine: Unity objects that are only data, which the game's prefabs are, their curves,
/// JSON, and the reading of files, which is how the game gets a saved city. Nothing here may throw.
/// </summary>
static unsafe class EngineObjects
{
    /// <summary>UnityEngine.Keyframe</summary>
    [StructLayout(LayoutKind.Sequential)]
    struct Key
    {
        public float Time, Value, InTangent, OutTangent;
        public int WeightedMode;
        public float InWeight, OutWeight;
    }

    /// <summary>Unity.IO.LowLevel.Unsafe.ReadCommand</summary>
    [StructLayout(LayoutKind.Sequential)]
    struct ReadCommand
    {
        public byte* Buffer;
        public long Offset;
        public long Size;
    }

    /// <summary>Unity.IO.LowLevel.Unsafe.ReadHandle. The pointer is ours to choose.</summary>
    [StructLayout(LayoutKind.Sequential)]
    struct ReadHandle
    {
        public nint Result;
        public int Version;
    }

    const nint kRead = 1, kFailed = 2;

    static readonly Dictionary<nint, string> s_Names = new();
    static readonly Dictionary<nint, Key[]> s_Curves = new();
    static readonly Dictionary<string, FileStream> s_Files = new();
    static int s_LastId;

    public static void Register(EngineCalls engine)
    {
        const string kObject = "UnityEngine.Object::", kCurve = "UnityEngine.AnimationCurve::";
        engine.Answer("UnityEngine.ScriptableObject::CreateScriptableObject", (delegate* unmanaged<nint, void>)&NewObject);
        engine.Answer("UnityEngine.ScriptableObject::CreateScriptableObjectInstanceFromType", (delegate* unmanaged<nint, byte, nint>)&NewObjectOfType);
        engine.Answer(kObject + "GetName", (delegate* unmanaged<nint, nint>)&GetName);
        engine.Answer(kObject + "SetName", (delegate* unmanaged<nint, nint, void>)&SetName);
        engine.Ignore(kObject + "GetOffsetOfInstanceIDInCPlusPlusObject"); // 0: see NewBlock

        engine.Answer(kCurve + "Internal_Create", (delegate* unmanaged<nint, nint>)&NewCurve);
        engine.Answer(kCurve + "Evaluate", (delegate* unmanaged<nint, float, float>)&Evaluate);
        engine.Answer(kCurve + "get_length", (delegate* unmanaged<nint, int>)&CurveLength);
        engine.Answer(kCurve + "GetKeys", (delegate* unmanaged<nint, nint>)&GetKeys);
        engine.Answer(kCurve + "GetKey_Injected", (delegate* unmanaged<nint, int, Key*, void>)&GetKey);
        engine.Ignore(kCurve + "Internal_Destroy");

        engine.Answer("UnityEngine.JsonUtility::ToJsonInternal", (delegate* unmanaged<nint, byte, nint>)&ToJson);
        engine.Answer("UnityEngine.JsonUtility::FromJsonInternal", (delegate* unmanaged<nint, nint, nint, nint>)&FromJson);

        const string kHandle = "Unity.IO.LowLevel.Unsafe.ReadHandle::";
        engine.Answer("Unity.IO.LowLevel.Unsafe.AsyncReadManager::ReadInternal_Injected",
            (delegate* unmanaged<nint, ReadCommand*, uint, nint, ulong, int, ReadHandle*, void>)&Read);
        engine.Answer(kHandle + "GetReadStatus_Injected", (delegate* unmanaged<ReadHandle*, int>)&ReadStatus);
        engine.Answer(kHandle + "IsReadHandleValid_Injected", (delegate* unmanaged<ReadHandle*, byte>)&IsReadValid);
        engine.Answer(kHandle + "ReleaseReadHandle_Injected", (delegate* unmanaged<ReadHandle*, void>)&ReleaseRead);
        engine.Ignore(kHandle + "GetJobHandle_Injected"); // a job that is done, as all are
    }

    /// <summary>After each test. The next one may write another file with the same name.</summary>
    public static void EndTest()
    {
        lock (s_Files)
        {
            foreach (FileStream file in s_Files.Values)
                file.Dispose();
            s_Files.Clear();
        }
    }

    /// <summary>The engine's side of an object or a curve. Unity takes one without it for null, and reads its ID from the start of it.</summary>
    static nint NewBlock()
    {
        int* block = (int*)NativeMemory.AllocZeroed(16);
        *block = Interlocked.Increment(ref s_LastId);
        return (nint)block;
    }

    /// <summary>Where an object points to its block: in its first field.</summary>
    static ref nint Block(nint obj) => ref *(nint*)(obj + 2 * sizeof(nint));

    [UnmanagedCallersOnly]
    static void NewObject(nint obj) => Block(obj) = NewBlock();

    [UnmanagedCallersOnly]
    static nint NewObjectOfType(nint type, byte defaults) => TestHost.CallRunner("NewScriptableObject", type);

    [UnmanagedCallersOnly]
    static nint GetName(nint obj)
    {
        lock (s_Names)
            return Mono.NewString(s_Names.GetValueOrDefault(Block(obj), ""));
    }

    [UnmanagedCallersOnly]
    static void SetName(nint obj, nint name)
    {
        lock (s_Names)
            s_Names[Block(obj)] = Mono.ReadString(name) ?? "";
    }

    [UnmanagedCallersOnly]
    static nint ToJson(nint value, byte isPretty) => TestHost.CallRunnerOrThrow("ToJson", value, (nint)(&isPretty));

    [UnmanagedCallersOnly]
    static nint FromJson(nint json, nint target, nint type) => TestHost.CallRunnerOrThrow("FromJson", json, target, type);

    [UnmanagedCallersOnly]
    static nint NewCurve(nint keys)
    {
        nint curve = NewBlock();
        int length = keys == 0 ? 0 : (int)Mono.mono_array_length(keys);
        lock (s_Curves)
            s_Curves[curve] = length == 0 ? [] : new Span<Key>(Mono.mono_array_addr_with_size(keys, sizeof(Key), 0), length).ToArray();
        return curve;
    }

    static Key[] Keys(nint curve)
    {
        lock (s_Curves)
            return s_Curves.GetValueOrDefault(Block(curve)) ?? [];
    }

    [UnmanagedCallersOnly]
    static int CurveLength(nint curve) => Keys(curve).Length;

    [UnmanagedCallersOnly]
    static nint GetKeys(nint curve)
    {
        Key[] keys = Keys(curve);
        nint keyframe = Mono.mono_class_from_name(Mono.mono_class_get_image(Mono.mono_object_get_class(curve)), "UnityEngine", "Keyframe");
        nint array = Mono.mono_array_new(Mono.mono_domain_get(), keyframe, (nuint)keys.Length);
        if (keys.Length > 0)
            keys.CopyTo(new Span<Key>(Mono.mono_array_addr_with_size(array, sizeof(Key), 0), keys.Length));
        return array;
    }

    [UnmanagedCallersOnly]
    static void GetKey(nint curve, int index, Key* key)
    {
        Key[] keys = Keys(curve);
        *key = (uint)index < (uint)keys.Length ? keys[index] : default;
    }

    /// <summary>A Hermite curve between two keys, and flat outside. Weights aren't taken into account.</summary>
    [UnmanagedCallersOnly]
    static float Evaluate(nint curve, float time)
    {
        Key[] keys = Keys(curve);
        if (keys.Length == 0)
            return 0;
        if (time <= keys[0].Time)
            return keys[0].Value;
        int next = Array.FindIndex(keys, key => key.Time > time);
        if (next < 0)
            return keys[^1].Value;
        Key a = keys[next - 1], b = keys[next];
        if (float.IsInfinity(a.OutTangent) || float.IsInfinity(b.InTangent))
            return a.Value; // a step
        float length = b.Time - a.Time, t = (time - a.Time) / length, t2 = t * t, t3 = t2 * t;
        return (2 * t3 - 3 * t2 + 1) * a.Value + (t3 - 2 * t2 + t) * length * a.OutTangent
            + (3 * t2 - 2 * t3) * b.Value + (t3 - t2) * length * b.InTangent;
    }

    /// <summary>Reads right away, on the thread that asks.</summary>
    [UnmanagedCallersOnly]
    static void Read(nint path, ReadCommand* commands, uint count, nint asset, ulong type, int subsystem, ReadHandle* handle)
    {
        *handle = new ReadHandle { Result = kFailed, Version = 1 };
        try
        {
            lock (s_Files)
            {
                string file = Mono.ReadString(path)!;
                if (!s_Files.TryGetValue(file, out FileStream? stream))
                    s_Files[file] = stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                for (uint i = 0; i < count; i++)
                {
                    stream.Position = commands[i].Offset;
                    stream.ReadExactly(new Span<byte>(commands[i].Buffer, checked((int)commands[i].Size)));
                }
            }
            handle->Result = kRead;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e.Message); // the game only learns that it failed
        }
    }

    [UnmanagedCallersOnly]
    static int ReadStatus(ReadHandle* handle)
    {
        const int kStatusComplete = 0, kStatusFailed = 2;
        return handle->Result == kRead ? kStatusComplete : kStatusFailed;
    }

    [UnmanagedCallersOnly]
    static byte IsReadValid(ReadHandle* handle) => (byte)(handle->Result != 0 ? 1 : 0);

    [UnmanagedCallersOnly]
    static void ReleaseRead(ReadHandle* handle) => handle->Result = 0;
}
