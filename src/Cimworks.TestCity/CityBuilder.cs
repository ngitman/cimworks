// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.Mathematics;
using Game;
using Game.Areas;
using Game.Buildings;
using Game.Citizens;
using Game.City;
using Game.Common;
using Game.Economy;
using Game.Prefabs;
using Game.Serialization;
using Game.Simulation;
using Game.UI;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using Purpose = Colossal.Serialization.Entities.Purpose;
using Random = Unity.Mathematics.Random;
using Resources = Game.Economy.Resources;
using Transform = Game.Objects.Transform;

namespace Cimworks
{
    /// <summary>
    /// Adds what a city file describes: districts, homes, households and citizens, made from the game's own prefabs, then the
    /// date and the money. It runs among the game's systems that load a city, so to those and to the mod it was all loaded.
    /// The same file always gives the same people.
    /// </summary>
    sealed class CityBuilder : GameSystemBase
    {
        const string kHome = "Cimworks Home";
        const int kHomesPerBuilding = 12;
        const int kLot = 2 * 8; // meters: a building has a lot of 2 x 2 cells
        const int kUpdateGroups = 16; // the game looks after a sixteenth of the households at a time

        CityFile m_City;
        Entity m_HomePrefab, m_HouseholdPrefab;
        readonly Entity[] m_CitizenPrefabs = new Entity[2]; // female, male
        readonly Dictionary<Entity, EntityArchetype> m_Archetypes = new Dictionary<Entity, EntityArchetype>();
        EntityQuery m_Time, m_Native;
        float m_East; // where there is still room for a district
        int m_Today, m_People;
        bool m_HasPeople;

        /// <summary>What went wrong. The game would only log it.</summary>
        public Exception Problem { get; private set; }

        /// <summary>Has to come before the game prepares its prefabs, because the homes need one that isn't the game's.</summary>
        public void Plan(CityFile city)
        {
            m_City = city;
            var update = World.GetExistingSystemManaged<UpdateSystem>();
            // First after everything was read. The game then puts the households into their homes, and so on.
            update.UpdateBefore<CityBuilder, ConnectedEdgeSystem>(SystemUpdatePhase.Deserialize);
            // Again at the end, because a new city gets its clock and its money that late.
            update.UpdateAfter<CityBuilder>(SystemUpdatePhase.Deserialize);
            var home = ScriptableObject.CreateInstance<BuildingPrefab>();
            home.name = kHome;
            home.m_LotWidth = home.m_LotDepth = 2;
            home.m_Meshes = Array.Empty<ObjectMeshInfo>();
            home.AddComponent<BuildingProperties>().m_ResidentialProperties = kHomesPerBuilding;
            World.GetExistingSystemManaged<PrefabSystem>().AddPrefab(home);
        }

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Time = GetEntityQuery(ComponentType.ReadWrite<TimeData>());
            m_Native = GetEntityQuery(ComponentType.ReadWrite<Native>());
        }

        protected override void OnUpdate()
        {
            try
            {
                if (!m_HasPeople)
                    AddPeople();
                else
                    AddTheRest();
                m_HasPeople = true;
            }
            catch (Exception e)
            {
                Problem = e;
            }
        }

        void AddPeople()
        {
            if (m_City.Groups.Count == 0)
                return;
            var prefabs = World.GetExistingSystemManaged<PrefabSystem>();
            prefabs.TryGetPrefab(new PrefabID(nameof(BuildingPrefab), kHome), out PrefabBase home);
            m_HomePrefab = prefabs.GetEntity(home);
            m_HouseholdPrefab = Prefabs<HouseholdData>().OrderBy(e => EntityManager.HasComponent<DynamicHousehold>(e) ? 0 : 1).First();
            foreach (Entity prefab in Prefabs<CitizenData>())
                m_CitizenPrefabs[EntityManager.GetComponentData<CitizenData>(prefab).m_Male ? 1 : 0] = prefab;

            m_Today = TimeSystem.GetDay(World.GetExistingSystemManaged<SimulationSystem>().frameIndex, TimeData.GetSingleton(m_Time));

            uint seed = 1;
            foreach (IGrouping<string, CityFile.Group> district in m_City.Groups.GroupBy(group => group.District))
            {
                int columns = math.max(1, (int)math.ceil(math.sqrt(district.Sum(Buildings))));
                Entity area = district.Key == null ? Entity.Null : AddDistrict(district.Key, columns * kLot);
                int building = 0;
                foreach (CityFile.Group group in district)
                {
                    var homes = new List<Entity>();
                    for (int left = Buildings(group); left > 0; left--, building++)
                        homes.Add(AddHome(area, new float3(m_East + (building % columns + 0.5f) * kLot, 0, (building / columns + 0.5f) * kLot), building));
                    AddPeople(group, homes, new Random(seed++));
                }
                m_East += (columns + 2) * kLot;
            }
        }

