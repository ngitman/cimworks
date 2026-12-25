// Copyright (C) 2026 Nicholas Gitman
// SPDX-License-Identifier: GPL-3.0-or-later
// With the additional permission in LICENSE-EXCEPTION.md (combining with Cities: Skylines II and its libraries).

using System.Runtime.CompilerServices;

namespace Cimworks
{
    /// <summary>The process around this runtime: src/Cimworks/Test/TestHost.cs.</summary>
    static class Host
    {
        /// <summary>From now until the end of the test, Unity's clock shows this frame.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern void StartFrame(int number, int perSecond);

        /// <summary>The memory that systems took for this frame is given back.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern void EndFrame();

        /// <summary>
        /// Whether the game's own code sets up a city from now on. As long as it does, nobody watches what it does with memory,
        /// and what it logs only matters if it doesn't get to the end.
        /// </summary>
        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern void SettingUp(bool on);
    }
}
