// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Reflection;
using Game.SceneFlow;
using Game.Serialization;
using Unity.Entities;

namespace HotReload
{
    /// <summary>
    /// Every GameSystemBase subscribes to the game's load events in OnCreate and leaves them in OnDestroy. Entities drops
    /// a system whose OnCreate threw without calling OnDestroy, so the game would keep calling it, and the first call
    /// while loading a city throws and stops the load. This removes what is left after a build was taken down.
    /// </summary>
    static class GameEvents
    {
        const BindingFlags kAny = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        /// <summary>Removes the subscriptions of classes that belong to the build. Returns how many there were.</summary>
        public static int RemoveSubscriptionsOf(World world, Func<Type, bool> belongs)
        {
            int removed = RemoveFrom(typeof(UnityEngine.Application), null, belongs);
            if (GameManager.instance is GameManager manager)
                removed += RemoveFrom(typeof(GameManager), manager, belongs);
            if (world.GetExistingSystemManaged<LoadGameSystem>() is LoadGameSystem loading)
                removed += RemoveFrom(typeof(LoadGameSystem), loading, belongs);
            return removed;
        }

        /// <summary>Goes through all events (delegate fields) that the type declares. Static ones only, if owner is null.</summary>
        public static int RemoveFrom(Type type, object owner, Func<Type, bool> belongs)
        {
            int removed = 0;
            foreach (FieldInfo field in type.GetFields(kAny))
            {
                if (!typeof(Delegate).IsAssignableFrom(field.FieldType) || field.IsInitOnly || !field.IsStatic && owner == null
                    || !(field.GetValue(owner) is Delegate all))
                    continue;
                Delegate rest = all;
                foreach (Delegate one in all.GetInvocationList())
                {
                    // The target's class, because the method may be one it inherits from the game.
                    if (!belongs(one.Target?.GetType() ?? one.Method.DeclaringType))
                        continue;
                    rest = Delegate.Remove(rest, one);
                    removed++;
                }
                if (!ReferenceEquals(rest, all))
                    field.SetValue(owner, rest);
            }
            return removed;
        }
    }
}
