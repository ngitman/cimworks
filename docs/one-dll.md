[← Back to the README](../README.md)

# Reloading a one-DLL mod

How the loader reloads an ordinary mod, and what has been tested. To set up a mod, see
[Make your mod hot-reloadable](hot-reloadable-mods.md).

**Status:** works in the game with a sample mod and with one full-size mod.

A mod stays one project and one DLL. The game loads it as usual. When a newer build of the same DLL lands in the hot
folder, the loader replaces the mod's systems, UI bindings and everything they use.

## What a mod author writes

Nothing is required. Optionally, one attribute, which the mod declares itself (it is matched by name, so there is no
Cimworks DLL to ship):

```csharp
internal sealed class KeepOnReloadAttribute : System.Attribute { }
```

- On a **system**, `[KeepOnReload]` carries its data into the new build. On a field or property, just that one. The code
  still reloads.
- On any **other class**, the class stays the one from startup: its data survives, and changing its code needs a restart.

The build that is running has to have the attribute for its data to be carried, so on a system it counts from the reload
after the one that adds it.

The build needs no change in the csproj: `Cimworks.Hot.targets` is passed on the command line, turns off the toolchain's
Burst and deploy steps with the toolchain's own switch (`NeedBuild`), and copies the result to the hot folder.

## How

1. `ModSplitter` finds the types that can't change ("pinned"): component types, the settings, the `IMod`, types derived
   from Unity objects, Harmony patches, `[KeepOnReload]` classes, and whatever types new code passes to them.
2. If one of those changed since startup, or the build adds a saved system, it says "needs a game restart" and why. The
   running version isn't touched.
3. Otherwise it takes them out of the new DLL, points every reference at the startup copy, and renames the rest.
4. The loader reads which systems `OnLoad` schedules from its code, without running it, and schedules the new ones the same
   way. A system that `OnLoad` had skipped behind an `if` stays skipped.
5. Systems saved with the city can be reloaded: while one is running, the loader gives its startup name to the save file
   (`SavedSystems`).
6. If the new build throws, the previous one starts again. Deleting the DLL from the hot folder goes back to startup.

## What still needs a restart

- A new or changed component, buffer or shared component; a new saved system.
- Any change to the settings class, or to the `IMod` beyond which systems it schedules.
- Changed Harmony patches, unmanaged systems (`ISystem`), `[KeepOnReload]` classes.
- Other DLLs of the mod, such as a separate model library. The loader doesn't notice such a change yet.
- Localization text, which the game read at startup. The loader doesn't notice that either.
- A phase in `UpdateAt` that isn't a constant is refused with a message.

Reloaded jobs run as managed code, not Burst, as with separate hot modules.

## Checked

`tests/one-dll/run.sh` runs on the game's own Mono runtime (6.13.0), without starting the game: private and internal
members, static data, events, nested and compiler-made types, async, iterators, generics and jobs over pinned types, and
the four changes that must be refused. A control run without the access switch fails, as it should.

Election Atlas v1.0.4, from before its split: only `Mod` and `Setting` are pinned. Every one of 1,693 references resolves,
all 667 methods compile, and `ElectionSystem`'s data carries over. A DLL that went through the official toolchain also
splits cleanly.

`samples/HotReload.ToyMod` is a whole mod in one DLL for the test in the game. It has carried data, a component used in a
job, data saved with the city and UI bindings, and builds in four versions: `V1`, `V2`, `FAIL` (must go back) and
`COMPONENT` (must ask for a restart). Outside the game, `V2` and `FAIL` split cleanly and `COMPONENT` is refused.
`samples/HotReload.ToyUi` shows its values.

## In the game

First run, 2026-12-13, with the sample mod in a loaded city:

- `V2` replaced `V1` in 524 ms: carried data, the job over a startup component, the added system and the bindings all work,
  and the UI page wasn't reloaded.
- `FAIL` went back to `V2` with its data, and the popup named `ToyMod.cs:151`. `COMPONENT` was refused.
- `ToyUi` swapped without a page reload, and an error in it stayed inside the badge.
- Saving while `V2` ran wrote the data.
- **Loading a city after `FAIL` stopped with an error.** The system that failed to start was still subscribed to the game's
  load events. Fixed in `GameEvents`, for separate hot modules too.

Second run, 2026-12-14, with that fix:

- The save written by `V2` loaded in a fresh start with the original `V1`, before any reload, with its data.
- `V2`, then `FAIL`, then save, then load in the same session: no error, and the data was there.

Third run, 2026-12-14, with a full-size mod as one DLL in a loaded city:

- The first reload of the session threw in an `OnCreate`. The popup named the file and line, and the previous version came
  back with its data and kept working.
- Four reloads then succeeded, in 168 to 348 ms. Every binding came back each time, and the UI page was kept.
- Open panels stayed as they were, and the mod's section in the selected-object panel appeared once.
- Work that was under way when the reload came carried on, or started again and finished.
- Saving and loading after the reloads kept the data. The same save then loaded in a fresh start with the loader removed.

**Not checked in the game:** deleting the DLL from the hot folder to go back to startup.
