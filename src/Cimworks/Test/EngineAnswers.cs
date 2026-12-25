// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System.Numerics;
using System.Runtime.InteropServices;

namespace Cimworks.Test;

/// <summary>
/// What the engine would do for the calls that ECS and ordinary logic can't do without: facts about types, folders and
/// the time. Nothing here may throw, because Mono can't pass a .NET exception on.
/// </summary>
static unsafe class EngineAnswers
{
    static readonly Dictionary<nint, bool> s_Unmanaged = new();
    static TestFolder s_Folder = null!;
    static readonly Dictionary<string, int> s_ShaderNames = new();
    static Random s_Random = new(0);
    static int s_Frame, s_FramesPerSecond;

    /// <summary>Whether the running test has made a test city (src/Cimworks.TestCity). In one, Unity's clock runs.</summary>
    public static bool IsInCity => s_FramesPerSecond > 0;

    /// <summary>Whether the game's own code is setting up the city at the moment.</summary>
    public static bool IsSettingUp { get; private set; }

    /// <summary>Before each test.</summary>
    public static void Reset()
    {
        s_Frame = s_FramesPerSecond = 0;
        IsSettingUp = false;
        s_Random = new Random(0);
    }

    public static void Register(EngineCalls engine, TestFolder folder)
    {
        s_Folder = folder;

        const string kUnsafe = "Unity.Collections.LowLevel.Unsafe.UnsafeUtility::";
        engine.Answer(kUnsafe + "PinSystemArrayAndGetAddress", (delegate* unmanaged<nint, ulong*, void*>)&PinArray);
        engine.Answer(kUnsafe + "PinSystemObjectAndGetAddress", (delegate* unmanaged<nint, ulong*, void*>)&PinObject);
        engine.Answer(kUnsafe + "ReleaseGCObject", (delegate* unmanaged<ulong, void>)&Release);

        engine.Answer(kUnsafe + "SizeOf", (delegate* unmanaged<nint, int>)&SizeOf);
        engine.Answer(kUnsafe + "GetFieldOffsetInStruct", (delegate* unmanaged<nint, int>)&FieldOffset);
        engine.Answer(kUnsafe + "IsBlittable", (delegate* unmanaged<nint, byte>)&IsBlittable);
        engine.Answer(kUnsafe + "IsUnmanaged", (delegate* unmanaged<nint, byte>)&IsUnmanaged);
        engine.Answer(kUnsafe + "GetScriptingTypeFlags", (delegate* unmanaged<nint, int>)&TypeFlags);

        // Every folder is the test's own, so whatever the game's code writes ends up there. A call without an answer
        // is as bad as a wrong one: null + "/name" is the root of the drive.
        engine.Answer("UnityEngine.Application::get_persistentDataPath", (delegate* unmanaged<nint>)&UserData);
        engine.Answer("UnityEngine.Application::get_temporaryCachePath", (delegate* unmanaged<nint>)&Temp);
        engine.Answer("UnityEngine.Application::get_dataPath", (delegate* unmanaged<nint>)&GameData);
        engine.Answer("UnityEngine.Application::get_streamingAssetsPath", (delegate* unmanaged<nint>)&StreamingAssets);
        engine.Answer("UnityEngine.Application::get_consoleLogPath", (delegate* unmanaged<nint>)&PlayerLog);
        engine.Answer("UnityEngine.Application::get_isPlaying", (delegate* unmanaged<byte>)&Yes);
        engine.Answer("UnityEngine.Application::get_platform", (delegate* unmanaged<int>)&Platform);
        engine.Answer("UnityEngine.Shader::PropertyToID", (delegate* unmanaged<nint, int>)&ShaderName);
        // Mono's own: Documents, AppData and the like.
        Mono.mono_add_internal_call("System.Environment::GetWindowsFolderPath", (nint)(delegate* unmanaged<int, nint>)&WindowsFolder);

        const string kTime = "UnityEngine.Time::get_";
        Mono.mono_add_internal_call("Cimworks.Host::StartFrame", (nint)(delegate* unmanaged<int, int, void>)&StartFrame);
        Mono.mono_add_internal_call("Cimworks.Host::EndFrame", (nint)(delegate* unmanaged<void>)&EndFrame);
        Mono.mono_add_internal_call("Cimworks.Host::SettingUp", (nint)(delegate* unmanaged<byte, void>)&SettingUp);
        engine.AnswerInCity(kTime + "frameCount", () => s_Frame);
        foreach (string name in new[] { "deltaTime", "unscaledDeltaTime", "smoothDeltaTime" })
            engine.AnswerInCity(kTime + name, () => 1f / s_FramesPerSecond);
        foreach (string name in new[] { "time", "unscaledTime", "timeSinceLevelLoad", "realtimeSinceStartup" })
        {
            engine.AnswerInCity(kTime + name, () => (float)s_Frame / s_FramesPerSecond);
            engine.AnswerInCity(kTime + name + "AsDouble", () => (double)s_Frame / s_FramesPerSecond);
        }

        // The same numbers in every run.
        const string kRandom = "UnityEngine.Random::";
        engine.Answer(kRandom + "InitState", (delegate* unmanaged<int, void>)&StartRandom);
        engine.Answer(kRandom + "RandomRangeInt", (delegate* unmanaged<int, int, int>)&RandomBetween);
        engine.Answer(kRandom + "Range", (delegate* unmanaged<float, float, float>)&RandomBetween);
        engine.Answer(kRandom + "get_value", (delegate* unmanaged<float>)&RandomShare);

        // Plain arithmetic, which the game's own simulation relies on.
        const string kMath = "UnityEngine.Mathf::";
        engine.Answer(kMath + "NextPowerOfTwo", (delegate* unmanaged<int, int>)&NextPowerOfTwo);
        engine.Answer(kMath + "ClosestPowerOfTwo", (delegate* unmanaged<int, int>)&ClosestPowerOfTwo);
        engine.Answer(kMath + "IsPowerOfTwo", (delegate* unmanaged<int, byte>)&IsPowerOfTwo);
        engine.Answer(kMath + "GammaToLinearSpace", (delegate* unmanaged<float, float>)&GammaToLinear);
        engine.Answer(kMath + "LinearToGammaSpace", (delegate* unmanaged<float, float>)&LinearToGamma);

        engine.Ignore("UnityEngine.DebugLogHandler::"); // the runner listens to the game's own log
        engine.Answer("Unity.Burst.LowLevel.BurstCompilerService::RuntimeLog", (delegate* unmanaged<void*, int, byte*, byte*, int, void>)&LogFromCompiled);
        engine.Ignore("Unity.Profiling.");
        engine.Ignore("UnityEngine.Profiling.");
    }

