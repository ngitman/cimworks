[← Back to the README](../README.md)

# Make your mod hot-reloadable

Your mod can stay what it is: one project, one DLL. The loader works out which of its types can be replaced while the game
runs and which have to stay, and tells you when a change needs a restart.

> [!NOTE]
> Reloading a one-DLL mod is new. It passed an in-game test with the [sample mod](../samples/HotReload.ToyMod) on game
> 1.7.0, including saving and loading, but no larger mod has used it in the game yet. Test on a copy of your save.

## Set it up

1. **Install your mod as you always do**, with a normal build into the `Mods` folder while the game is closed. The game
   loads this copy at startup, and every later build is compared with it.
2. **Start the game and load a city.**
3. **Send each new build to the hot folder** instead of the `Mods` folder. For a mod made with the official toolchain,
   nothing in the project has to change:

   ```powershell
   dotnet build MyMod.csproj -p:CustomAfterMicrosoftCommonTargets="C:\path\to\cimworks\src\Cimworks\build\Cimworks.Hot.targets"
   ```

   This compiles your mod, skips the toolchain's Burst and deploy steps, and copies the DLL and its `.pdb` to the hot
   folder. The path has to be a full one.

About two seconds later the loader swaps the new build in. With the `.pdb` there, errors name the file and line; it has to
be a portable one (`<DebugType>portable</DebugType>`).

**When you're done, empty the hot folder.** A build left there is swapped in again at the next game start, even if the copy
in `Mods` is newer. Deleting the DLL while the game runs goes back to the version from startup.

## Keep data across a reload

A reloaded system is a new object, so its fields start empty. To carry them over, declare this attribute in your mod and
put it on the system. The loader knows it by its name, so there is no Cimworks DLL to reference:

```csharp
internal sealed class KeepOnReloadAttribute : System.Attribute { }

[KeepOnReload]
public partial class MyDataSystem : GameSystemBase { … }
```

| `[KeepOnReload]` on | What it does |
|---|---|
| a system | Carries its fields into the new build. The code is replaced all the same. |
| one field or property of a system | Carries only that one. |
| any other class | Keeps the class from startup, with its data. Changing its code then needs a restart. |

- The build that is running has to have the attribute already, so adding it to a system counts from the reload after that.
- Not carried: other systems, queries, native memory, UI bindings, delegates, and objects of your own classes that were
  replaced too. `HotReload.log` names those last ones; put `[KeepOnReload]` on such a class if you need its objects kept.
- Static fields start over, except in classes that stay.

## What reloads, and what doesn't

| Reloads | Needs a restart |
|---|---|
| Systems (`GameSystemBase`, `SystemBase`), including new ones that `OnLoad` schedules, and ones ordered with `UpdateBefore`/`UpdateAfter` | Component types (`IComponentData`, `IBufferElementData` and the like), new or changed |
| Systems saved with the city | A system that is newly saved with the city |
| UI systems and their bindings; your JS stays subscribed and gets the new values | Your settings class |
| Jobs, which run as **managed code** after a reload (no Burst) | Unmanaged systems (`ISystem`), classes based on Unity objects, and Harmony patch classes |
| Your other classes, unless one of those on the right uses them in its members | Your `IMod`, apart from which systems `OnLoad` schedules |

If a build changes something on the right, the loader says `needs a game restart` with the reason, and the running version
stays as it is.

**Two changes it doesn't notice:** other DLLs that your mod brings along, and localization text, which the game read at
startup. Restart after changing those.

Things to know:

- **`OnLoad` and `OnDispose` aren't run again.** The loader reads from `OnLoad`'s code which systems it schedules. A system
  that `OnLoad` skipped behind an `if` stays skipped, and the update phase has to be a constant.
- A system created mid-game missed the city's load events. The loader replays `OnGameLoadingComplete` for every new
  system; `OnGameLoaded` and `OnGamePreload` are not replayed.
- Each reload is a new assembly (`MyMod.hot1`, `MyMod.hot2`, …). Old ones stay in memory until you quit, because .NET under
  Unity's Mono can't unload assemblies. Restart now and then in a long session.
- The game's UI page stays as it is, so open panels don't close unless your mod closes them. It reloads once (the UI
  flashes) when the new build adds a value the page could subscribe to, or after a crash in the page's JavaScript.
  `HotReload.log` says which, and why.
- A reload doesn't bring in changes to your mod's own JavaScript. For those, start the game with `--uiDeveloperMode`, or try
  the [cimworks-ui prototype](../src/cimworks-ui/README.md), which swaps them without reloading the page.
- Performance: the game can't swap a mod's Burst library, so benchmark in a normal build.

## Tips from a real mod

[Election Atlas](https://github.com/ngitman/CS2-Election-Atlas) was the first real mod to use hot reload, split in two as
described below. These hold either way:

- **Treat the replayed `OnGameLoadingComplete` as "carry on".** The city was already open, so don't reset it as if it had just loaded.
- **Undo in `OnDestroy` what you did in `OnCreate`.** Unsubscribe from events, dispose native memory, and take out anything you added to the game's own lists. A reload destroys your systems every time, so a leak that only happened on quit now adds up. The loader already handles UI bindings, the update schedule, the game's load events, and sections added to the selected-object panel (`AddTopSection`, `AddMiddleSection`, `AddBottomSection`); everything else is up to your mod.
- **Expect a reload in the middle of things.** If a system keeps a "work pending" flag but its reader or job is gone, have it start that work again.

## The other way: split the mod yourself

You can also put the part that reloads in a DLL of its own. This is how Election Atlas does it today. It's more work, but
the hot module's `OnLoad` and `OnDispose` really run on every reload.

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
- `[KeepOnReload]` does nothing here. Keep the open city's state in an object that the core owns.
- **Make shared core members `public`.** The loader renames the hot assembly on every reload, so `InternalsVisibleTo` in the core can't match it.
- **Don't count on load order in release.** The game doesn't promise to call the core's `OnLoad` before the hot module's. If the hot module needs the core ready, let the core call it back.
