[← Back to the README](../README.md)

# Reloading a whole mod

How the loader reloads an ordinary mod, and what has been tested. To use it, see
[Hot reload for your mod](hot-reloadable-mods.md).

**Status:** works in the game with a sample mod. The first version, for the mod's main DLL and with marked data, also did with
one full-size mod. The current version takes the mod's other DLLs too and keeps data by itself. In its first try with a
full-size mod in the game, part of the data was lost. That is fixed and passes outside the game; the game is next.

A mod stays what its author made: one project or several, loaded by the game as usual. When a newer build arrives, the
loader replaces the mod's systems, UI bindings and everything they use.

## What a mod author writes

Nothing. Data is kept by default, and C#'s own `[NonSerialized]` on a field makes it start over.

`[KeepOnReload]`, which the first version needed, still works. It is matched by name, so there is no Cimworks DLL to
reference.

- On a field or property of a **system**, only the marked ones are kept. On the system itself, its data is kept without
  checking whether something it had made for itself is missing (see below).
- On any **other class**, the class stays the one from startup, and changing its code needs a restart.

The csproj doesn't change either: `Cimworks.Hot.targets` is passed on the command line, turns off the toolchain's post
processor and its deploy step with the toolchain's own switch (`NeedBuild`), and copies the DLLs of the mod and of the
projects it references. It also notes how they were compiled, for [quick builds](how-it-works.md#quick-builds).

## How

1. `ModDlls` picks the DLLs to replace: the mod's own, every other one that differs from startup, and those that use one of
   these. The rest keep running.
2. `ModSplitter` finds the types that can't change ("pinned"): component types, the settings, the `IMod`, types derived
   from Unity objects, Harmony patches, `[KeepOnReload]` classes, and whatever types new code passes to them.
3. If one of those changed since startup, or the build adds a saved system, it says "needs a game restart" and why. The
   running version isn't touched. What the toolchain adds to a normal build doesn't count as a change, nor do generated names
   that depend on a line number.
4. Otherwise it points every reference to a pinned type at the startup copy, renames the DLLs, takes the pinned types out of
   them, and checks that every reference between them and to the game still finds its target. It also moves the code that
   Unity's source generators wrote for `SystemAPI`, `IJobEntity` and `Entities.ForEach` to where it belongs. In a normal build
   the toolchain's post processor does that, but it takes longer than the rest of the build, so hot builds leave it out.
5. The loader reads which systems `OnLoad` schedules from its code, without running it, and schedules the new ones the same
   way. A system that `OnLoad` had skipped behind an `if` stays skipped.
6. Systems saved with the city can be reloaded: while one is running, the loader gives its startup name to the save file
   (`SavedSystems`).
7. If the new build throws, the previous one starts again, with its data. In the hot folder, deleting the DLL goes back to
   startup.
8. What the game still has of the replaced build is taken out (`LeftBehind`, `UiHandlers`), and a minute later its static
   fields are cleared (`EndedBuilds`). [Why](how-it-works.md#what-stays-in-memory).

## How data is kept

`StateCarrier` reads the data before the old systems are destroyed, and `DataCopier` writes it into the new build:

- An object whose class was replaced becomes an object of the new class, field by field. What the reload didn't touch is
  handed over as it is, and an object that two others share is still shared. A field that is new in a class gets its first
  value from the class's constructor, if that takes no arguments.
- .NET's collections are filled again, and its plain classes, such as read-only views, `Lazy` and tuples, are rebuilt like
  the mod's own.
- A value is carried whole or not at all. If one part of it can't be, such as a callback into the old code, all of it starts
  over, and the message names the part.
- If `OnCreate` has made an object that has events, the data goes into that one, so the handlers it just got stay.
- Work in a `Task` goes on in the old code. Its result is brought over when it's done.
- Many systems empty their lists in `OnDestroy` or when a city is loaded. The contents are remembered and put back (`Snapshot`),
  or a reload would keep a "ready" flag and an empty list.
- Static fields are written before any new code runs, because `OnLoad` isn't run again and may have set them.
- A field whose first value is written differently in the new code takes the new value (`FieldInitializers` compares the
  two builds, lambdas included).
- Something a system makes for itself, such as native memory, is never carried. If the new system is still without it after
  `OnCreate` and the replayed load event, none of its data is written: a kept flag could say that the memory is there, and
  code that trusts it could crash the game.

## What still needs a restart

- A new or changed component, buffer or shared component; a new saved system.
- Any change to the settings class, or to the `IMod` beyond which systems it schedules.
- Changed Harmony patches, unmanaged systems (`ISystem`), `[KeepOnReload]` classes.
- Localization text, attributes on the settings, and DLLs from packages. The loader doesn't notice such a change.
- A phase in `UpdateAt` that isn't a constant is refused with a message.

Reloaded jobs run as managed code, not Burst, as with separate hot modules.

## Checked outside the game

`tests/one-dll/run.sh` runs on the game's own Mono runtime (6.13.0), without starting the game, on a small mod with two DLLs:

- the code: private and internal members, static data, events, nested and compiler-made types, async, iterators, generics
  and jobs over pinned types, across both DLLs
- the data: changed classes, enums and structs, shared objects, read-only views, linked lists, `Lazy`, objects with events,
  dictionaries with their own rule for equal keys, running tasks, changed first values, `[NonSerialized]`, lists that
  `OnDestroy` or the load event empties, native memory that is missing afterwards
- a build in which only the mod's own DLL changed, and five changes that must be refused
- a mod from the official toolchain with everything that Unity's generators and the post processor add code for, built
  normally and as a hot build: only real changes need a restart, and the generated code is where it belongs. That this code
  also runs was tried once, with the sample and with the mod in `tests/test`
- what a build leaves behind, with the game's own classes: event handlers, tools, panel sections, functions that the game calls
  every frame, the UI library's handlers, static data, and native memory that `OnDestroy` forgot
- the folders that builds arrive in

`tests/dev/run.sh` runs the real `cimworks dev` against a stand-in for the game: a change in either DLL, a compile error, a
refused change, starting over, installing the loader, the game closing during a build, and what is left in the folders after it
closes or crashes. It also checks which saves take a [quick build](how-it-works.md#quick-builds) and which a whole one: new and
removed files, a changed project, changed settings in the folder above, and a project with a build step that changes the DLL.

The command also did this with the sample and with Election Atlas, both exactly as they are. From saving a file until the build
was ready to swap in, on a PC with little else to do, it took:

| | Quick build | Whole build |
|---|---|---|
| Sample | 0.3 s | 0.9 s |
| Election Atlas | 0.5 s | 1.4 s |
| Election Atlas, a change in its model library | 0.4 s | |

The quick builds of Election Atlas had the DLLs that MSBuild makes from the same code, byte for byte. The one exception: after
a change inside a method of the library, the mod's DLL is the one from before, so its ids and checksums are too.

Election Atlas (its December 2026 code, main DLL and model library) with changes in both DLLs: only `Mod`, `Setting` and
nine small types that `Setting` uses stay. All 2,790 references resolve, all 1,658 methods compile, and splitting takes about
0.3 seconds. The same holds without the 43 `[KeepOnReload]` marks it has. With made-up data in every field of its systems, all
272 objects arrive, and comparing them field by field finds no difference.

14 other mods from Paradox Mods that were at hand went through the same, each as its own new build: every method compiles, every
reference resolves, and no made-up value arrives changed. `SplitTest` does this for any mod, with `list` at the end.

`samples/HotReload.ToyMod` is a whole mod for the test in the game, built with the official toolchain. It has data, a component
used in a job, data saved with the city and UI bindings, and builds in four versions: `V1`, `V2`, `FAIL` (must go back) and
`COMPONENT` (must ask for a restart). Outside the game, `V2` and `FAIL` split cleanly and `COMPONENT` is refused.
`samples/HotReload.ToyUi` shows its values.

## In the game

### The current version

Both runs were before there were quick builds.

First run, 2026-12-23: `cimworks dev` with the sample mod, to which a library was added, in a loaded city:

- From saving a file until the new version ran, it took 8 seconds the first time and about 3 after that. The swap itself took
  1.1 seconds the first time, then 50 to 230 ms.
- Data was kept without any marks, also that in the library's class, and the UI page wasn't reloaded. A change in the library
  alone was swapped in too.
- `FAIL` went back to the version before with its data, and `COMPONENT` was refused.
- **Old systems stayed in memory** after every reload: the UI library kept the handlers of removed bindings, and static fields
  of old builds led to more. The game's total memory didn't show it, only a count of the systems that were still there. Since
  then the loader [lets go of both](how-it-works.md#what-stays-in-memory).

Second run, the same day, with that change, in a loaded city:

- The sample mod was reloaded 20 times. After the first few, the swap took about 50 ms, and 4 to 5 seconds passed from saving
  the file until the new version ran. The mod's own tool stayed in use and went on counting. A minute after the last reload,
  none of the replaced systems was left, and the game's memory hadn't grown.
- `FAIL` went back with the data and the tool. Deleting the DLLs from the hot folder went back to the version from startup.
- Election Atlas reloaded with its ten systems and its panel sections. **But the elections in its memory were gone**: the
  object that holds them has a read-only list, which couldn't be carried. The save on disk wasn't affected. Fixed since then.
- Quitting while new builds kept arriving: the last one waited, the game ended normally, and nothing was left in the hot
  folder.

### The first version

Its data was marked by hand.

First run, 2026-12-13, with the sample mod in a loaded city:

- `V2` replaced `V1` in 524 ms: carried data, the job over a startup component, the added system and the bindings all work,
  and the UI page wasn't reloaded.
- `FAIL` went back to `V2` with its data, and the popup named `ToyMod.cs:151`. `COMPONENT` was refused.
- `ToyUi` swapped without a page reload, and an error in it stayed inside the badge.
- Saving while `V2` ran wrote the data.
- **Loading a city after `FAIL` stopped with an error.** The system that failed to start was still subscribed to the game's
  load events. Fixed for separate hot modules too.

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

**Not checked in the game yet:** with the current version, quick builds, a full-size mod that keeps all of its data, a mod that
uses `SystemAPI` or `IJobEntity`, saving and loading after a reload, and the clean-up after a crash.
