// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using Colossal.Logging;
using Game;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;

namespace CaseMod
{
    internal struct Number : IComponentData, IEnableableComponent { public int Value; }
    internal struct Group : ISharedComponentData { public int Value; }
    internal struct Item : IBufferElementData { public int Value; }
    internal class Text : IComponentData { public string Value; }

    /// <summary>A job of every kind that src/Cimworks/Test/EngineJobs.cs runs. Each one adds up something.</summary>
    internal partial class JobsSystem : GameSystemBase
    {
        internal int For, Parallel, Deferred, Batches, Chunks;
        EntityQuery m_Numbers;

        [BurstCompile]
        struct ForJob : IJobFor
        {
            public NativeArray<int> Sum;
            public void Execute(int i) => Sum[0] += i;
        }

        [BurstCompile]
        struct ParallelJob : IJobParallelFor
        {
            [NativeDisableParallelForRestriction] public NativeArray<int> Sum;
            public void Execute(int i) => Sum[0] += i;
        }

        [BurstCompile]
        struct FillJob : IJob
        {
            public NativeList<int> List;
            public void Execute()
            {
                for (int i = 0; i < 10; i++)
                    List.Add(i);
            }
        }

        /// <summary>Gets a list that is still empty when this is scheduled.</summary>
        [BurstCompile]
        struct DeferredJob : IJobParallelForDefer
        {
            [ReadOnly] public NativeArray<int> List;
            [NativeDisableParallelForRestriction] public NativeArray<int> Sum;
            public void Execute(int i) => Sum[0] += List[i];
        }

        [BurstCompile]
        struct BatchJob : IJobParallelForBatch
        {
            [NativeDisableParallelForRestriction] public NativeArray<int> Sum;
            public void Execute(int start, int count) => Sum[0] += count == 4 ? 1 : 100;
        }

        [BurstCompile]
        struct ChunkJob : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<Number> Numbers;
            public NativeQueue<int>.ParallelWriter Found;

            public void Execute(in ArchetypeChunk chunk, int index, bool useMask, in v128 mask)
            {
                foreach (Number number in chunk.GetNativeArray(ref Numbers))
                    Found.Enqueue(number.Value);
            }
        }

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Numbers = GetEntityQuery(ComponentType.ReadOnly<Number>());
        }

        protected override void OnUpdate()
        {
            For = Sum(sum => new ForJob { Sum = sum }.Schedule(10, Dependency));
            Parallel = Sum(sum => new ParallelJob { Sum = sum }.Schedule(10, 3));
            Batches = Sum(sum => new BatchJob { Sum = sum }.ScheduleParallel(12, 4, default));

            var list = new NativeList<int>(Allocator.TempJob);
            JobHandle fill = new FillJob { List = list }.Schedule();
            Deferred = Sum(sum => new DeferredJob { List = list.AsDeferredJobArray(), Sum = sum }.Schedule(list, 4, fill));
            list.Dispose();

            var found = new NativeQueue<int>(Allocator.TempJob);
            new ChunkJob { Numbers = GetComponentTypeHandle<Number>(true), Found = found.AsParallelWriter() }.ScheduleParallel(m_Numbers, Dependency).Complete();
            Chunks = 0;
            while (found.TryDequeue(out int value))
                Chunks += value;
            found.Dispose();
        }

        static int Sum(Func<NativeArray<int>, JobHandle> schedule)
        {
            var sum = new NativeArray<int>(1, Allocator.TempJob);
            JobHandle job = schedule(sum);
            while (!job.IsCompleted) { }
            job.Complete();
            int result = sum[0];
            sum.Dispose();
            return result;
        }
    }

    /// <summary>Works only after the toolchain's post processor has written the code behind it.</summary>
    internal partial class GeneratedSystem : GameSystemBase
    {
        internal int Sum;

        [BurstCompile]
        partial struct AddJob : IJobEntity
        {
            public int Add;
            void Execute(ref Number number) => number.Value += Add;
        }

        protected override void OnUpdate()
        {
            new AddJob { Add = 100 }.ScheduleParallel();
            CompleteDependency();
            Sum = 0;
            foreach (RefRO<Number> number in SystemAPI.Query<RefRO<Number>>())
                Sum += number.ValueRO.Value;
        }
    }

    internal partial class BrokenSystem : GameSystemBase
    {
        static readonly ILog s_Log = LogManager.GetLogger("CaseMod");

        internal bool InJob;

        struct BrokenJob : IJob
        {
            public void Execute() => throw new InvalidOperationException("broken job"); // throws in a job
        }

        /// <summary>Nothing checks the index, as in the game.</summary>
        struct TooFarJob : IJob
        {
            public NativeArray<int> Numbers;

            public void Execute()
            {
                for (int i = 0; i <= Numbers.Length; i++)
                    Numbers[i] = i; // writes behind the array
            }
        }

        internal static void WriteTooFar()
        {
            var numbers = new NativeArray<int>(4, Allocator.TempJob);
            new TooFarJob { Numbers = numbers }.Schedule().Complete();
            numbers.Dispose();
        }

        protected override void OnUpdate()
        {
            s_Log.Info("still fine");
            if (InJob)
                new BrokenJob().Schedule().Complete();
            else
                throw new InvalidOperationException("broken system"); // throws in a system
        }
    }
}
