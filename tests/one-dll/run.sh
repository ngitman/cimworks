#!/bin/bash
# Needs CSII_MANAGEDPATH, which the game's modding toolchain sets. Doesn't start the game.
cd "$(dirname "$0")" || exit 1
managed="${CSII_MANAGEDPATH//\\//}"; game="${managed%/Cities2_Data/Managed}"
dotnet build MonoHost -nologo -v q | grep " error "; dotnet build SplitTest -nologo -v q | grep " error "
dotnet build EventsTest -nologo -v q | grep " error "
for c in V1 V2 CHANGEDMOD CHANGEDSESSION NEWCOMPONENT NEWSAVED; do dotnet build CaseMod -nologo -v q -p:Case=$c | grep " error "; done
split() { MonoHost/bin/Debug/net8.0/MonoHost.exe "$game" SplitTest/bin/Debug/SplitTest.exe "$managed" "$@" 2>&1; }
split CaseMod/bin/V1/CaseMod.dll CaseMod/bin/V2/CaseMod.dll CaseMod/bin/V1 Case.Entry
for c in CHANGEDMOD CHANGEDSESSION NEWCOMPONENT NEWSAVED; do echo "== $c must be refused"; split CaseMod/bin/V1/CaseMod.dll CaseMod/bin/$c/CaseMod.dll CaseMod/bin/V1 | grep -E "RESTART|JIT|THREW"; done
echo "== game events"; MonoHost/bin/Debug/net8.0/MonoHost.exe "$game" EventsTest/bin/Debug/EventsTest.exe "$managed" 2>&1
