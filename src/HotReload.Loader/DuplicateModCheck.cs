// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Linq;
using Game.SceneFlow;

namespace HotReload
{
    /// <summary>
    /// Warns when the same mod is loaded twice: a local build from the Mods folder and its Paradox Mods copy.
    /// Both have the same assembly name, so the game ends up with two copies of the mod's systems, or with one
    /// copy silently standing in for the other. The fix is a playset with the store copy disabled (or
    /// `cimworks mode store`), and a restart.
    /// </summary>
    internal static class DuplicateModCheck
    {
        /// <summary>Run once all mods have loaded (the first frame after OnLoad).</summary>
        public static void Run()
        {
            try
            {
                var manager = GameManager.instance?.modManager;
                if (manager == null)
                    return;
                var groups = manager
                    .Where(m => m.asset != null && m.isLoaded && m.asset.isMod) // several mods may bring the same library along
                    .GroupBy(m => m.asset.name, StringComparer.OrdinalIgnoreCase);
                foreach (var group in groups)
                {
                    if (!group.Any(m => m.asset.isLocal) || !group.Any(m => !m.asset.isLocal))
                        continue;
                    string message = $"{group.Key} is loaded twice: a local build from the Mods folder and the Paradox Mods copy. "
                        + "Switch to a playset with the store copy disabled (e.g. \"Dev\"), or run `cimworks mode store`, then restart the game.";
                    Mod.Log.Warn(message);
                    Mod.Loud.Error(message);
                }
            }
            catch (Exception e)
            {
                Mod.Log.WarnFormat(e, "Duplicate mod check failed");
            }
        }
    }
}
