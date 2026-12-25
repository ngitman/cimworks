#!/bin/bash
# `cimworks dev` against a stand-in for the game. Needs CSII_MANAGEDPATH, which the game's modding toolchain sets.
# Doesn't start the game, and works in a temporary folder instead of the game's Mods folder.
# CIMWORKS=<path of cimworks.exe> tests an installed copy.
cd "$(dirname "$0")" || exit 1
cimworks="${CIMWORKS:-$PWD/../../src/Cimworks/bin/Debug/net8.0/cimworks.exe}"
managed="${CSII_MANAGEDPATH//\\//}"
if tasklist 2>/dev/null | grep -qi "^Cities2"; then echo "Close the game first: cimworks dev would find that one."; exit 1; fi
dotnet build StandIn -nologo -v q | grep " error " & { [ -n "$CIMWORKS" ] || dotnet build ../../src/Cimworks -nologo -v q | grep " error "; } & wait
work=$(mktemp -d); w=$(cygpath -m "$work"); failed=0
dev=""
trap '' PIPE # cimworks may be gone already when the clean-up tells it to stop
trap 'touch "$work/started/crash"; [ -n "$dev" ] && { printf qq >&3 2>/dev/null; exec 3>&-; wait $dev; }; wait; rm -rf "$work"' EXIT
pass() { echo "PASS $1"; }; fail() { echo "FAIL $1"; failed=1; }

mkdir -p "$work"/{My\ mod/Properties,Core,Mods,started}
cp ../../Directory.Build.props "$work/"
echo '<Publish><ModId Value="" /><DisplayName Value="x" /></Publish>' > "$work/My mod/Properties/PublishConfiguration.xml"
cat > "$work/Core/Core.csproj" <<X
<Project Sdk="Microsoft.NET.Sdk"></Project>
X
cat > "$work/My mod/MyMod.csproj" <<X
<Project Sdk="Microsoft.NET.Sdk">
	<PropertyGroup><ModTargetsFile>stand-in</ModTargetsFile></PropertyGroup>
	<ItemGroup><ProjectReference Include="../Core/Core.csproj" /></ItemGroup>
	<Target Name="BuildGetFullPaths" BeforeTargets="BeforeBuild"><PropertyGroup><NeedBuild>true</NeedBuild></PropertyGroup></Target>
	<!-- A build that is just done when the game quits. -->
	<Target Name="Hold" AfterTargets="CimworksCopyToHotDir" Condition="Exists('$w/started/hold')">
		<Exec Command="powershell -NoProfile -Command &quot;while (Test-Path '\$(HotDir)') { Start-Sleep -Milliseconds 50 }&quot;" />
	</Target>
	<Target Name="DeployWIP" AfterTargets="AfterBuild" Condition="'\$(NeedBuild)' And '\$(LocalModsPath)' != ''">
		<ItemGroup><FilesToDeploy Include="\$(OutDir)\**\*.*" /></ItemGroup>
		<Copy SourceFiles="@(FilesToDeploy)" DestinationFolder="\$(LocalModsPath)/\$(TargetName)" />
	</Target>
