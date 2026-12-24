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
/// needs get a real answer instead (EngineAnswers.cs, EngineJobs.cs).
/// </summary>
sealed class EngineCalls
{
    delegate nint Stub();
    delegate double StubForReal(); // float and double are returned in another register

    readonly HashSet<string> m_Names = new();
    readonly List<Delegate> m_Alive = new(); // Mono only has their addresses
    readonly SortedDictionary<string, int> m_Unanswered = new(StringComparer.Ordinal);

    /// <summary>Answers for calls that this version of the game doesn't have. They do no harm, but no good either.</summary>
    public List<string> Outdated { get; } = new();

    public EngineCalls(string managed)
    {
        foreach (string dll in Directory.GetFiles(managed, "UnityEngine*.dll"))
            foreach ((string name, bool returnsReal) in Declared(dll))
            {
                if (!m_Names.Add(name))
                    continue; // overloads share a stub
                Delegate stub = returnsReal ? new StubForReal(() => Asked(name)) : new Stub(() => Asked(name));
                m_Alive.Add(stub);
                Mono.mono_add_internal_call(name, Marshal.GetFunctionPointerForDelegate(stub));
            }
    }

    int Asked(string name)
    {
        lock (m_Unanswered)
            m_Unanswered[name] = m_Unanswered.GetValueOrDefault(name) + 1;
        return 0;
    }

    /// <summary>The calls since the last time that got no real answer, and how often each was made.</summary>
    public List<(string Name, int Times)> TakeUnanswered()
    {
        lock (m_Unanswered)
        {
            var calls = m_Unanswered.Select(call => (call.Key, call.Value)).ToList();
            m_Unanswered.Clear();
            return calls;
        }
    }

    /// <param name="function">A function pointer to a static method with [UnmanagedCallersOnly].</param>
    public unsafe void Answer(string name, void* function)
    {
        if (m_Names.Contains(name))
            Mono.mono_add_internal_call(name, (nint)function);
        else
            Outdated.Add(name);
    }

    /// <summary>For calls where doing nothing is right without a game, such as the profiler's.</summary>
    public void Ignore(string prefix)
    {
        string[] names = m_Names.Where(name => name.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        if (names.Length == 0)
            Outdated.Add(prefix);
        Stub nothing = () => 0;
        m_Alive.Add(nothing);
        foreach (string name in names)
            Mono.mono_add_internal_call(name, Marshal.GetFunctionPointerForDelegate(nothing));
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
