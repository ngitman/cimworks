#!/bin/bash
# Checks `cimworks test`. Needs the game's modding toolchain. Doesn't start the game. Takes less than a minute.
# If a city was saved in the game on this PC, it loads the smallest one, up to 100 MB. That needs 1 to 2 GB of memory.
cd "$(dirname "$0")/../.." || exit 1
dotnet build src/Cimworks -nologo -v q | grep " error "
out=$(mktemp -d); trap 'rm -rf "$out"' EXIT
mkdir "$out/temp"
# what a test run has to leave alone: the game's Mods folder, and all of the projects but obj next to the tests
listing() { find "$(cygpath "$CSII_LOCALMODSPATH")" samples tests/test -path '*.Tests/obj' -prune -o -type f -printf '%T+ %s %p\n'; }
listing > "$out/before"

# run <name> <project> [options]: keeps what the command prints, and its exit code
run() {
	TEMP="$out/temp" TMP="$out/temp" dotnet src/Cimworks/bin/Debug/net8.0/cimworks.dll test "${@:2}" > "$out/$1" 2>&1
	echo "exit code $?" >> "$out/$1"
}

run sample samples/HotReload.ToyMod &
run none src/Cimworks &
{ # these share a project, so one after the other
	run good tests/test
	CASE=fail run fail tests/test --only Broken
	CASE=crash run crash tests/test --only Broken.Crash
	CASE=nonsense run nonsense tests/test --only Broken.CrashInGame
	CASE=exit run exit tests/test --only Broken.Exit
	CaseSymbol=BROKEN_BUILD run build tests/test
} &
{ # and this one has a copy, in which the mod's folder is a repository of its own
	mkdir "$out/copy"
	(cd tests/test && tar cf - --exclude=obj --exclude=bin .) | tar xf - -C "$out/copy"
	git init -q "$out/copy/CaseMod"
	save=$(find "$(cygpath "$CSII_USERDATAPATH")/Saves" -name '*.cok' -size -100M -printf '%s %f\n' 2> /dev/null | sort -n | head -1 | cut -d' ' -f2-)
	[ -z "$save" ] || export SAVE="${save%.cok}"
	run save "$out/copy/CaseMod" --only CityTests
	[ -z "$save" ] || touch "$out/has-save"
} &
wait

failed=0
report() { if [ "$1" = 0 ]; then echo "PASS $2"; else echo "FAIL $2"; failed=1; fi; }
# says <run> <text> <what it shows>
says() { grep -qF -- "$2" "$out/$1"; local missing=$?; report $missing "$3"; [ $missing = 0 ] || sed 's/^/     /' "$out/$1"; }
# at <file> <comment in a line>: file:line, as in a stack trace
at() { echo "$1:$(grep -n "// $2" "tests/test/${1//\\//}" | cut -d: -f1)"; }

says sample "3 passed, 0 failed" "the sample's tests pass"
says sample "exit code 0" "and the exit code says so"
says good " 0 failed, 1 skipped" "jobs, generated code, components, folders and test cities work without the game"
says good "SKIP CityTests.IsSkippedWithoutItsSave" "a saved city that isn't on this PC is no failure"
says good "only the game can answer: UnityEngine.Time.get_deltaTime" "an answer that only the game has is reported"
says fail "5 failed" "each failing test is reported"
says fail "exit code 1" "and the exit code says so"
says fail "$(at 'CaseMod.Tests\Broken.cs' 'fails in an assertion')" "a failed assertion has its file and line"
says fail "$(at 'CaseMod\Systems.cs' 'throws in a system')" "an exception in the mod has its file and line"
says fail "$(at 'CaseMod\Systems.cs' 'throws in a job')" "an exception in a job has its file and line"
says fail "3 times: InvalidOperationException: broken system" "a system that fails in a city fails the test, too"
says fail "logged: [INFO]  still fine" "a failure comes with what the mod logged"
says crash "The process crashed while Broken.Crash ran" "a crash names its test"
says crash "$(at 'CaseMod\Systems.cs' 'writes behind the array')" "and the line that writes one element too far"
says crash "exit code 1" "and isn't taken for a success"
says nonsense "The process crashed while Broken.CrashInGame ran" "a crash in the game's machine code names its test"
says nonsense "at Game.Simulation.CountHouseholdDataSystem.ApplyValidCitizenJob" "and the job"
says exit "The process ended while Broken.Exit ran" "a test can't end the run early without notice"
says exit "exit code 1" "and isn't taken for a success"
says build "error CS0029" "a build error is shown"
says build "exit code 1" "and the exit code says so"
says save "6 passed, 0 failed, 1 skipped" "tests next to a mod with a repository of its own are found$([ ! -e "$out/has-save" ] || echo ", and a city that was saved in the game loads")"
harbour=$(grep "^Harbour is" "$out/good"); [ -n "$harbour" ] && [ "$harbour" = "$(grep "^Harbour is" "$out/save")" ]
report $? "a city that was saved and loaded is the same in every run"
says none "No tests for" "a project without tests is an error"
says none "exit code 1" "and the exit code says so"
left=$(ls -d "$out"/temp/cimworks-test-* 2> /dev/null)
[ -z "$left" ]; report $? "no temporary folder is left"
changed=$(listing | diff "$out/before" -)
[ -z "$changed" ]; report $? "the game's Mods folder and the projects are as before"
[ -z "$left$changed" ] || printf '%s\n' "$left" "$changed" | sed 's/^/     /'
exit $failed