</Project>
X
echo 'namespace Core { public static class Rules { public static int Score() => 1; } }' > "$work/Core/Rules.cs"
cat > "$work/My mod/Mod.cs" <<X
using Game; using Game.Modding; using Unity.Entities;
namespace My {
  public sealed class Mod : IMod { public void OnLoad(UpdateSystem u) => u.UpdateAt<ScoreSystem>(SystemUpdatePhase.GameSimulation); public void OnDispose() { } }
  public struct Marker : IComponentData { public int Value; }
  public partial class ScoreSystem : GameSystemBase { protected override void OnUpdate() { int x = Core.Rules.Score() + new Marker { Value = 1 }.Value; } }
}
X
dotnet build "$w/My mod/MyMod.csproj" -p:LocalModsPath="$w/Mods" -c Debug -nologo -v q -clp:NoSummary | grep " error "
cp "$work"/Mods/MyMod/* "$work/started/"; before=$(md5sum "$work"/Mods/MyMod/*.dll)

start() {
  rm -f "$work"/started/{crash,quit}; : > "$work/dev.txt"; seen=0
  StandIn/bin/Debug/net8.0/Cities2.exe "$managed" "$w/started" MyMod > "$work/game.txt" 2>&1 &
  sleep 1; inbox=$(cygpath "$(tr -d '\r' < "$work/game.txt" | head -1)")
  exec 3> >(cd "$work/My mod" && exec "$cimworks" --user-data "$w" dev > "$work/dev.txt" 2>&1); dev=$!
}
# Waits for a line that wasn't there before.
expect() {
  for _ in $(seq 150); do
    if tail -n +$((seen + 1)) "$work/dev.txt" 2>/dev/null | tr -d '\r' | grep -q -- "$2"; then pass "$1"; sleep 0.2; seen=$(wc -l < "$work/dev.txt"); return; fi
    sleep 0.1
  done
  # What follows builds on it.
  echo "FAIL $1: no '$2' in:"; tail -n +$((seen + 1)) "$work/dev.txt"; cat "$work/game.txt"; exit 1
}
# MSBuild writes its DLLs to bin, and the compiler alone doesn't.
bin() { md5sum "$work"/*/bin/Debug/*.dll; }
quick() { [ "$(bin)" = "$whole" ] && pass "$1 without MSBuild" || fail "MSBuild ran for: $1"; }
whole() { [ "$(bin)" != "$whole" ] && pass "$1 with MSBuild" || fail "MSBuild didn't run for: $1"; whole=$(bin); }

echo "9.9.9f9 (1.2) [3.4]" > "$work/version" # the game writes this when it starts
start; expect "a running game gets the code at once" "Swapped MyMod$"; whole=$(bin)
grep -q "Your game is version 9.9.9f9, but this cimworks was made for [1-9]" "$work/dev.txt" && pass "it says when the loader is for another version of the game" || fail "$(cat "$work/dev.txt")"
sed -i 's/=> 1/=> 2/' "$work/Core/Rules.cs"; expect "a change in the other DLL swaps both" "Swapped Core+MyMod$"
sed -i 's/=> 2/=> oops/' "$work/Core/Rules.cs"; expect "compile error, with a short path" " Core.Rules.cs(1,.*error CS0103"
sed -i 's/=> oops/=> 3/' "$work/Core/Rules.cs"; expect "fixed" "Swapped Core+MyMod$"
sed -i 's/public int Value;/public int Value, More;/' "$work/My mod/Mod.cs"; expect "a component that changed is refused" "restart: Marker.More is new, and it implements IComponentData$"
sed -i 's/public int Value, More;/public int Value;/' "$work/My mod/Mod.cs"; expect "and swaps again when it is changed back" "Swapped Core+MyMod$"
quick "all of that"
printf r >&3; expect "R starts over" "Swapped Core+MyMod from scratch"; whole "R"

# Anything but a change in the code. The code always changes just before, and doesn't build without the other change.
sed -i 's/=> 3/=> More.Of/' "$work/Core/Rules.cs"
echo 'namespace Core { public static class More { public const int Of = 6; } }' > "$work/Core/New file.cs"; expect "a new file" "Swapped Core+MyMod$"; whole "a new file"
sed -i 's/{ int x = /{ const byte left = Core.More.Of - 5; int x = left + /' "$work/My mod/Mod.cs"; expect "the mod uses a constant of the other DLL" "Swapped Core+MyMod$"
sed -i 's/Of = 6/Of = 4/' "$work/Core/New file.cs"; expect "a change of that constant reaches the mod" " My mod.Mod.cs(.*error CS0031"
sed -i 's/Of = 4/Of = 7/' "$work/Core/New file.cs"; expect "fixed" "Swapped Core+MyMod$"; quick "a change in the new file"
constant() { sed -i "1i #if !$1\n\#error no $1\n#endif" "$work/Core/Rules.cs"; sed -i "s#</Project>#<PropertyGroup><DefineConstants>\$(DefineConstants);$1</DefineConstants></PropertyGroup></Project>#" "$2"; }
constant PROJECT "$work/Core/Core.csproj"; expect "a changed project" "Swapped Core+MyMod$"; whole "a changed project"
constant ABOVE "$work/Directory.Build.props"; expect "changed settings in the folder above" "Swapped Core+MyMod$"; whole "changed settings"
rm "$work/Core/New file.cs"; expect "a file that is gone" "error CS0103"
sed -i 's/=> More.Of/=> 7/' "$work/Core/Rules.cs"; sed -i 's/Core.More.Of - 5/2/' "$work/My mod/Mod.cs"; expect "fixed" "Swapped Core+MyMod$"; whole "a file that is gone"
sed -i 's/=> 7;/=> 8; public static void Latest() { }/' "$work/Core/Rules.cs"; expect "the last change" "Swapped Core+MyMod$"; quick "the last change"
touch "$work/Core/Rules.cs"; sleep 2.5
[ "$(wc -l < "$work/dev.txt")" = "$seen" ] && pass "a file that was only touched does nothing, and builds don't trigger builds" || { fail "extra output:"; tail -n +$((seen + 1)) "$work/dev.txt"; }
[ "$(md5sum "$work"/Mods/MyMod/*.dll)" = "$before" ] && pass "the Mods folder is left alone while the game runs" || fail "Mods folder changed"
[ -z "$(ls "$inbox")" ] && pass "no builds are left in the game's folder" || fail "left: $(ls "$inbox")"
[ -d "$inbox" ] || fail "the game's folder is gone too early"
touch "$work/started/crash"; expect "after the game is gone, a normal build" "S: start the game again"
[ -d "$inbox" ] && fail "the game's folder is still there" || pass "the game's folder is gone, though it crashed"
grep -aq Latest "$work/Mods/MyMod/Core.dll" && pass "and the Mods folder has the latest code" || fail "Mods folder is old"
printf q >&3; sleep 0.5

# A step of its own that changes the DLL after the compile, as tools that merge or rewrite DLLs do.
sed -i 's#</Project>#<Target Name="Weave" AfterTargets="CoreCompile"><Exec Command="echo.>>\&quot;@(IntermediateAssembly->\x27%(FullPath)\x27)\&quot;" /></Target></Project>#' "$work/My mod/MyMod.csproj"
"$cimworks" --version | tr -d '\r' | sed 's/.*game version //' > "$work/version"
start; expect "a mod that changed since the game started" "Swapped"
grep -q "Your game is version" "$work/dev.txt" && fail "$(cat "$work/dev.txt")" || pass "and nothing when it is the right one"
grep -q "alone makes a different DLL" "$work/dev.txt" && pass "a build that does more than compile is noticed" || fail "$(cat "$work/dev.txt")"
whole=$(bin); sed -i 's/=> 8/=> 9/' "$work/Core/Rules.cs"; expect "a change in it" "Swapped Core+MyMod$"; whole "a change in it"
[ "$(grep -c "alone makes" "$work/dev.txt")" = 1 ] || fail "said more than once: $(cat "$work/dev.txt")"
touch "$work/started/hold"; sed -i 's/=> 9/=> 10/' "$work/Core/Rules.cs"
until ls "$inbox"/*.tmp/MyMod.dll > /dev/null 2>&1; do sleep 0.1; done; touch "$work/started/quit"
expect "the game quits while a build is on its way" "The game closed. Building normally"
tail -n +2 "$work/dev.txt" | grep -q "didn't get\|doesn't build\|Exception" && fail "$(cat "$work/dev.txt")" || pass "without a wrong error"
rm "$work/started/hold"; expect "and the Mods folder gets that code" "S: start the game again"
[ -d "$inbox" ] && fail "the game's folder is there again" || pass "nothing is left of the game's folder"
printf q >&3; sleep 0.5

# The game is closed now, so cimworks dev would start it after a normal build. This code never builds, so it stops before that.
sed -i 's/=> 10/=> oops/' "$work/Core/Rules.cs"
closed() { printf q | "$cimworks" --user-data "$w" dev "$w/My mod" 2>&1 | tr -d '\r' > "$work/closed.txt"; }
loaders() { (cd "$work/Mods" && find . -name "HotReload.Loader.dll" -size +50k | tr '\n' ' '); }
closed; grep -q "Put the hot reload loader into" "$work/closed.txt" && [ "$(loaders)" = "./HotReloadLoader/HotReload.Loader.dll " ] && pass "the loader is put into Mods" || fail "loader: $(loaders) $(cat "$work/closed.txt")"
grep -q "It doesn't build" "$work/closed.txt" && ! grep -q "Starting the game" "$work/closed.txt" && pass "the game isn't started with a mod that doesn't build" || fail "$(cat "$work/closed.txt")"
mv "$work/Mods/HotReloadLoader" "$work/Mods/Mine"; echo old > "$work/Mods/Mine/HotReload.Loader.dll"
closed; [ "$(loaders)" = "./Mine/HotReload.Loader.dll " ] && pass "an older loader is replaced where it is" || fail "loader: $(loaders) $(cat "$work/closed.txt")"
closed; grep -q "Put the" "$work/closed.txt" && fail "copied again" || pass "and then left alone"
[ $failed = 0 ] && echo "ALL PASS" || { echo FAILED; cat "$work/dev.txt" "$work/game.txt"; }
exit $failed