        void AddTheRest()
        {
            if (m_City.Date is DateTime date)
                SetDate(date);
            Entity city = World.GetExistingSystemManaged<CitySystem>().City;
            if (m_City.Money is int money)
                EntityManager.SetComponentData(city, new PlayerMoney(money));
            Population population = EntityManager.GetComponentData<Population>(city);
            population.m_Population += m_People;
            population.m_PopulationWithMoveIn += m_People;
            EntityManager.SetComponentData(city, population);
            // In a new city, the game takes whatever is there for a part of the map.
            if (World.GetExistingSystemManaged<LoadGameSystem>().context.purpose == Purpose.NewGame)
                EntityManager.RemoveComponent<Native>(m_Native);
        }

        /// <summary>Another year and month for the same day of the city. The ages of its people count from its first day.</summary>
        void SetDate(DateTime date)
        {
            var clock = World.GetExistingSystemManaged<TimeSystem>();
            var time = m_Time.GetSingleton<TimeData>();
            DateTime now = clock.GetCurrentDateTime(); // a year has twelve days, one for each month
            int months = (time.m_StartingYear + date.Year - now.Year) * 12 + time.m_StartingMonth + date.Month - now.DayOfYear;
            time.m_StartingYear = months / 12;
            time.m_StartingMonth = (byte)(months % 12);
            m_Time.SetSingleton(time);
            clock.Update();
        }

        static int Buildings(CityFile.Group group) => (group.Households + kHomesPerBuilding - 1) / kHomesPerBuilding;

