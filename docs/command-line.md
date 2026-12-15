[← Back to the README](../README.md)

# The cimworks command: dev build or store copy

If your mod is published on Paradox Mods and you're subscribed to it, the game would load both your local build and
the store copy. `cimworks` keeps that straight:

```powershell
dotnet run --project src/Cimworks -- mode          # which copy of each local mod the game will load
dotnet run --project src/Cimworks -- mode store    # move your local builds (and the loader) to a stash: play the store versions
dotnet run --project src/Cimworks -- mode dev      # move them back
dotnet run --project src/Cimworks -- launch        # start the game through Steam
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

`cimworks release` builds and uploads a mod: see [Releasing a mod](releasing.md).

To run it as plain `cimworks` from any folder, install it as a .NET tool:

```powershell
dotnet pack src/Cimworks -o bin
dotnet tool install --global Cimworks --add-source bin
```
