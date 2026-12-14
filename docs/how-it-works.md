[← Back to the README](../README.md)

# How it works

On each new DLL in the hot folder, the loader (an `IMod` with a `MonoBehaviour` driver, running outside the ECS
update loop):

1. pauses the simulation and completes all running jobs;
2. calls the old version's `IMod.OnDispose`, takes its sections out of the selected-object panel, removes its systems
   from the game's update schedule, and destroys them (UI systems remove their own bindings);
3. gives the new assembly a unique name with Cecil and loads it with `Assembly.Load(byte[])`, as the game loads mods;
4. calls its `IMod.OnLoad` and replays `OnGameLoadingComplete` if a city is open, rolling back on failure;
5. hands the old bindings' subscribers to the new ones and sends the current values, so the UI page carries on (see below);
6. resumes.

The game has no public way to unschedule a system or to remove a panel section, so step 2 edits the private lists in
`Game.UpdateSystem` and `SelectedInfoUISystem` by reflection. The full investigation, with evidence from the game's code, is in
[spike-findings.md](spike-findings.md).

These steps are for a hot module of its own. For a mod that the game loaded itself, as one DLL, the loader replaces only
what can be replaced: types such as components and the `IMod` stay the ones from startup, and the new build is pointed at
them. `OnLoad` and `OnDispose` aren't run; the loader reads the schedule from `OnLoad`'s code. [Reloading a one-DLL
mod](one-dll.md) has the details.

## Keeping the UI page

The page subscribes to each binding once, by name, and then waits for updates. A new build's bindings have the same names
but no subscribers, so they would never send anything. The loader notes how many subscribers each old binding had before
the teardown, gives them to the new binding with the same name, and has it send its current value.

That isn't possible when the new build adds a value (the page may have tried to subscribe before it existed), when there
was no previous build, or when the page has stopped listening altogether, which means its JavaScript crashed. The loader
then reloads the whole page. After such a reload the game's UI sometimes logs `'options.inputHintsType.update' was not
called before getValueUnsafe!`: the old page, already cut off from the game, fails while the new one loads. It does no harm.

## When a build fails: rollback

If the new build throws while loading (in `OnLoad`, in a system's `OnCreate`, or in the replayed
`OnGameLoadingComplete`), the loader tears down whatever it had created and loads the previous good build again. An
error pops up in game with the reason and the outcome:

```
Hot reload of MyMod.Hot.dll failed: InvalidOperationException: … (MySystem.cs:42) Rolled back to the previous build
(MyMod.Hot.hot2, now loaded as MyMod.Hot.hot4).
```

A DLL that can't be read, or that breaks the rules above, is refused before anything is touched, so the running
version keeps working. What a system whose `OnCreate` threw left behind is cleaned up too: bindings, panel sections, and its
subscriptions to the game's load events, which would otherwise stop the next city from loading. Other side effects
(subscriptions to anything else, entities) can't be seen by the loader and stay until you quit;
see [spike-findings.md](spike-findings.md#rollback-added-2026-12-11).

Exceptions thrown later, in a system's `OnUpdate`, are not rolled back: the game catches and logs them as usual.
