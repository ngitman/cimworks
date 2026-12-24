// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later

// V2 is built from a copy of this file with a line more at the top, because generated names depend on the line.
using Game;
using Unity.Burst;
using Unity.Entities;

namespace Tools
{
    [BurstCompile]
    public partial struct LoopSystem : ISystem
    {
        [BurstCompile]
        public void OnCreate(ref SystemState state) => state.RequireForUpdate<One>();

        [BurstCompile]
        public void OnUpdate(ref SystemState state)
        {
            foreach (RefRW<One> one in SystemAPI.Query<RefRW<One>>())
#if CHANGED
                one.ValueRW.Value += 2;
#else
                one.ValueRW.Value += 1;
#endif
            new AddJob { By = 2 }.Schedule();
        }
    }

    /// <summary>A change in its query only changes generated code.</summary>
    public partial struct QuerySystem : ISystem
    {
        public void OnUpdate(ref SystemState state)
        {
#if CHANGED
            EntityQuery query = SystemAPI.QueryBuilder().WithAll<Two>().Build();
#else
            EntityQuery query = SystemAPI.QueryBuilder().WithAll<One>().Build();
#endif
            state.Enabled = !query.IsEmpty;
        }
    }

    /// <summary>Each kind of member that generated code can be for.</summary>
    public partial class ApiSystem : GameSystemBase
    {
        EntityQuery m_Query;
        int m_Total;

        int Found => SystemAPI.QueryBuilder().WithAll<One>().Build().CalculateEntityCount();

        int First
        {
            get => SystemAPI.GetSingleton<One>().Value;
            set => SystemAPI.SetSingleton(new One { Value = value });
        }

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Query = SystemAPI.QueryBuilder().WithAll<One, Two>().Build();
        }

        protected override void OnUpdate()
        {
            int by = Found;
#if V2
            by *= 2;
#endif
            foreach ((RefRW<One> one, Entity _) in SystemAPI.Query<RefRW<One>>().WithEntityAccess())
                one.ValueRW.Value += by;
            new AddJob { By = by }.ScheduleParallel();
            Late(ref by);
            Each(by);
            First = m_Total + Count(1, out int _) + Add(1, ref by);

            void Late(ref int x) => m_Total += x += SystemAPI.Time.DeltaTime > 0 ? 1 : 0;
        }

        void Each(int by) => Entities.WithName("Each").ForEach((ref One one) => { one.Value += by; }).Schedule();

        int Count<T>(T of, out int found) where T : unmanaged => found = SystemAPI.QueryBuilder().WithAll<Item>().Build().CalculateEntityCount();

        int Add<T>(T of, ref int more) where T : unmanaged => more += SystemAPI.QueryBuilder().WithAll<Two>().Build().CalculateEntityCount();

        public int Get(in Entity entity, int[] more) => SystemAPI.GetComponent<One>(entity).Value + more.Length;

        public partial class Inner : GameSystemBase
        {
            protected override void OnUpdate() => SystemAPI.GetSingletonRW<One>().ValueRW.Value++;
        }
    }
}
