// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;

namespace Cimworks.Test;

/// <summary>
/// The part of Unity that isn't C#. UnityEngine*.dll declare almost 9,000 methods whose code is in the game's
/// UnityPlayer.dll, which only runs as the game. Each of them gets a stub here, which returns 0 or null and remembers
/// that it was asked: a test that got such an answer may not show what the game would do. The few that a mod's logic
/// needs get a real answer instead (EngineAnswers.cs, EngineJobs.cs, EngineObjects.cs).
/// </summary>
sealed class EngineCalls
{
    delegate nint Stub();
    delegate float StubForFloat(); // this and the next are returned in another register
    delegate double StubForDouble();

    readonly Dictionary<string, nint> m_Functions = new(); // that answer now, by name
    readonly List<Delegate> m_Alive = new(); // Mono only has their addresses
    readonly Dictionary<(string Name, bool IsGames), int> m_Unanswered = new();
    static readonly Dictionary<nint, bool?> s_IsMods = new(); // by Mono's image of a DLL
    static string s_Managed = "";

    /// <summary>Answers for calls that this version of the game doesn't have. They do no harm, but no good either.</summary>
    public List<string> Outdated { get; } = new();

    public EngineCalls(string managed)
    {
        s_Managed = managed;
        foreach (string dll in Directory.GetFiles(managed, "UnityEngine*.dll"))
            foreach ((string name, bool returnsReal) in Declared(dll))
                if (!m_Functions.ContainsKey(name)) // overloads share a stub
                    Use(name, returnsReal ? new StubForDouble(() => Asked(name)) : new Stub(() => Asked(name)));
    }

    void Use(string name, Delegate stub)
    {
        m_Alive.Add(stub);
        Use(name, Marshal.GetFunctionPointerForDelegate(stub));
    }

    void Use(string name, nint function)
    {
        m_Functions[name] = function;
        Mono.mono_add_internal_call(name, function);
    }

    /// <returns>The function that answers a call, for code that isn't C#.</returns>
    public nint Find(string name)
    {
        if (!m_Functions.TryGetValue(name, out nint function))
        {
            var stub = new Stub(() => Asked(name));
            m_Alive.Add(stub);
            m_Functions[name] = function = Marshal.GetFunctionPointerForDelegate(stub);
        }
        return function;
    }

    int Asked(string name)
    {
        // In a test city, the game's own systems ask for a lot that only matters to the screen.
        var call = (name, EngineAnswers.IsInCity && !IsAskedByMod());
        lock (m_Unanswered)
            m_Unanswered[call] = m_Unanswered.GetValueOrDefault(call) + 1;
        return 0;
    }

    /// <summary>
    /// The calls since the last time that got no real answer, how often each was made, and whether it was by the game's own
    /// systems in a test city.
    /// </summary>
    public List<(string Name, bool IsGames, int Times)> TakeUnanswered()
    {
        lock (m_Unanswered)
        {
            var calls = m_Unanswered.Select(call => (call.Key.Name, call.Key.IsGames, call.Value))
                .OrderBy(call => call.Name, StringComparer.Ordinal).ToList();
            m_Unanswered.Clear();
            return calls;
        }
    }

    /// <param name="function">A function pointer to a static method with [UnmanagedCallersOnly].</param>
    public unsafe void Answer(string name, void* function)
    {
        if (m_Functions.ContainsKey(name))
            Use(name, (nint)function);
        else
            Outdated.Add(name);
    }

    /// <summary>Whether the code that called Unity is the mod's or a test's, and not the game's.</summary>
    static unsafe bool IsAskedByMod()
    {
        bool isMods = false;
        Mono.mono_stack_walk_no_il(&Look, &isMods);
        return isMods;

        [UnmanagedCallersOnly]
        static int Look(nint method, int nativeOffset, int ilOffset, int managed, void* isMods)
        {
            const int kGoOn = 0, kStop = 1;
            nint image = Mono.mono_class_get_image(Mono.mono_method_get_class(method));
            lock (s_IsMods)
            {
                if (!s_IsMods.TryGetValue(image, out bool? found))
                    s_IsMods[image] = found = IsMods(Marshal.PtrToStringUTF8((nint)Mono.mono_image_get_filename(image)) ?? "");
                *(bool*)isMods = found == true;
                return found == null ? kGoOn : kStop;
            }
        }

        // Null for a library, which doesn't ask for itself.
        static bool? IsMods(string dll)
        {
            string name = Path.GetFileNameWithoutExtension(dll);
            if (!string.Equals(Path.GetFullPath(Path.GetDirectoryName(dll) ?? ""), s_Managed, StringComparison.OrdinalIgnoreCase))
                return !name.StartsWith("Cimworks.Test", StringComparison.Ordinal);
            return name.StartsWith("Unity", StringComparison.Ordinal) || name.StartsWith("System", StringComparison.Ordinal) || name == "mscorlib" ? null : false;
        }
    }

    /// <summary>Answers for a time that only passes in a test city. Without one, they are among the calls without an answer.</summary>
    public void AnswerInCity(string name, Func<int> answer) => AnswerInCity(name, new Stub(() => EngineAnswers.IsInCity ? answer() : Asked(name)));
    public void AnswerInCity(string name, Func<float> answer) => AnswerInCity(name, new StubForFloat(() => EngineAnswers.IsInCity ? answer() : Asked(name)));
    public void AnswerInCity(string name, Func<double> answer) => AnswerInCity(name, new StubForDouble(() => EngineAnswers.IsInCity ? answer() : Asked(name)));

    void AnswerInCity(string name, Delegate stub)
    {
        if (m_Functions.ContainsKey(name))
            Use(name, stub);
        else
            Outdated.Add(name);
    }

    /// <summary>For calls where doing nothing is right without a game, such as the profiler's.</summary>
    public void Ignore(string prefix)
    {
        string[] names = m_Functions.Keys.Where(name => name.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        if (names.Length == 0)
            Outdated.Add(prefix);
        Stub nothing = () => 0;
        foreach (string name in names)
            Use(name, nothing);
    }

    static List<(string Name, bool ReturnsReal)> Declared(string dll)
    {
        var calls = new List<(string, bool)>();
        using var file = new PEReader(File.OpenRead(dll));
        MetadataReader reader = file.GetMetadataReader();
        foreach (MethodDefinitionHandle handle in reader.MethodDefinitions)
        {
            MethodDefinition method = reader.GetMethodDefinition(handle);
            if ((method.ImplAttributes & MethodImplAttributes.InternalCall) == 0)
                continue;
            BlobReader signature = reader.GetBlobReader(method.Signature);
            if (signature.ReadSignatureHeader().IsGeneric)
                signature.ReadCompressedInteger();
            signature.ReadCompressedInteger(); // the number of parameters
            bool returnsReal = signature.ReadSignatureTypeCode() is SignatureTypeCode.Single or SignatureTypeCode.Double;
            calls.Add(($"{FullName(reader, method.GetDeclaringType())}::{reader.GetString(method.Name)}", returnsReal));
        }
        return calls;
    }

    static string FullName(MetadataReader reader, TypeDefinitionHandle handle)
    {
        TypeDefinition type = reader.GetTypeDefinition(handle);
        string name = reader.GetString(type.Name);
        if (type.GetDeclaringType() is { IsNil: false } outer)
            return $"{FullName(reader, outer)}/{name}";
        return type.Namespace.IsNil ? name : $"{reader.GetString(type.Namespace)}.{name}";
    }
}
