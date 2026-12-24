// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using Game;
using Game.Modding;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;

[assembly: RegisterGenericJobType(typeof(Tools.TwiceJob<Tools.One>))]

namespace Tools
{
    public sealed class Mod : IMod
    {
        public void OnLoad(UpdateSystem updateSystem) => updateSystem.UpdateAt<ApiSystem>(SystemUpdatePhase.GameSimulation);
        public void OnDispose() { }
    }

    [BurstCompile]
    public struct One : IComponentData
    {
        public int Value;
#if CHANGED
        [BurstCompile] public static int Twice(int x) => x + x;
#else
        [BurstCompile] public static int Twice(int x) => x * 2;
#endif
    }

    public struct Two : IComponentData, IEnableableComponent { public Entity Next; }

    public struct Item : IBufferElementData { public int Number; }

    public class Managed : IComponentData { public string Text; }

    public struct Shared : ISharedComponentData, IEquatable<Shared>
    {
        public int Group;
        public bool Equals(Shared other) => Group == other.Group;
        public override int GetHashCode() => Group;
    }

    public struct Counted : ISharedComponentData, IRefCounted, IEquatable<Counted>
    {
        public int Group;
        public void Retain() { }
        public void Release() { }
        public bool Equals(Counted other) => Group == other.Group;
        public override int GetHashCode() => Group;
    }

    [BurstCompile]
    public partial struct AddJob : IJobEntity
    {
        public int By;
        void Execute(ref One one, in Two two) => one.Value += By;
    }

    [BurstCompile]
    public struct ChunkJob : IJobChunk
    {
        public ComponentTypeHandle<One> Ones;

        public void Execute(in ArchetypeChunk chunk, int index, bool useEnabledMask, in v128 enabledMask)
        {
            NativeArray<One> ones = chunk.GetNativeArray(ref Ones);
            for (int i = 0; i < ones.Length; i++)
                ones[i] = new One { Value = One.Twice(ones[i].Value) };
        }
    }

    [BurstCompile]
    public struct TwiceJob<T> : IJob where T : unmanaged
    {
        public NativeReference<int> Result;
        public void Execute() => Result.Value *= 2;
    }
}
