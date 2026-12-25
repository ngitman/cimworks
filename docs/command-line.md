[← Back to the README](../README.md)

# The cimworks command

- [Installing it](#installing-it)
- [Working on a mod](#working-on-a-mod)
- [Dev build or store copy](#dev-build-or-store-copy)
- [Following your mod's logs](#following-your-mods-logs)

`cimworks release`, which builds and uploads a mod, has [its own page](releasing.md), and so does `cimworks test`, which
[tests a mod without the game](testing.md).

## Installing it

You need the game's modding toolchain (in the game: Options > Modding) and the
[.NET SDK](https://dotnet.microsoft.com/download) 8 or later. In a terminal that you opened after installing them:

```powershell
git clone https://github.com/ngitman/cimworks.git
cd cimworks
dotnet pack src/Cimworks -o bin
dotnet tool install --global Cimworks --configfile src/Cimworks/from-source.config
```

The config file makes NuGet look only in `bin`, and never for a package of that name on the internet.

`cimworks` then works in any folder. `cimworks --version` says which version you have, and which version of the game its hot
reload loader was made for.

To update it, run `dotnet tool uninstall --global Cimworks`, get the new code, and run the last two commands again. The next
`cimworks dev` also updates the loader in the game's `Mods` folder. To remove it, uninstall it the same way, and delete
`HotReloadLoader` from `Mods`.

`cimworks logs` also needs its viewer, which has to be built [before you pack](#following-your-mods-logs).

Without installing it, `dotnet run --project src/Cimworks -- <command>` does the same from the repository's folder.

## Working on a mod

```powershell
cimworks dev            # in the mod's folder
cimworks dev C:\path\to\MyMod
```

Builds the mod, puts the hot reload loader into `Mods`, starts the game through Steam, and then swaps in every change you save.
[Hot reload for your mod](hot-reloadable-mods.md) has the details.

## Dev build or store copy

If your mod is published on Paradox Mods and you're subscribed to it, the game would load both your local build and
the store copy. `cimworks` keeps that straight:

```powershell
cimworks mode          # which copy of each local mod the game will load
cimworks mode store    # move your local builds (and the loader) to a stash: play the store versions
cimworks mode dev      # move them back
cimworks launch        # start the game through Steam
```

```
Active playset: Dev   other playsets: Default

Mod               Local build   Store copy (active playset)   Game loads
MyMod             in Mods       My Mod v5, disabled           local build
HotReloadLoader   in Mods       -                             local build
```

The store copy is switched off with a **playset**: create one (for example "Dev") with your published mods disabled,
and switch to it in the launcher or the game's Playsets menu before testing a dev build. `cimworks` reads your playsets
(from a copy of the launcher's database) but never changes them. It never deletes a build (an older stashed copy is
kept as `Name.yyyyMMdd-HHmmss`), and it refuses to move anything while the game is running.

If a local build and its store copy do load together, the loader shows an error in game at startup.

## Following your mod's logs

`cimworks logs` shows everything the game's logs say about your mod in one window, and adds new lines as they come:

- your mod's own logs: `MyMod.log` and any `MyMod.<something>.log`
- what the hot reloader says about your mod, and any trouble with the reloader itself
- errors in `Player.log` that name your mod, such as exceptions nobody caught

The viewer is a small Rust program, so build it once, before you [install `cimworks`](#installing-it). You need
[Rust](https://rustup.rs):

```powershell
cargo build --release --manifest-path src/cimworks-logs/Cargo.toml
```

Then start it before the game or while it runs. Ctrl+C stops it.

```powershell
cimworks logs          # the only local mod in your Mods folder
cimworks logs MyMod    # any mod, by the name of its log
```

```
20:40:02 [HotReload] Reloaded MyMod as MyMod.hot2 in 168 ms: stopped 11 system(s), 11 running; …
20:40:05 [MyMod.Mod] WARN No save data, starting fresh
         [SceneFlow] CRITICAL System update error during GameSimulation->WheelSystem: System.Exception: flat tire
      at MyMod.WheelSystem.OnUpdate () [0x00001] in WheelSystem.cs:12
    (the same 499 more times)
```

`Player.log` doesn't say when something happened, so its errors have no time.

| Option | What it does |
|---|---|
| `--lines <n>` | Shows this many of the latest entries first (default: 30), after up to as many warnings and errors from before those |
| `--once` | Stops after those instead of following |
| `--all-errors` | Shows every error in `Player.log` and from the reloader. Use it when something breaks and no error names your mod |

It only reads the logs, and never holds them open, so it doesn't get in the game's way.
