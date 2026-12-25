// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Linq;
using System.Runtime.CompilerServices;
using Game.Input;
using UnityEngine;
using UnityEngine.InputSystem;
using InputManager = Game.Input.InputManager;
using Object = UnityEngine.Object;

namespace Cimworks
{
    /// <summary>
    /// The game's own input manager on a PC without a keyboard, a mouse or a gamepad. A mod can register its key bindings and
    /// have tools of its own, but nobody ever presses a key. The game takes the list of its actions from its assets, which
    /// only the running game can read, so it gets one from here.
    /// </summary>
    sealed class StandInInput : ResourcesAPI
    {
        /// <summary>What every tool asks for (ToolBaseSystem.OnCreate).</summary>
        static readonly string[] s_ToolActions = { "Apply", "Secondary Apply", "Cancel", "Mouse Apply", "Mouse Cancel" };

        readonly InputActionAsset m_Actions = ScriptableObject.CreateInstance<InputActionAsset>();
        readonly UIInputActionCollection m_ForTools = ScriptableObject.CreateInstance<UIInputActionCollection>();
        readonly UIInputActionCollection m_ForUI = ScriptableObject.CreateInstance<UIInputActionCollection>();

        StandInInput()
        {
            foreach (string map in typeof(InputManager).GetFields(Hidden.kAny).Where(f => f.IsLiteral && f.Name.EndsWith("Map", StringComparison.Ordinal))
                         .Select(f => (string)f.GetRawConstantValue()))
                m_Actions.AddActionMap(map);
            InputActionMap tools = m_Actions.FindActionMap(InputManager.kToolMap);
            m_ForTools.m_InputActions = s_ToolActions.Select(name =>
            {
                var action = ScriptableObject.CreateInstance<UIInputAction>();
                action.m_AliasName = name;
                action.m_Action = InputActionReference.Create(tools.AddAction(name, InputActionType.Button, expectedControlLayout: "Button"));
                return (UIBaseInputAction)action;
            }).ToArray();
            m_ForUI.m_InputActions = Array.Empty<UIBaseInputAction>();
        }

        public static void Install()
        {
            overrideAPI = new StandInInput();
            RuntimeHelpers.RunClassConstructor(typeof(InputSystem).TypeHandle); // the engine does this when the game starts
            InputManager.CreateInstance();
        }

        public static void Remove()
        {
            InputManager.DestroyInstance();
            overrideAPI = null;
        }

        /// <summary>For the constructor of InputManager.</summary>
        protected override Object Load(string path, Type type) =>
            type == typeof(InputActionAsset) ? m_Actions : type != typeof(UIInputActionCollection) ? null : path.Contains("Tool") ? m_ForTools : (Object)m_ForUI;

        protected override Object[] LoadAll(string path, Type type) => Array.Empty<Object>();
        protected override Object[] FindObjectsOfTypeAll(Type type) => Array.Empty<Object>();
        protected override Shader FindShaderByName(string name) => null;
        protected override ResourceRequest LoadAsync(string path, Type type) => null;
        protected override void UnloadAsset(Object asset) { }
    }
}
