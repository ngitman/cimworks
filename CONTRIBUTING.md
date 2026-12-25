# Contributing

Issues and pull requests are welcome, especially reports of which game versions work.

## Reporting a problem

Look through [Troubleshooting](docs/troubleshooting.md) first, then [open an issue](https://github.com/ngitman/cimworks/issues) with your game version, what `cimworks --version` says, what you did, and `HotReload.log`. Issues are public, so check the log for anything private before you attach it.

## Making a change

1. Build the projects. They need the game and its modding toolchain; without them, only `cimworks` itself builds, and has no
   loader to install:

   ```powershell
   dotnet build src/HotReload.Loader/HotReload.Loader.csproj
   dotnet build samples/HotReload.ToyModule
   dotnet build src/Cimworks
   ```

   `samples/HotReload.ToyMod` is an ordinary mod: building it also puts it into the game's `Mods` folder.

   The UI tool and the log viewer are written in Rust: `cargo test --manifest-path src/cimworks-ui/Cargo.toml`, and the
   same with `src/cimworks-logs`.

2. If you changed the loader, run `tests/one-dll/run.sh` in Git Bash. It runs on the game's own Mono runtime without
   starting the game, and needs the modding toolchain. Every line with `PASS` or `RESTART` is as it should be.
3. If you changed `cimworks dev`, run `tests/dev/run.sh` in Git Bash, with the game closed. It uses a stand-in for the game and
   a temporary folder.
4. If you changed `cimworks release`, run `dotnet run --project tests/release`. It needs Git but not the game, and can't
   upload anything.
5. If you changed `cimworks test`, run `tests/test/run.sh` in Git Bash. It needs the modding toolchain, but doesn't start the
   game. If you have saved cities, it also loads a small one, which takes 1 to 2 GB of memory. It only reads the file.
6. If you added a file or a library to `cimworks`, commit it and run `src/Cimworks/pack.sh` in Git Bash, with the game closed. It
   makes the package that people install, checks what is in it, and tries it in a temporary folder. It uploads nothing.
7. Then try it in the game with the sample mod, as in the [quick start](README.md#quick-start). In the mod's folder,
   `dotnet run --project ../../src/Cimworks -- dev` runs your version of the command. `HotReload.ToyModule` tests a separate
   hot module: build it with `-p:HotDir="$env:LOCALAPPDATA\cs2dev\hot"`.
8. Open a pull request that says what changed, why, and which game version you tested.

Please never commit the game's DLLs or other files from the game: the projects reference them from your own install.

For the maintainer: [publishing a new version](docs/publishing.md).

## Roadmap

Next up, roughly in order:

- trying `cimworks dev` in the game with a full-size mod once more
- comparing the test cities of `cimworks test` with the running game, then running a mod's checks in the game itself
  ([plan](docs/plan.md#test-mods-without-opening-the-game-first-probe-2026-12-22))
- settings and localization re-registration
- removing Harmony patches on reload
- GitHub releases and UI-only mods for `cimworks release`

Details and status: [docs/plan.md](docs/plan.md).
