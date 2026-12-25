#!/bin/bash
# Makes the package for nuget.org: builds the last commit from scratch, looks through the result, then installs it into a
# temporary folder and tries it there. Uploads nothing. How to publish it: docs/publishing.md
# Run it in Git Bash with the game closed. Needs the game, its modding toolchain and Rust. Takes about a minute.
cd "$(dirname "$0")/../.." || exit 1
here=$PWD
step() { echo; echo "== $1"; }
stop() { echo "STOPPED, no package: $1"; exit 1; }

[ -f "$CSII_MANAGEDPATH/Game.dll" ] || stop "the game's modding toolchain isn't set up (in the game: Options > Modding)"
command -v cargo > /dev/null || stop "Rust isn't installed (https://rustup.rs)"
tasklist | grep -qi "^Cities2" && stop "the game is running, and the test of cimworks dev would find that one"
# The game writes its version down when it starts, so after an update the file still has the old one.
[ "$CSII_USERDATAPATH/version" -nt "$CSII_MANAGEDPATH/Game.dll" ] || stop "start the game once, so that it writes down its version"
game=$(cut -d' ' -f1 "$CSII_USERDATAPATH/version")
commit=$(git rev-parse HEAD)

work=$(mktemp -d); trap 'cd /; rm -rf "$work"' EXIT
git clone -q . "$work/source" && cd "$work/source" && git checkout -q --detach "$commit" || exit 1
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' src/Cimworks/Cimworks.csproj)
package="bin/Cimworks.$version.nupkg"

step "Building $version from commit ${commit:0:7}, for game version $game"
cargo build -q --release --locked --manifest-path src/cimworks-logs/Cargo.toml || stop "the log viewer doesn't build"
dotnet pack src/Cimworks -c Release -o bin -nologo -v q \
	-p:PackageReleaseNotes="The hot reload loader in this version was made for Cities: Skylines II $game." || stop "it doesn't build"

step "Looking through the package"
unzip -q "$package" -d "$work/content"
# Everything that belongs in it, and nothing else: that also keeps out the game's files, which nobody may pass on.
diff <(sort <<X
Cimworks.nuspec
LICENSE
LICENSE-EXCEPTION.md
THIRD-PARTY-NOTICES.txt
nuget-readme.md
tools/net8.0/any/Cimworks.Hot.targets
tools/net8.0/any/Cimworks.Test.props
tools/net8.0/any/Cimworks.Test.targets
tools/net8.0/any/Cimworks.TestCity.dll
tools/net8.0/any/Cimworks.TestCity.pdb
tools/net8.0/any/Cimworks.TestCity.xml
tools/net8.0/any/Cimworks.TestRunner.dll
tools/net8.0/any/Cimworks.TestRunner.pdb
tools/net8.0/any/DotnetToolSettings.xml
tools/net8.0/any/HotReload.Loader.dll
tools/net8.0/any/cimworks-logs.exe
tools/net8.0/any/cimworks.deps.json
tools/net8.0/any/cimworks.dll
tools/net8.0/any/cimworks.pdb
tools/net8.0/any/cimworks.runtimeconfig.json
X
) <(cd "$work/content" && find . -type f ! -path './_rels/*' ! -path './package/*' ! -name '\[Content_Types\].xml' -printf '%P\n' | sort) \
	|| stop "it isn't what it should be (< is missing, > doesn't belong in it; pack.sh has the list)"
# Folders of this computer give away the Windows user name. They can be in a file with \, \\ or /, and as UTF-16. A .pdb has
# each part of a path on its own, after its length.
user=$(basename "$(cygpath -m "$USERPROFILE")"); length=$(printf %s "$user" | wc -c)
private=(-e ":/users/" -e "$(printf "\\x$(printf %02x "$length")")$user"
	-e "$(cygpath -m "$here")/" -e "$(cygpath -m "$work")/" -e "$(dirname "$(cygpath -m "$CSII_MANAGEDPATH")")/")
leaks=$(find "$work/content" -type f | while read -r file; do
	{ cat "$file"; tr -d '\0' < "$file"; } | tr '\\' '/' | tr -s '/' | grep -aiqF "${private[@]}" && echo "${file##*/}"
done)
[ -z "$leaks" ] || stop "a folder of this computer is in $(echo $leaks)"
echo "$(stat -c %s "$package") bytes: the right files, and none of them names a folder of this computer"

step "Installing it into a temporary folder and trying it"
# None of this may change the game's Mods folder, the installed tools or NuGet's cache.
listing() { find "$CSII_LOCALMODSPATH" ~/.dotnet/tools ~/.nuget/packages/cimworks* -type f -printf '%T+ %s %p\n' 2> /dev/null | sort; }
before=$(listing)
tools="$work/Jörg's tools" # installed tools are in the user's folder, and that can have such a name
dotnet tool install Cimworks --version "$version" --tool-path "$(cygpath -w "$tools")" --configfile src/Cimworks/from-source.config \
	> "$work/out" 2>&1 || { cat "$work/out"; stop "it can't be installed"; }
export CIMWORKS="$tools/cimworks.exe"
# try <what it shows> <text that has to be in the output> <command>
try() {
	"${@:3}" > "$work/out" 2>&1; local code=$?
	[ $code = 0 ] && grep -qF -- "$2" "$work/out" && echo "PASS $1" || { cat "$work/out"; stop "$1 (exit code $code)"; }
}
try "it runs, and has a loader for this game" "cimworks $version, hot reload loader for game version $game" "$CIMWORKS" --version
try "help" "cimworks dev" "$CIMWORKS" help
try "the log viewer" "cimworks logs" "$CIMWORKS" logs --help
[ -f "$CSII_USERDATAPATH/launcher-v2.sqlite" ] && try "the launcher's playsets" "Active playset: " "$CIMWORKS" mode
try "tests of a mod, without the game" " 0 failed" "$CIMWORKS" test samples/HotReload.ToyMod
try "hot reload, next to a stand-in for the game (tests/dev)" "ALL PASS" tests/dev/run.sh
[ "$(listing)" = "$before" ] && echo "PASS nothing is left behind" || { diff <(echo "$before") <(listing); stop "it left something behind"; }

mkdir -p "$here/bin" && cp "$package" "$here/bin/" && cd "$here" || exit 1
step "Done: $package. What to do with it: docs/publishing.md"
[ -z "$(git status --porcelain)" ] || echo "Not in it: your changes that aren't committed."
[ -n "$(git branch -r --contains "$commit")" ] || echo "Don't upload it yet: it says that its source is on GitHub, and commit ${commit:0:7} isn't there."
exit 0
