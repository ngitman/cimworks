// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System;
using System.Collections;
using System.Reflection;
using Colossal.UI.Binding;

namespace HotReload
{
    /// <summary>
    /// The UI library has a list of every handler that was ever registered with the page, and only empties it together with
    /// the page. Here the page stays through a reload, so the handlers of removed bindings would keep each old system in
    /// memory, with everything it has.
    /// </summary>
    static class UiHandlers
    {
        const BindingFlags kAny = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        /// <summary>Lets go of the handlers of bindings that were removed. Returns how many there were, or -1 if this version of the library is different.</summary>
        /// <param name="view">The game's cohtml.Net.View.</param>
        public static int ForgetRemoved(object view)
        {
            if (!(Get(Get(view, "m_Binder"), "Callbacks") is IList handlers))
                return -1;
            Delegate nothing = null;
            int count = 0;
            for (int i = 0; i < handlers.Count; i++)
            {
                if (!(Get((handlers[i] as Delegate)?.Target, "Callback") is Delegate handler) || !(handler.Target is BindingBase binding) || binding.attached)
                    continue;
                nothing = nothing ?? Delegate.CreateDelegate(handlers[i].GetType(), typeof(UiHandlers).GetMethod(nameof(Nothing), kAny), false);
                if (nothing == null)
                    return -1;
                handlers[i] = nothing; // the page knows the others by their place in the list, so it stays
                count++;
            }
            return count;
        }

        static void Nothing(int argumentsCount) { }

        static object Get(object owner, string field) => owner?.GetType().GetField(field, kAny)?.GetValue(owner);
    }
}
