// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using Colossal.IO.AssetDatabase;
using Colossal.Serialization.Entities;
using Game;
using Game.Citizens;
using Game.Common;
using Game.Input;
using Game.Modding;
using Game.SceneFlow;
using Game.Settings;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;

namespace CaseMod
{
    /// <summary>
    /// What many mods do when the game loads them: settings with a key, a system in one of the game's phases, and something
    /// that has to wait.
    /// </summary>
    public sealed class Mod : IMod
    {
        internal static Settings Settings;
        internal static bool HasWaited;

        public void OnLoad(UpdateSystem updateSystem)
        {
            Settings = new Settings(this);
            Settings.RegisterInOptionsUI();
            Settings.RegisterKeyBindings();
            AssetDatabase.global.LoadSettings(nameof(CaseMod), Settings, new Settings(this));
            Settings.GetAction(Settings.kCount).shouldBeEnabled = true;
            updateSystem.UpdateAt<CensusSystem>(SystemUpdatePhase.GameSimulation);
            HasWaited = false;
            GameManager.instance.RegisterUpdater(() => HasWaited = true);
        }

        public void OnDispose() => Settings.UnregisterInOptionsUI();
    }

    [FileLocation(nameof(CaseMod))]
    [SettingsUIKeyboardAction(kCount)]
    public sealed class Settings : ModSetting
    {
        internal const string kCount = "Count";

        public Settings(IMod mod) : base(mod) { }

        [SettingsUIKeyboardBinding(BindingKeyboard.Q, kCount, ctrl: true)]
        public ProxyBinding Key { get; set; }

        public override void SetDefaults() { }
    }

    /// <summary>Counts the adults, and saves how often it has done so.</summary>
    public sealed partial class CensusSystem : GameSystemBase, IDefaultSerializable, ISerializable
    {
        internal int Adults, Times;
        EntityQuery m_Citizens;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Citizens = GetEntityQuery(ComponentType.ReadOnly<Citizen>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
        }

        protected override void OnUpdate()
        {
            Times++;
            Adults = 0;
            foreach (Citizen citizen in m_Citizens.ToComponentDataArray<Citizen>(Allocator.Temp))
                if (citizen.GetAge() == CitizenAge.Adult)
                    Adults++;
        }

        public void SetDefaults(Context context) => Times = 0;
        public void Serialize<TWriter>(TWriter writer) where TWriter : IWriter => writer.Write(Times);
        public void Deserialize<TReader>(TReader reader) where TReader : IReader => reader.Read(out Times);
    }
}
