[← Back to the README](../README.md)

# Hot reload for your mod

Your mod stays as it is. Nothing in its project or its code is about hot reload: no attributes, no extra build step, no
Cimworks DLL. `cimworks dev` builds it, starts the game, and swaps in every change you save.

> [!NOTE]
> `cimworks dev`, keeping data by itself, and reloading a mod's other DLLs are new. They passed their in-game tests with the
> [sample mod](../samples/HotReload.ToyMod). A full-size mod reloaded in the game too, but lost some of the data in its
> systems. That is fixed, and still has to be tried again in the game ([details](one-dll.md#in-the-game)). Work on a copy of
> your save.

- [Start](#start)
- [Your data](#your-data)
- [What reloads, and what doesn't](#what-reloads-and-what-doesnt)
- [Tips from a real mod](#tips-from-a-real-mod)
- [Without `cimworks dev`](#without-cimworks-dev)
- [Splitting the mod yourself](#splitting-the-mod-yourself)

## Start

You need a mod made with the game's modding toolchain (in the game: Options > Modding), and the `cimworks` command
([how to install it](command-line.md#installing-it)).

1. **Close the game, and run this in your mod's folder:**

   ```powershell
   cimworks dev
   ```

   It puts the loader into the game's `Mods` folder, builds your mod as usual, and starts the game through Steam.
2. **Load a city.**
3. **Change some code and save.** The terminal says when the new version runs, and so does a short notice in the game.

```
21:14:03 Ready. Save a file to swap it in. R: start over with empty data, Q: stop
21:15:40 Reloaded MyMod (412 ms)
21:16:22 It doesn't build:
         WheelSystem.cs(31,20): error CS1002: ; expected
21:17:05 MyMod needs a game restart: Wheel.Size is new, and it implements IComponentData. The running version is unchanged.
```

- It watches your mod's project and the projects it references, but not the UI folder: the game has
  `--uiDeveloperMode` for that, and there is the [cimworks-ui prototype](../src/cimworks-ui/README.md).
- A save that only changes code takes a few tenths of a second to build. The first one takes longer, and so does one that adds
  a file or changes the project ([why](how-it-works.md#quick-builds)).
- **R** builds everything again and starts your mod over with empty data. **Q** stops; the game goes on.
- If the game is already running with the loader, `cimworks dev` joins it and swaps in your latest code right away.
- `Mods` keeps the build that the game started with, because every new build is compared with it. When the game closes,
  `cimworks dev` builds your mod normally, so the next start has your latest code. **S** starts the game again.
- There are no build folders to choose or to clean up. The loader makes one for each run of the game and removes it at
  the end.
- If your mod is also on Paradox Mods, use a playset without the store copy. `cimworks dev` warns you if both would load
  ([more](command-line.md#dev-build-or-store-copy)).

## Your data

A reloaded system is a new object, but it gets the old one's data. You don't have to mark anything.

**Kept:**

- the fields of your systems, also inherited ones from your own base classes
- the values of `ValueBinding`s, and whether a system is enabled
- static fields

That includes lists, dictionaries and other collections, read-only views of them, and objects of your own classes. If you
changed such a class, its objects are rebuilt as the new version, field by field. Enums are matched by name.

**Starts over:**

- what a system makes in `OnCreate` and gives back in `OnDestroy`: native memory, queries, other systems, Unity objects,
  anything `IDisposable`, and objects of yours that hold one of those
- callbacks and threads, because they run the old code, and values that hold one. An object with events is different: if
  `OnCreate` makes it, it keeps the handlers it gets there, and gets the old one's data
- a field whose first value you changed in the code. When `float m_Speed = 0.5f` becomes `0.7f`, you see 0.7
- `static readonly` numbers, text and arrays, because they come from the code
- a whole system, if something it had made for itself is still missing after `OnCreate`
- anything you mark with C#'s own `[NonSerialized]`:

  ```csharp
  [NonSerialized] int m_ListVersion;                    // a field
  [field: NonSerialized] int ListVersion { get; set; }  // a property
  ```

When data can't be kept, the terminal names it with the reason: `MySystem.m_Cache starts over: …`. If that is fine,
`[NonSerialized]` also makes the message go away.

### When a kept value gets in the way

The loader can't tell what a value means, so there are cases where you have to help. **R** in `cimworks dev` solves all of
them for the moment.

| You see | Why | Instead of pressing R |
|---|---|---|
| A new value that you assign in `OnCreate` has no effect | The old value came along, as data would | Assign it where the field is declared |
| A system doesn't use your new code for something it builds once | A kept value says it is already done, such as a version number or a "ready" flag | Put `[NonSerialized]` on that value |
| Something is in a static list twice, or `Dictionary.Add` throws | `OnCreate` adds it again, and `OnDestroy` doesn't take it out | Take it out there, or put `[NonSerialized]` on the collection |

### If your mod has `[KeepOnReload]`

Earlier versions needed this attribute. You can delete it. Until you do, it still counts:
on a field or property of a system, only the marked ones are kept; on a system, its data is kept even if something it had
made for itself is missing; any other class stays the one from startup, and changing its code needs a restart.

## What reloads, and what doesn't

| Reloads | Needs a restart |
|---|---|
| Systems (`GameSystemBase`, `SystemBase`), including new ones that `OnLoad` schedules, and ones ordered with `UpdateBefore`/`UpdateAfter` | Component types (`IComponentData`, `IBufferElementData` and the like), new or changed |
| Systems saved with the city | A system that is newly saved with the city |
| UI systems and their bindings; your JS stays subscribed and gets the new values | Your settings class |
| Jobs, also `IJobEntity`; they run as **managed code** after a reload (no Burst) | Unmanaged systems (`ISystem`), classes based on Unity objects, and Harmony patch classes |
| Your other classes, structs and enums | Those that something on this side has in its members, such as an enum in a component |
| Your mod's other DLLs, from projects that it references | Your `IMod`, apart from which systems `OnLoad` schedules |

If a build changes something on the right, the loader says `needs a game restart` with the reason, and the running version
stays as it is. The same goes for later builds until you undo that change or restart.

**Changes it doesn't notice:** localization text and the attributes on your settings, which the game read at startup, and
DLLs from packages. Restart after changing those.

Things to know:

- **`OnLoad` and `OnDispose` aren't run again.** The loader reads from `OnLoad`'s code which systems it schedules. A system
  that `OnLoad` skipped behind an `if` stays skipped, and the update phase has to be a constant.
- A system created mid-game missed the city's load events. The loader replays `OnGameLoadingComplete` for every new
  system; `OnGameLoaded` and `OnGamePreload` are not replayed. If your system empties its lists there, they are put back
  afterwards.
- Each reload is a new assembly (`MyMod.hot1`, `MyMod.hot2`, …). Its code stays in memory until you quit, because .NET under
  Unity's Mono can't unload it. The old version's systems and data don't ([more](how-it-works.md#what-stays-in-memory)).
- A build that is ready while a city loads waits until that is done.
- The game's UI page stays as it is, so open panels don't close unless your mod closes them. It reloads once (the UI
  flashes) when the new build adds a value the page could subscribe to, or after a crash in the page's JavaScript.
  `HotReload.log` says which, and why.
- Performance: the game can't swap a mod's Burst library, so benchmark in a normal build.

## Tips from a real mod

[Election Atlas](https://github.com/ngitman/CS2-Election-Atlas) was the first real mod to use hot reload.

- **Treat the replayed `OnGameLoadingComplete` as "carry on".** The city was already open, so don't reset it as if it had just loaded.
- **Undo in `OnDestroy` what you did in `OnCreate`.** A reload destroys your systems every time, so a leak that only happened on quit now adds up. The loader takes out what the game still has of the old version: its schedule, UI bindings, event handlers, tools, and sections in the selected-object panel. It can't give back native memory (it tells you which field still has some), Unity objects, threads, or Harmony patches that a system applies.
- **Expect a reload in the middle of things.** If a system keeps a "work pending" flag but its reader or job is gone, have it start that work again.

## Without `cimworks dev`

The loader also takes DLLs that you copy to its hot folder yourself: `%LOCALAPPDATA%\cs2dev\hot`, or the folder in the
`CS2_HOTRELOAD_DIR` environment variable. Install the loader (`HotReload.Loader.dll`, in a folder of its own) and a normal
build of your mod in `Mods`, start the game, and send it a new build:

```powershell
dotnet build MyMod.csproj -p:CustomAfterMicrosoftCommonTargets="C:\path\to\cimworks\src\Cimworks\build\Cimworks.Hot.targets"
```

This compiles your mod, skips the toolchain's Burst and deploy steps, and copies its DLLs to the hot folder. The path has
to be a full one.

- Several DLLs count as one build, once the folder has been quiet for a second.
- Copy the `.pdb` files too, and errors name the file and line. They have to be portable ones
  (`<DebugType>portable</DebugType>`).
- Deleting your mod's DLL from the hot folder goes back to the version from startup.
- What is left in there is ignored at the next start: the copy that the game loads from `Mods` counts.

## Splitting the mod yourself

You can also put the part that reloads in a DLL of its own, which only the loader loads. It's more work, but the hot
module's `OnLoad` and `OnDispose` really run on every reload.

| | **Core** (never reloaded) | **Hot module** (reloaded on every build) |
|---|---|---|
| Loaded by | the game, from your mod folder | the loader in development; the game in release |
| Contains | component types, saved systems, settings, localization, anything else that must survive a reload | an `IMod`, your systems and UI systems, the logic you're iterating on |
| References | never the hot module | the core, freely |

**During development**, build the core into your mod folder, and send the hot module to the hot folder only. One way, in the
hot module's `.csproj`:

```xml
<Target Name="CopyToHotFolder" AfterTargets="Build" Condition="'$(Configuration)' == 'Debug'">
  <Copy SourceFiles="$(TargetDir)$(TargetName).pdb;$(TargetPath)" DestinationFolder="$(LOCALAPPDATA)\cs2dev\hot" />
</Target>
```

**In release**, ship both DLLs in your mod folder. The game loads both normally.

- The loader **refuses** a hot module that declares component types, unmanaged `ISystem` systems or serialized types
  (`ISerializable`, `IDefaultSerializable`, `IJobSerializable`), and tells you which type to move into the core.
- **No data is carried over here.** Keep the open city's state in an object that the core owns.
- A hot module that is still in the hot folder is loaded at the next start too, since nothing else loads it.
- **Make shared core members `public`.** The loader renames the hot assembly on every reload, so `InternalsVisibleTo` in the core can't match it.
- **Don't count on load order in release.** The game doesn't promise to call the core's `OnLoad` before the hot module's. If the hot module needs the core ready, let the core call it back.
