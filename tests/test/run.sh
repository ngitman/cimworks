#!/bin/bash
# Checks `cimworks test`. Needs the game's modding toolchain. Doesn't start the game. Takes less than a minute.
cd "$(dirname "$0")/../.." || exit 1
dotnet build src/Cimworks -nologo -v q | grep " error "
out=$(mktemp -d); trap 'rm -rf "$out"' EXIT
mkdir "$out/temp"
# what a test run has to leave alone: the game's Mods folder, and all of the projects but obj next to the tests
listing() { find "$(cygpath "$CSII_LOCALMODSPATH")" samples tests/test -path '*.Tests/obj' -prune -o -type f -printf '%T+ %s %p\n'; }
listing > "$out/before"

# run <name> <project>: keeps what the command prints, and its exit code
run() {
	TEMP="$out/temp" TMP="$out/temp" dotnet src/Cimworks/bin/Debug/net8.0/cimworks.dll test "$2" > "$out/$1" 2>&1
	echo "exit code $?" >> "$out/$1"
}

run sample samples/HotReload.ToyMod &
run none src/Cimworks &
{ # these share a project, so one after the other
	run good tests/test
	CASE=fail run fail tests/test
	CASE=crash run crash tests/test
	CASE=exit run exit tests/test
	CaseSymbol=BROKEN_BUILD run build tests/test
} &
wait

failed=0
report() { if [ "$1" = 0 ]; then echo "PASS $2"; else echo "FAIL $2"; failed=1; fi; }
# says <run> <text> <what it shows>
says() { grep -qF -- "$2" "$out/$1"; local missing=$?; report $missing "$3"; [ $missing = 0 ] || sed 's/^/     /' "$out/$1"; }
# at <file> <comment in a line>: file:line, as in a stack trace
at() { echo "$1:$(grep -n "// $2" "tests/test/${1//\\//}" | cut -d: -f1)"; }

says sample "2 passed, 0 failed" "the sample's tests pass"
says sample "exit code 0" "and the exit code says so"
says good " 0 failed" "jobs, generated code, components and folders work without the game"
says good "only the game can answer: UnityEngine.Time.get_deltaTime" "an answer that only the game has is reported"
says fail "4 failed" "each failing test is reported"
says fail "exit code 1" "and the exit code says so"
says fail "$(at 'CaseMod.Tests\Broken.cs' 'fails in an assertion')" "a failed assertion has its file and line"
says fail "$(at 'CaseMod\Systems.cs' 'throws in a system')" "an exception in the mod has its file and line"
says fail "$(at 'CaseMod\Systems.cs' 'throws in a job')" "an exception in a job has its file and line"
says fail "logged: [INFO]  still fine" "a failure comes with what the mod logged"
says crash "The process crashed while Broken.Crash ran" "a crash names its test"
says crash "exit code 1" "and isn't taken for a success"
says exit "The process ended while Broken.Exit ran" "a test can't end the run early without notice"
says exit "exit code 1" "and isn't taken for a success"
says build "error CS0029" "a build error is shown"
says build "exit code 1" "and the exit code says so"
says none "No tests for" "a project without tests is an error"
says none "exit code 1" "and the exit code says so"
left=$(ls -d "$out"/temp/cimworks-test-* 2> /dev/null)
[ -z "$left" ]; report $? "no temporary folder is left"
changed=$(listing | diff "$out/before" -)
[ -z "$changed" ]; report $? "the game's Mods folder and the projects are as before"
[ -z "$left$changed" ] || printf '%s\n' "$left" "$changed" | sed 's/^/     /'
exit $failed
