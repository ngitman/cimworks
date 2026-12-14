# Contributing

Issues and pull requests are welcome, especially reports of which game versions work.

## Reporting a problem

Look through [Troubleshooting](docs/troubleshooting.md) first, then [open an issue](https://github.com/ngitman/cimworks/issues) with your game version, what you did, and `HotReload.log`. Issues are public, so check the log for anything private before you attach it.

## Making a change

1. Build the projects. They need the game installed, except `cimworks`:

   ```powershell
   dotnet build src/HotReload.Loader/HotReload.Loader.csproj
   dotnet build samples/HotReload.ToyMod
   dotnet build samples/HotReload.ToyModule
   dotnet build src/Cimworks
   ```

   The UI tool is written in Rust: `cargo test --manifest-path src/cimworks-ui/Cargo.toml`.

2. If you changed the loader, run `tests/one-dll/run.sh` in Git Bash. It runs on the game's own Mono runtime without
   starting the game, and needs `CSII_MANAGEDPATH`. Every line with `PASS` or `RESTART` is as it should be.
3. Then try it in the game with the sample mod, as in the [quick start](README.md#quick-start). `HotReload.ToyModule` tests
   a separate hot module in the same way.
4. Open a pull request that says what changed, why, and which game version you tested.

Please never commit the game's DLLs or other files from the game: the projects reference them from your own install.

## Roadmap

Next up, roughly in order:

- one-DLL reloading with a full-size mod, and noticing changes in a mod's other DLLs
- several hot DLLs that reference each other
- settings and localization re-registration
- removing Harmony patches on reload
- growing the `cimworks` command: logs, smoke tests and a new-mod template, then release checks, packaging and upload

Details and status: [docs/plan.md](docs/plan.md).
