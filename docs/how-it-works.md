[← Back to the README](../README.md)

# How it works

## From saving a file to the running game

1. `cimworks dev` notices the saved file and builds the mod. If only code changed, that is a [quick build](#quick-builds) with
   the C# compiler alone. Otherwise the official toolchain builds it, but without its slow last step, which is mostly about
   Burst, and without deploying it. What that needs is passed on the command line (`Cimworks.Hot.targets`), so the mod's
   project doesn't change.
2. The build goes into a folder that belongs to this run of the game: `%LOCALAPPDATA%\cs2dev\hot\run-<process number>`. The
   loader makes it at the start and removes it at the end. After a crash, `cimworks dev` or the next start removes it.
3. The loader takes the build as soon as it is complete, reads it into memory and deletes the files. Its answer goes back
   the same way, and `cimworks dev` prints it.

DLLs that are copied to the hot folder by hand take the same path from here on.

## Quick builds

A whole build goes through MSBuild, which takes most of its time to find out that a single file changed. So `cimworks dev`
leaves MSBuild out when it can. During a whole build, every project notes how MSBuild called the C# compiler and which files
that read. At the next save, `cimworks dev` looks at the dates of those files, and if nothing but code is different, it calls
the compiler the same way by itself (`QuickBuild`). A library that changed is compiled first, and then the mod, but only if
something that the mod can see of the library is different. A change inside a method isn't.

A save still takes a whole build:

- the first time, and for **R**;
- if a file is new, gone or renamed, or anything but code changed: the project, a package, a file that goes into the DLL, or
  settings in a folder above, such as `Directory.Build.props`;
- always, if the project has build steps of its own that change the DLL. `cimworks dev` says so.

The last point isn't left to chance. After every whole build, while the game is busy with it, the compiler alone makes the
same DLLs once more. Only if they are the same byte for byte, the next builds are quick ones. If you save again before that is
done, the next build is a whole one too.

Two things aren't noticed: that a build step would now write different code, because it reads the mod's other code, and that an
MSBuild file outside the mod's repository changed, if the project imports it. **R** covers both.

Quick builds don't touch the project's `obj` and `bin` folders. For any other build, the changed files are simply newer than
its last DLL, so it compiles them.

## The swap

The loader is an `IMod` with a `MonoBehaviour` driver, running outside the ECS update loop. For each new build, it:

1. works out which DLLs and types can be replaced. If something changed that can't, it says so and stops here;
2. pauses the simulation, completes all running jobs, and reads the mod's data;
3. removes the old version's systems from the game's update schedule, destroys them (UI systems remove their own bindings),
   and takes out what the game still has of them ([more](#what-stays-in-memory));
4. gives the new assemblies unique names with Cecil and loads them with `Assembly.Load(byte[])`, as the game loads mods;
5. creates the systems that `OnLoad` schedules, gives them the data, and replays `OnGameLoadingComplete` if a city is open,
   rolling back on failure;
6. hands the old bindings' subscribers to the new ones and sends the current values, so the UI page carries on (see below);
7. resumes.

While a city is loading or the game quits, the mod's systems are in between, so a build waits until that is over.

Types such as components and the `IMod` stay the ones from startup, and the new build is pointed at them. `OnLoad` and
`OnDispose` aren't run; the loader reads the schedule from `OnLoad`'s code. [Reloading a whole mod](one-dll.md) has the
details, also on how data is kept.

A [hot module of its own](hot-reloadable-mods.md#splitting-the-mod-yourself) is simpler: its `IMod.OnDispose` and `OnLoad`
really run, everything in it is replaced, and no data is carried over.

The game has no public way to unschedule a system, or to take back a tool or a panel section, so step 3 edits its private
lists by reflection. The full investigation, with evidence from the game's code, is in [spike-findings.md](spike-findings.md).

## Keeping the UI page

The page subscribes to each binding once, by name, and then waits for updates. A new build's bindings have the same names
but no subscribers, so they would never send anything. The loader notes how many subscribers each old binding had before
the teardown, gives them to the new binding with the same name, and has it send its current value.

That isn't possible when the new build adds a value (the page may have tried to subscribe before it existed), when there
was no previous build, or when the page has stopped listening altogether, which means its JavaScript crashed. The loader
then reloads the whole page. After such a reload the game's UI sometimes logs `'options.inputHintsType.update' was not
called before getValueUnsafe!`: the old page, already cut off from the game, fails while the new one loads. It does no harm.

## When a build fails: rollback

If the new build throws while starting (in a system's `OnCreate`, in the replayed `OnGameLoadingComplete`, or in a hot
module's `OnLoad`), the loader tears down whatever it had created and starts the previous good build again, with its data. An
error pops up in game with the reason and the outcome, and `cimworks dev` prints it too:

```
Hot reload of MyMod failed: InvalidOperationException: … (MySystem.cs:42) Went back to the previous version.
```

A DLL that can't be read, or that breaks the rules above, is refused before anything is touched, so the running
version keeps working. What a system whose `OnCreate` threw left behind is cleaned up too: bindings, panel sections, tools, and
event handlers, such as those for the game's load events, which would otherwise stop the next city from loading. Its
`OnDestroy` isn't run, because it could save data that isn't there yet, so native memory and entities that it had made stay;
see [spike-findings.md](spike-findings.md#rollback-added-2026-12-11).

Exceptions thrown later, in a system's `OnUpdate`, are not rolled back: the game catches and logs them as usual.

## What stays in memory

.NET under Unity's Mono can't unload code, so the code of every build stays until the game ends. That is little, but one
forgotten reference would also keep an old system with everything it has. So after a swap, the loader

- looks through all systems and managers of the game, its settings and Unity's own events, and takes out what leads to the
  old version: event handlers, tools, panel sections, and functions that the game calls every frame. `HotReload.log` lists
  them;
- lets go of the UI library's handlers for the removed bindings, which the library would keep for as long as the page lives;
- clears the static fields of the replaced build. That happens a minute later, because work that it had started in the
  background may still use them. The version from startup keeps its own, since it may have to run again.

What only the mod knows about, it has to undo in `OnDestroy`: native memory, Unity objects, threads, and Harmony patches that a
system applies. If a system still has native memory after that, the terminal and the log name the field.

## When the game ends

Windows takes back all memory of a program that ends, whether you quit it, it crashes, or you end it in the Task Manager. So
only files and other programs could be left over:

- **The folder for builds** goes when you quit. After a crash, `cimworks dev` or the next start removes it.
- **`cimworks dev`** notices that the game is gone, also in the middle of a build. It builds the mod normally, and then waits
  for you to start the game again or to stop.
- **The .NET build tools** stay for a while after the last build to make the next one faster, as after any `dotnet build`, and
  then end by themselves.