    /// <summary>Debug.Log in a job of the game that runs as machine code.</summary>
    [UnmanagedCallersOnly]
    static void LogFromCompiled(void* data, int level, byte* message, byte* file, int line)
    {
        const int kError = 2;
        TestHost.Log($"[{(level == kError ? "ERROR" : level == 0 ? "INFO" : "WARN")}] {Marshal.PtrToStringUTF8((nint)message)}", level == kError, isGames: true);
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

    [UnmanagedCallersOnly]
    static int Platform() => 2; // RuntimePlatform.WindowsPlayer

    /// <summary>A number for a name, which many classes ask for before they do anything else.</summary>
    [UnmanagedCallersOnly]
    static int ShaderName(nint text)
    {
        string name = Mono.ReadString(text) ?? "";
        lock (s_ShaderNames)
        {
            if (!s_ShaderNames.TryGetValue(name, out int number))
                s_ShaderNames[name] = number = s_ShaderNames.Count + 1;
            return number;
        }
    }

    [UnmanagedCallersOnly]
    static void StartRandom(int seed) => s_Random = new Random(seed);

    [UnmanagedCallersOnly]
    static int RandomBetween(int from, int to) => from <= to ? s_Random.Next(from, to) : s_Random.Next(to, from) + 1;

    [UnmanagedCallersOnly]
    static float RandomBetween(float from, float to) => from + (to - from) * s_Random.NextSingle();

    [UnmanagedCallersOnly]
    static float RandomShare() => s_Random.NextSingle();

    [UnmanagedCallersOnly]
    static int NextPowerOfTwo(int value) => (int)BitOperations.RoundUpToPowerOf2((uint)value);

    [UnmanagedCallersOnly]
    static int ClosestPowerOfTwo(int value)
    {
        uint next = BitOperations.RoundUpToPowerOf2((uint)value), last = next / 2;
        return (int)((uint)value - last < next - (uint)value ? last : next);
    }

    /// <summary>For the engine, 0 is one too.</summary>
    [UnmanagedCallersOnly]
    static byte IsPowerOfTwo(int value) => (byte)((value & (value - 1)) == 0 ? 1 : 0);

    /// <summary>A color's red, green or blue from sRGB to linear. The engine goes on with a simple power above 1.</summary>
    [UnmanagedCallersOnly]
    static float GammaToLinear(float value) =>
        value <= 0.04045f ? value / 12.92f : value < 1 ? MathF.Pow((value + 0.055f) / 1.055f, 2.4f) : MathF.Pow(value, 2.2f);

    [UnmanagedCallersOnly]
    static float LinearToGamma(float value) =>
        value <= 0 ? 0 : value <= 0.0031308f ? value * 12.92f : value < 1 ? 1.055f * MathF.Pow(value, 1 / 2.4f) - 0.055f : MathF.Pow(value, 1 / 2.2f);

    [UnmanagedCallersOnly]
    static void StartFrame(int number, int perSecond)
    {
        (s_Frame, s_FramesPerSecond) = (number, perSecond);
        EngineMemory.StartFrame();
    }

    [UnmanagedCallersOnly]
    static void EndFrame() => EngineMemory.EndFrame();

    [UnmanagedCallersOnly]
    static void SettingUp(byte on)
    {
        IsSettingUp = on != 0;
        EngineMemory.Guard(!IsSettingUp);
    }
}
