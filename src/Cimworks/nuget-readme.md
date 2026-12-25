# Cimworks

**Change your mod's C# code while Cities: Skylines II is running.** Save a file, and the new version is swapped in with your
city still open and your mod's data kept. Cimworks also tests a mod without the game, follows its logs, and releases it.

## Install

You need Windows, the game on Steam, its modding toolchain (in the game: Options > Modding) and the
[.NET SDK](https://dotnet.microsoft.com/download) 8 or later.

```
dotnet tool install --global Cimworks
```

## Start

In your mod's folder, with the game closed:

```
cimworks dev
```

It builds the mod, puts the hot reload loader into the game's `Mods` folder, and starts the game through Steam. Load a city,
change some code, and save.

| Command | What it does |
| --- | --- |
| `cimworks dev` | swaps every change you save into the running game |
| `cimworks test` | runs your mod's tests without the game |
| `cimworks logs` | follows your mod's logs and errors |
| `cimworks mode` | switches between your local build and the Paradox Mods copy of your mod |
| `cimworks release` | checks and packages a mod, and uploads it to Paradox Mods after you confirm |
| `cimworks help` | shows all options |

Your mod stays an ordinary mod: nothing in its code or project is about Cimworks, and your players never need it.

**Experimental, and for development only.** The loader reaches into private game internals, so a game update can break it. The
release notes on this page say which game version it was built for. Work on a copy of your save.

## Update and remove

```
dotnet tool update --global Cimworks
dotnet tool uninstall --global Cimworks
```

After removing it, also delete `HotReloadLoader` from the game's `Mods` folder.

## More

[Documentation](https://github.com/ngitman/cimworks#documentation) ·
[Troubleshooting](https://github.com/ngitman/cimworks/blob/main/docs/troubleshooting.md) ·
[Report a problem](https://github.com/ngitman/cimworks/issues) ·
[Source code](https://github.com/ngitman/cimworks)

GNU GPL v3 or later, with an additional permission to combine it with the game and its libraries. Mods you build with it are
yours to license however you like.

Not affiliated with Colossal Order or Paradox Interactive. Cities: Skylines II is their trademark.
