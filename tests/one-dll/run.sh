#!/bin/bash
# Splits, loads and runs new builds of a mod with two DLLs on the game's own Mono runtime, and carries its data over.
# Needs CSII_MANAGEDPATH, which the game's modding toolchain sets. Doesn't start the game.
cd "$(dirname "$0")" || exit 1
managed="${CSII_MANAGEDPATH//\\//}"; game="${managed%/Cities2_Data/Managed}"; failed=0
out=$(mktemp -d); trap 'rm -rf "$out"' EXIT
refused="CHANGEDMOD CHANGEDSESSION NEWCOMPONENT NEWSAVED CHANGEDLIB"
build() { dotnet build "$@" -nologo -v q | grep " error "; }
build MonoHost & build SplitTest & build LeftBehindTest & build FoldersTest &
for c in V1 V2 CHANGEDLIB; do build CaseLib -p:Case=$c; done & wait
for c in V1 V2 $refused; do build CaseMod -p:Case=$c --no-dependencies & done
# A mod with generated code. V1 is a normal build, as the game loads it. The toolchain's tool asks for an older .NET.
export DOTNET_ROLL_FORWARD=Major
tools() { build ToolchainMod -p:Case=$1 "${@:2}" -p:HotDir="$(cygpath -m "$PWD")/ToolchainMod/bin/$1-hot" -p:CustomAfterMicrosoftCommonTargets="$(cygpath -m "$PWD/../../src/Cimworks/build/Cimworks.Hot.targets")"; }
mkdir -p ToolchainMod/obj; { echo "// one more line"; cat ToolchainMod/Systems.cs; } > ToolchainMod/obj/Systems.cs
dotnet restore ToolchainMod -v q; build ToolchainMod --no-restore & tools V2 --no-restore -p:Systems=obj/Systems.cs & tools CHANGED --no-restore & wait

# In a console with UTF-8, .NET and Mono both start with a byte order mark.
mono() { MonoHost/bin/Debug/net8.0/MonoHost.exe "$game" "$@" 2>&1 | sed -E '1s/^(\xEF\xBB\xBF)+//'; }
split() { mono SplitTest/bin/Debug/SplitTest.exe "$managed" CaseMod/bin/V1 "CaseMod/bin/$1" CaseMod $2 > "$out/$3"; }
split V2 run V2 & split V1 list same & mono LeftBehindTest/bin/Debug/LeftBehindTest.exe "$managed" > "$out/left" &
mono FoldersTest/bin/Debug/FoldersTest.exe CaseLib/bin/V1/CaseLib.dll > "$out/folders" &
for c in $refused; do split $c "" $c & done
tools() { mono SplitTest/bin/Debug/SplitTest.exe "$managed" ToolchainMod/bin/Mods/ToolchainMod "ToolchainMod/bin/$1-hot" ToolchainMod list > "$out/tools-$1"; }
tools V2 & tools CHANGED & wait

check() { if grep -q -- "$3" "$out/$2"; then echo "PASS $1"; else echo "FAIL $1: no '$3' in"; cat "$out/$2"; failed=1; fi; }
cat "$out/V2"; grep -q "^ALL PASS" "$out/V2" || failed=1
echo "== only the mod's own DLL changed"
check "the other DLL stays the one the game loaded" same "^DLLS CaseLib, CaseMod (replaced)"
check "and the new code finds it" same "^ALL PASS"
echo "== generated code"; grep "PASS\|FAIL\|RESTART\|THREW" "$out/tools-V2"
check "a build without the toolchain's last step fits one with it, and has the generated code in its place" tools-V2 "^ALL PASS"
check "a Burst method of a component" tools-CHANGED "^RESTART One.Twice(Int32) changed, and it implements IComponentData"
check "an ISystem" tools-CHANGED "^RESTART LoopSystem.OnUpdate(SystemState&) changed, and it implements ISystem"
check "a query in an ISystem" tools-CHANGED "^RESTART QuerySystem changed, and it implements ISystem"
[ "$(grep -c ^RESTART "$out/tools-CHANGED")" = 3 ] && echo "PASS and nothing else" || { echo "FAIL other than 3 reasons:"; grep ^RESTART "$out/tools-CHANGED"; failed=1; }
echo "== must be refused"
check "code of the mod's IMod" CHANGEDMOD "RESTART .*CaseMod"
check "a class that the mod keeps from startup" CHANGEDSESSION "RESTART .*Session"
check "a new component" NEWCOMPONENT "RESTART .* is new, and it implements IComponentData"
check "a new system in save files" NEWSAVED "RESTART .* is new in save files"
check "a type in the other DLL that a component uses" CHANGEDLIB "RESTART Side.* in CaseLib.dll, and Marker.Side uses it"
echo "== what a build leaves behind in the game"; cat "$out/left"; grep -q "^ALL PASS" "$out/left" || failed=1
echo "== where builds arrive"; cat "$out/folders"; grep -q "FAIL\|THREW" "$out/folders" && failed=1
[ $failed = 0 ] && echo "EVERYTHING PASSED" || echo "SOMETHING FAILED"
exit $failed
