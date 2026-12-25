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
  <a href="docs/hot-reloadable-mods.md">Hot reload</a> ·
  <a href="docs/command-line.md">Command line</a> ·
  <a href="docs/troubleshooting.md">Troubleshooting</a> ·
  <a href="docs/how-it-works.md">How it works</a> ·
  <a href="CONTRIBUTING.md">Contributing</a>
</p>

**Change your mod's C# code while Cities: Skylines II is running.** Save a file, and the new version is swapped in with your city still open and your mod's data kept. No restart, no reloading the save.

```
> cimworks dev
21:14:03 Ready. Save a file to swap it in. R: start over with empty data, Q: stop
21:15:40 Reloaded MyMod (412 ms)
```

Normally the game loads each mod's DLL once, at startup, so every C# change means quitting, rebuilding and waiting for the game and your city to load again.

## What's inside

- 🔥 **Hot reloader.** Run `cimworks dev` in your mod's folder, and every change you save is built and swapped into the running game. Your mod stays as it is: nothing in its code or project is about hot reload.
- 💾 **Keeps your data.** What your systems hold carries over into the new build by itself, also when you change the classes it is made of.
- ↩️ **Rollback.** If a new build throws while starting, the last good one comes back and an error tells you why, with the file and line. A change that can't be swapped in is refused with the reason.
- 🔀 **Dev build or store copy.** `cimworks mode` switches between your local build and the Paradox Mods copy of your mod.
- 📦 **Releases.** `cimworks release` checks and packages a mod, then [uploads it to Paradox Mods](docs/releasing.md) after you confirm. New: no real upload has gone through it yet.
- ✅ **Tests without the game.** `cimworks test` runs [your mod's tests](docs/testing.md) in seconds, with no game to start. They can use the game's own systems, in a city that you describe in a small file, or in one of your saves.
- 🧪 **Samples.** Tiny mods, under the MIT license, to try things out and copy from.
- 🎨 **UI hot swap (prototype).** [`cimworks-ui`](src/cimworks-ui/README.md) shows changes to your mod's JavaScript and CSS without reloading the game's UI page.

> [!WARNING]
> **Experimental, and for development only.** The loader reaches into private game internals, so a game update can break it (it checks for that and switches itself off). Never ship it to players or make your mod depend on it.

## Quick start

**You need:** Cities: Skylines II on Steam (Windows), the game's modding toolchain (in the game: Options > Modding), and the
[.NET SDK](https://dotnet.microsoft.com/download) 8 or later.

1. **Install the `cimworks` command**, in a terminal that you opened after installing those:

   ```powershell
   git clone https://github.com/ngitman/cimworks.git
   cd cimworks
   dotnet pack src/Cimworks -o bin
   dotnet tool install --global Cimworks --configfile src/Cimworks/from-source.config
   ```

2. **Start it in a mod's folder**, with the game closed. That can be your own mod, or the sample:

   ```powershell
   cd samples/HotReload.ToyMod
   cimworks dev
   ```

   It builds the mod, puts it and the hot reload loader into the game's `Mods` folder, and starts the game through Steam.

3. **Load a city, change some code, and save.** The terminal says when the new version runs, and so does the game.

   To see what else can happen, change `V1` in the sample's `HotReloadToyMod.csproj`: `V2` is an ordinary change, `FAIL` shows
   the rollback, and `COMPONENT` is a change that needs a restart.

To uninstall, delete `HotReloadLoader` and `HotReloadToyMod` from
`%USERPROFILE%\AppData\LocalLow\Colossal Order\Cities Skylines II\Mods`, and run `dotnet tool uninstall --global Cimworks`.
The sample saves a number with your city; without the sample, the game skips it.

More about it: [Hot reload for your mod](docs/hot-reloadable-mods.md).

## Good to know

- **Your players never need this.** You ship your mod as usual; nothing in it refers to Cimworks.
- **It's new.** `cimworks dev`, keeping data by itself, and reloading a mod's other DLLs passed their in-game tests with the sample mod. A full-size mod reloaded too, but lost some of the data in its systems; that is fixed, and still has to be tried again in the game. Work on a copy of your save.
- **Some things still need a restart:** component types, settings, localization and Harmony patches. [See the full list](docs/hot-reloadable-mods.md#what-reloads-and-what-doesnt).
- **Reloaded jobs run without Burst,** so measure performance in a normal build.

## Documentation

| Page | What's in it |
| --- | --- |
| [Hot reload for your mod](docs/hot-reloadable-mods.md) | `cimworks dev`, what happens to your data, what reloads and what doesn't, tips from a real mod |
| [The cimworks command](docs/command-line.md) | Installing it, switching between your dev build and the store copy, and following your mod's logs |
| [Releasing a mod](docs/releasing.md) | Checking, packaging and uploading to Paradox Mods |
| [Testing a mod without the game](docs/testing.md) | Your first test, test cities, reading the results, and what only the game can show |
| [Troubleshooting](docs/troubleshooting.md) | Common messages, plus folders, settings and logs |
| [How it works](docs/how-it-works.md) | What happens during a reload, and how rollback works |
| [Reloading a whole mod](docs/one-dll.md) | How the loader does it, and what was tested |
| [cimworks-ui](src/cimworks-ui/README.md) | The UI hot swap prototype |
| [Contributing](CONTRIBUTING.md) | Reporting problems, sending changes, and the roadmap |
| [Spike findings](docs/spike-findings.md) | The original investigation into the game's code |

## License

- The loader (`src/HotReload.Loader`), `cimworks` (`src/Cimworks`, `src/Cimworks.TestRunner`, `src/Cimworks.TestCity`), `cimworks-logs` (`src/cimworks-logs`), `cimworks-ui` (`src/cimworks-ui`), the tests and the docs: **GNU GPL v3 or later**
  ([LICENSE](LICENSE)), with an [additional permission](LICENSE-EXCEPTION.md) to combine them with Cities: Skylines II
  and its libraries. Changed versions you distribute must stay open under the same terms.
- `samples/`: **MIT** ([samples/LICENSE](samples/LICENSE)). Copy it into your own mods freely.
- Mods you build with these tools are yours to license however you like: they never reference the loader.

Not affiliated with Colossal Order or Paradox Interactive. Cities: Skylines II is their trademark.
