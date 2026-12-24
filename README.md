<p align="center">
  <img src="docs/images/banner.svg" alt="Cimworks: dev tools for Cities: Skylines II mods" width="100%">
</p>

<p align="center">
  <img src="https://img.shields.io/badge/status-experimental-FF8A3D" alt="Status: experimental">
  <img src="https://img.shields.io/badge/tested_on_game-1.7.0-34507C" alt="Tested on game version 1.7.0">
  <img src="https://img.shields.io/badge/platform-Windows_(Steam)-34507C" alt="Platform: Windows, Steam">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-GPLv3%2B_with_exception-1F5B45" alt="License: GPLv3 or later, with an exception"></a>
</p>

<p align="center">
  <a href="#quick-start">Quick start</a> ·
  <a href="docs/hot-reloadable-mods.md">Set up your mod</a> ·
  <a href="docs/command-line.md">Command line</a> ·
  <a href="docs/troubleshooting.md">Troubleshooting</a> ·
  <a href="docs/how-it-works.md">How it works</a> ·
  <a href="CONTRIBUTING.md">Contributing</a>
</p>

**Change your mod's C# code while Cities: Skylines II is running.** Rebuild, and the new version is swapped in with your city still open. No restart, no reloading the save.

```
Reloaded HotReloadToyMod.dll as HotReloadToyMod.hot2 in 524 ms: destroyed 3 system(s), created 4; … UI page kept
```

Normally the game loads each mod's DLL once, at startup, so every C# change means quitting, rebuilding and waiting for the game and your city to load again.

## What's inside

- 🔥 **Hot reloader.** Swaps your mod's systems and UI bindings in place, in about half a second for the sample mod. Your mod stays one project and one DLL.
- 💾 **Keeps your data.** Put `[KeepOnReload]` on a system and its data carries over into the new build.
- ↩️ **Rollback.** If a new build throws while starting, the last good one comes back and an error tells you why, with the file and line. A change that can't be swapped in is refused with the reason.
- 🔀 **The `cimworks` command.** Switches between your local build and the Paradox Mods copy of your mod, and launches the game through Steam.
- 📦 **Releases.** `cimworks release` checks and packages a mod, then [uploads it to Paradox Mods](docs/releasing.md) after you confirm. New: no real upload has gone through it yet.
- ✅ **Tests without the game.** `cimworks test` runs [tests of your mod's logic](docs/testing.md) in seconds, with no game to start and no city to load.
- 🧪 **Samples.** Tiny mods, under the MIT license, to try things out and copy from.
- 🎨 **UI hot swap (prototype).** [`cimworks-ui`](src/cimworks-ui/README.md) shows changes to your mod's JavaScript and CSS without reloading the game's UI page.

> [!WARNING]
> **Experimental, and for development only.** The loader reaches into private game internals, so a game update can break it (it checks for that and switches itself off). Never ship it to players or make your mod depend on it.

## Quick start

**You need:** Cities: Skylines II on Steam (Windows), and the [.NET SDK](https://dotnet.microsoft.com/download) 8 or
later. The projects compile against the game's own DLLs: from
`C:\Program Files (x86)\Steam\steamapps\common\Cities Skylines II\Cities2_Data\Managed` by default, or from
`CSII_MANAGEDPATH` if set (the official modding toolchain sets it).

1. **Get the code, and build the loader and the sample mod**

   ```powershell
   git clone https://github.com/ngitman/cimworks.git
   cd cimworks
   dotnet build src/HotReload.Loader
   dotnet build samples/HotReload.ToyMod
   ```

2. **Install both as local mods.** The game must be closed.

   ```powershell
   $mods = "$env:USERPROFILE\AppData\LocalLow\Colossal Order\Cities Skylines II\Mods"
   New-Item -ItemType Directory -Force "$mods\HotReloadLoader", "$mods\HotReloadToyMod" | Out-Null
   Copy-Item src/HotReload.Loader/bin/Debug/HotReload.Loader.dll, src/HotReload.Loader/bin/Debug/HotReload.Loader.pdb "$mods\HotReloadLoader"
   Copy-Item samples/HotReload.ToyMod/bin/V1/HotReloadToyMod.dll, samples/HotReload.ToyMod/bin/V1/HotReloadToyMod.pdb "$mods\HotReloadToyMod"
   ```

3. **Start the game through Steam** (starting `Cities2.exe` directly fails) and load a city.
   `Logs\HotReload.log` in the game's user-data folder should say `Watching …\cs2dev\hot for hot modules`.

4. **Swap in a changed version.** With the city open:

   ```powershell
   dotnet build samples/HotReload.ToyMod -p:Toy=V2 -p:HotDir="$env:LOCALAPPDATA\cs2dev\hot"
   ```

   The log shows V2 taking over:

   ```
   ToyMod V1: data system destroyed with 0 click(s)
   ToyMod V2: data system created in HotReloadToyMod.hot2; 0 marker(s) from before
   ToyMod V2: the new system runs
   ```

   `-p:Toy=FAIL` shows the rollback, and `-p:Toy=COMPONENT` a change that needs a restart.

To uninstall, delete `HotReloadLoader` and `HotReloadToyMod` from `Mods`, and the files in the hot folder. The sample saves
a number with your city; without the sample, the game skips it.

Next, [set up your own mod](docs/hot-reloadable-mods.md).

## Good to know

- **Your players never need this.** You ship your mod as usual; nothing in it refers to Cimworks.
- **Reloading a one-DLL mod is new.** It passed in-game tests with the sample mod and one full-size mod, including saving and loading. Other mods may still turn up problems.
- **Some things still need a restart:** component types, settings, localization and Harmony patches. [See the full list](docs/hot-reloadable-mods.md#what-reloads-and-what-doesnt).
- **Reloaded jobs run without Burst,** so measure performance in a normal build.

## Documentation

| Page | What's in it |
| --- | --- |
| [Make your mod hot-reloadable](docs/hot-reloadable-mods.md) | Setup, keeping data, what reloads and what doesn't, tips from a real mod |
| [The cimworks command](docs/command-line.md) | Switching between your dev build and the store copy, and following your mod's logs |
| [Releasing a mod](docs/releasing.md) | Checking, packaging and uploading to Paradox Mods |
| [Testing a mod without the game](docs/testing.md) | Your first test, reading the results, and what only the game can show |
| [Troubleshooting](docs/troubleshooting.md) | Common messages, plus folders, settings and logs |
| [How it works](docs/how-it-works.md) | What happens during a reload, and how rollback works |
| [Reloading a one-DLL mod](docs/one-dll.md) | How the loader does it, and what was tested |
| [cimworks-ui](src/cimworks-ui/README.md) | The UI hot swap prototype |
| [Contributing](CONTRIBUTING.md) | Reporting problems, sending changes, and the roadmap |
| [Spike findings](docs/spike-findings.md) | The original investigation into the game's code |

## License

- The loader (`src/HotReload.Loader`), `cimworks` (`src/Cimworks`), `cimworks-logs` (`src/cimworks-logs`), `cimworks-ui` (`src/cimworks-ui`), the tests and the docs: **GNU GPL v3 or later**
  ([LICENSE](LICENSE)), with an [additional permission](LICENSE-EXCEPTION.md) to combine them with Cities: Skylines II
  and its libraries. Changed versions you distribute must stay open under the same terms.
- `samples/`: **MIT** ([samples/LICENSE](samples/LICENSE)). Copy it into your own mods freely.
- Mods you build with these tools are yours to license however you like: they never reference the loader.

Not affiliated with Colossal Order or Paradox Interactive. Cities: Skylines II is their trademark.