        IEnumerable<Entity> Prefabs<T>() where T : unmanaged, IComponentData
        {
            using EntityQuery query = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<PrefabData>(), ComponentType.ReadOnly<T>());
            using NativeArray<Entity> found = query.ToEntityArray(Allocator.Temp);
            return found.ToArray();
        }

        Entity AddDistrict(string name, float size)
        {
            Entity prefab = Prefabs<DistrictData>().First();
            Entity district = Add(prefab, EntityManager.GetComponentData<AreaData>(prefab).m_Archetype, typeof(CustomName));
            EntityManager.SetComponentData(district, new Area(AreaFlags.Complete));
            DynamicBuffer<Node> nodes = EntityManager.GetBuffer<Node>(district);
            foreach (float2 corner in new[] { new float2(0, 0), new float2(0, 1), new float2(1, 1), new float2(1, 0) })
                nodes.Add(new Node(new float3(m_East + corner.x * size, 0, corner.y * size), float.MinValue));
            EntityManager.SetComponentData(district, new Geometry
            {
                m_Bounds = new Bounds3(new float3(m_East, 0, 0), new float3(m_East + size, 0, size)),
                m_CenterPosition = new float3(m_East + size / 2, 0, size / 2),
                m_SurfaceArea = size * size,
            });
            // Its SetCustomName isn't allowed while a city is loading.
            ((Dictionary<Entity, string>)Hidden.Get(World.GetExistingSystemManaged<NameSystem>(), "m_Names"))[district] = name;
            return district;
        }

        Entity AddHome(Entity district, float3 place, int updateGroup)
        {
            Entity home = Add(m_HomePrefab, EntityManager.GetComponentData<ObjectData>(m_HomePrefab).m_Archetype);
            EntityManager.SetSharedComponent(home, new UpdateFrame((uint)updateGroup % kUpdateGroups));
            EntityManager.SetComponentData(home, new Transform(place, quaternion.identity));
            EntityManager.SetComponentData(home, new CurrentDistrict(district));
            return home;
        }

        void AddPeople(CityFile.Group group, List<Entity> homes, Random random)
        {
            int households = group.Households;
            float[] savings = Shuffled(Steps(group.Savings, households), ref random);
            float[] happiness = Shuffled(Steps(group.Happiness, households), ref random);
            int[] sizes = Shuffled(WholePeople(Steps(group.People, households)), ref random);
            int people = sizes.Sum();
            m_People += people;
            CitizenAge[] ages = Shuffled(Divide(people, group.Ages).Cast<CitizenAge>().ToArray(), ref random);
            int[] education = Shuffled(Divide(ages.Count(IsGrownUp), group.Education).ToArray(), ref random);

            // Each household first gets a grown-up, as far as there are enough.
            var grownUps = new Stack<CitizenAge>(ages.Where(IsGrownUp));
            CitizenAge[] first = Enumerable.Range(0, math.min(households, grownUps.Count)).Select(_ => grownUps.Pop()).ToArray();
            var others = new Stack<CitizenAge>(Shuffled(grownUps.Concat(ages.Where(age => !IsGrownUp(age))).ToArray(), ref random));
            var levels = new Stack<int>(education);

            EntityArchetype archetype = EntityManager.GetComponentData<ArchetypeData>(m_HouseholdPrefab).m_Archetype;
            for (int i = 0; i < households; i++)
            {
                Entity home = homes[i / kHomesPerBuilding];
                var updateGroup = new UpdateFrame((uint)i % kUpdateGroups);
                Entity household = Add(m_HouseholdPrefab, archetype, typeof(PropertyRenter));
                EntityManager.SetSharedComponent(household, updateGroup);
                EntityManager.SetComponentData(household, new Household { m_Flags = HouseholdFlags.MovedIn });
                EntityManager.SetComponentData(household, new PropertyRenter { m_Property = home });
                EntityManager.GetBuffer<Resources>(household).Add(new Resources { m_Resource = Resource.Money, m_Amount = (int)math.round(savings[i]) });
                for (int member = 0; member < sizes[i]; member++)
                {
                    CitizenAge age = member == 0 && i < first.Length ? first[i] : others.Pop();
                    int level = IsGrownUp(age) ? levels.Pop() : age == CitizenAge.Teen ? 1 : 0; // a teen has been to elementary school
                    Entity citizen = AddCitizen(age, level, (byte)math.round(happiness[i]), ref random);
                    EntityManager.SetSharedComponent(citizen, updateGroup);
                    EntityManager.SetComponentData(citizen, new HouseholdMember { m_Household = household });
                    EntityManager.SetComponentData(citizen, new CurrentBuilding(home));
                }
            }
        }

        Entity AddCitizen(CitizenAge age, int education, byte happiness, ref Random random)
        {
            int male = random.NextInt(2);
            Entity prefab = m_CitizenPrefabs[male];
            Entity made = Add(prefab, EntityManager.GetComponentData<ArchetypeData>(prefab).m_Archetype, typeof(HouseholdMember), typeof(CurrentBuilding));
            int teen = AgingSystem.GetTeenAgeLimitInDays(), adult = AgingSystem.GetAdultAgeLimitInDays(), elderly = AgingSystem.GetElderAgeLimitInDays();
            int days = age == CitizenAge.Child ? random.NextInt(0, teen) : age == CitizenAge.Teen ? random.NextInt(teen, adult)
                : age == CitizenAge.Adult ? random.NextInt(adult, elderly) : random.NextInt(elderly, elderly + 12);
            var citizen = new Citizen
            {
                m_State = CitizenFlags.ValidCitizen | (male == 1 ? CitizenFlags.Male : CitizenFlags.None),
                m_PseudoRandom = (ushort)random.NextInt(ushort.MaxValue),
                m_WellBeing = happiness,
                m_Health = happiness,
                m_BirthDay = (short)(m_Today - days),
            };
            citizen.SetAge(age);
            citizen.SetEducationLevel(education);
            citizen.SetLeisureCounter(Citizen.kLeisureCounterNeutral);
            citizen.SetLeisureQuality(Citizen.kLeisureQualityNeutral);
            EntityManager.SetComponentData(made, citizen);
            return made;
        }

        /// <summary>
        /// An entity as if it had been loaded: without the marks of something new, for which the game would do again what is
        /// done here, and with everything that can be switched on and off switched off.
        /// </summary>
        Entity Add(Entity prefab, EntityArchetype archetype, params ComponentType[] more)
        {
            if (!m_Archetypes.TryGetValue(prefab, out EntityArchetype loaded))
            {
                using NativeArray<ComponentType> types = archetype.GetComponentTypes();
                m_Archetypes[prefab] = loaded = EntityManager.CreateArchetype(types.ToArray().Concat(more)
                    .Where(type => type != ComponentType.ReadWrite<Created>() && type != ComponentType.ReadWrite<Updated>()).Distinct().ToArray());
            }
            Entity made = EntityManager.CreateEntity(loaded);
            EntityManager.SetComponentData(made, new PrefabRef(prefab));
            using NativeArray<ComponentType> all = loaded.GetComponentTypes();
            foreach (ComponentType type in all)
                if (type.IsEnableable && type != ComponentType.ReadWrite<Simulate>())
                    EntityManager.SetComponentEnabled(made, type, false);
            return made;
        }

        // ---- Numbers

        static bool IsGrownUp(CitizenAge age) => age == CitizenAge.Adult || age == CitizenAge.Elderly;

        /// <summary>One value for each of so many, from the first step to the last.</summary>
        static float[] Steps(float[] steps, int count) => Enumerable.Range(0, count).Select(i =>
        {
            float at = count == 1 ? (steps.Length - 1) / 2f : (float)i / (count - 1) * (steps.Length - 1);
            int before = math.min((int)at, steps.Length - 1), after = math.min(before + 1, steps.Length - 1);
            return math.lerp(steps[before], steps[after], at - before);
        }).ToArray();

        /// <summary>Whole numbers, at least 1, that add up to the same as the values.</summary>
        static int[] WholePeople(float[] values)
        {
            double until = 0;
            int given = 0;
            return values.Select(value =>
            {
                until += value;
                int people = math.max(1, (int)math.round(until) - given);
                given += people;
                return people;
            }).ToArray();
        }

        /// <summary>For each of so many, which share it belongs to.</summary>
        static IEnumerable<int> Divide(int count, float[] shares)
        {
            double all = shares.Sum(share => (double)share), until = 0;
            int given = 0;
            for (int i = 0; i < shares.Length; i++)
            {
                until += shares[i];
                for (int end = (int)math.round(until / all * count); given < end; given++)
                    yield return i;
            }
        }

        static T[] Shuffled<T>(T[] items, ref Random random)
        {
            for (int i = items.Length - 1; i > 0; i--)
            {
                int other = random.NextInt(i + 1);
                (items[i], items[other]) = (items[other], items[i]);
            }
            return items;
        }
    }
}
