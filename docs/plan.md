# Plan: from spike to a usable tool

Recovered on 2026-12-09 from the spike session's final report (2026-12-01). Evidence for every design choice
is in [spike-findings.md](spike-findings.md).

## Status

- **Spike verdict:** feasible with limits. Systems and UI reload; component types and saved systems can't;
  reloaded jobs run without Burst.
- **Game 1.7.0 (installed 2026-12-02):** re-checked on 2026-12-09. Every private member the loader reflects on
  is unchanged (`UpdateSystem.m_Systems`, `m_RefMap`, `m_GPUSystems`, `m_IsDirty`, `SystemData.m_System`,
  `GameSystemBase.OnGameLoadingComplete`), as are `UISystemBase.OnDestroy`'s binding teardown and
  `ModInfo.AfterLoadAssembly`. Loader and toy module rebuild with 0 warnings.
- **In-game run, 2026-12-09 (game 1.7.0):** steps 1–3 passed. The loader started; the toy loaded as `hot1` with
  the Burst probe on the managed fallback; v1 → v2 swapped in 39 ms with bindings 956 → 954 → 956 (N = 954);
  only v2 ticked afterwards. One finding: about 4 s after the first reload, the game's own UI threw
  `'options.inputHintsType.update' was not called before getValueUnsafe!` (a vanilla binding read before its
  first value after the page reload). The same error also appeared once at game startup in this session, so it
  is a race in the game's UI page load that a reload can trigger, not the toy's bindings. The second reload was
  clean, and the UI kept working through both reloads with no error popup (owner's observation). Worth handling in v1 (e.g. wait for bindings to update before or after `View.Reload()`).
  Step 4: saving and loading the save worked (no `Serializer not found`; v2 kept ticking and got
  `OnGameLoadingComplete` on each load). Quitting exposed a loader bug: `Mod.OnDispose` only called
  `Object.Destroy`, so the teardown ran a frame later, after the game had destroyed the world, and threw a
  `NullReferenceException` in `SystemsOf`. Fixed the same day: `OnDispose` now tears hot modules down
  synchronously, and teardown skips system work if the world is already gone. The fix is installed but not yet
  confirmed by a quit; the toy module was left in the hot folder so the next session's quit exercises it.
- **2026-12-10, second session's log:** the game itself had loaded the toy from the hot folder at startup (it was
  under `ModsData`, and the game's 'User' database scans the whole user-data folder), so two copies ran. The quit
  was clean: no exception, so the shutdown fix holds. Hot folder and stash moved to `%LOCALAPPDATA%\cs2dev\`.
  Stack traces from the loader already carry line numbers (the game loads its `.pdb`).
- **Rollback re-test, 2026-12-11:** passed. A failed `OnCreate` no longer leaks a binding (1159 → 1157 → 1159 before
  and after), and neither does a failed first load.
- **First real mod, 2026-12-11:** Election Atlas, split into a core and a hot module, reloaded with a city open (161 ms)
  and during an Election Day replay (190 ms). All 10 systems swapped, including ones ordered with
  `UpdateBefore`/`UpdateAfter`, with no leaked bindings, and the city's elections were kept.
- **2026-12-12:** the loader now removes a hot module's sections from the selected-object panel (Election Atlas had to do
  it itself). Passed in game with Election Atlas: both sections removed, one Election section after the reload, panel and
  map working, bindings 1182 → 1125 → 1182 in 61 ms. The `options.inputHintsType` error from the game's UI page
  appeared again after the reload, with no visible effect. `cs2dev` renamed to `cimworks`; the
  `%LOCALAPPDATA%\cs2dev` folders and `CS2DEV_*` variables keep their names until the mods that build into them can
  change at the same time.
- **2026-12-13:** line numbers in hot modules' errors (the `.pdb` is rewritten with the renamed
  DLL), a short on-screen notice after a reload, and no more UI page reload on an ordinary swap. The
  `options.inputHintsType` error turned out to come from the **old** page: `View.Reload()` cuts it off from the game at
  once but leaves it running for a second or more. New bindings now take over the old ones' subscribers instead.
  Tested offline with the game's binding classes and Election Atlas's DLL. In the game, line numbers and the kept page
  worked with the one-DLL sample (next point); a separate hot module hasn't been run in the game with them yet.
- **2026-12-13/14, one-DLL mods:** a mod no longer has to be split. Passed in game with `samples/HotReload.ToyMod`: a normal
  change (524 and 596 ms), rollback, a refused component change, and saving and loading afterwards. The test found a bug
  that separate hot modules had too: after a failed `OnCreate`, the next city didn't load, because the dead system was still
  subscribed to the game's load events. Fixed and repeated in game. Details: [one-dll.md](one-dll.md).
- **2026-12-14, first full-size one-DLL mod:** passed in game, with no changes to the loader. Details:
  [one-dll.md](one-dll.md#in-the-game).
- **2026-12-13, UI hot swap prototype:** `src/cimworks-ui` swapped the sample's UI in the game without a page reload
  (79 ms after sending), and kept an error inside the component that threw.

## Decisions already made

- **C#, not Rust, for the loader.** It is almost entirely calls into the game's managed APIs. The UI tool is a separate
  program that only watches files and talks to the page, and is in Rust.
- **The `cimworks` command stays C#** (2026-12-15). Porting it to Rust was considered and dropped: it would do the same
  and need libraries for what .NET has built in. New parts that can be a program of their own may be Rust, like
  `cimworks-logs`.
- **Cimworks does the splitting, not the mod** (2026-12-13). A mod stays one DLL; an author writes one attribute at most.
- **Its own open-source repo**, not part of Election Atlas. No CS2 hot reloader exists that we could find.
- **Not a mod dependency.** It's a dev-only tool: it reflects into private game fields, and leaks every old
  assembly until quit. Players never install it, and the mod never references it.

## Step 1: in-game test of the proof of concept (gate)

The log is `...\Cities Skylines II\Logs\HotReload.log`; N is the binding count before the toy loads.

1. Copy `src\HotReload.Loader\bin\Debug\HotReload.Loader.dll` into `Mods\HotReloadLoader\`, start the game and
   load a city. The log should show `Watching …\cs2dev\hot` (it was `…\ModsData\HotReload\modules` in the first run).
2. Copy `samples\HotReload.ToyModule\bin\Debug\HotReload.ToyModule.dll` into that modules folder. Within about
   2 seconds the log should show `Toy v1: OnLoad from assembly HotReload.ToyModule.hot1`,
   `Burst probe job ran as managed fallback`, `OnGameLoadingComplete`, and `created 2; bindings N -> N -> N+2`.
3. Rebuild the toy with `-p:ToyVersion=v2 -p:HotDir="<modules folder>"`. Expect `Toy v1: OnDispose`,
   `ToySystem destroyed`, `Toy v2 … hot2`, and `destroyed 2, created 2; bindings N+2 -> N -> N+2`. The UI
   flashes once and still works; only v2 ticks appear afterwards; `Player.log` has no `System update error`.
4. Save, load that save again, and quit normally. No errors.

**Stop and rethink** if step 2 reports "Burst" or "did not run", or the middle binding count in step 3 isn't N.

## Step 2: first usable version (about 1–1.5 weeks)

### Rollback test

**Run 2026-12-11:** rollback works (first-load failure, rollback on top of a working build, two failures in a row),
but a failed `OnCreate` leaked one UI binding (`1283 -> 1281 -> 1283` where `1282 -> 1280 -> 1282` was expected).
Fixed the same day (stray bindings removed after a failed load; counts now logged on the failure path); the fix needs
a game restart to install and a short re-test: `-p:ToyFail=Create` on top of a working build should log
"Removed 1 binding(s)…", then a good build should log `A -> A-2 -> A` with A unchanged from before the failure.

Original test plan:

Load a city. `$hot` is `%LOCALAPPDATA%\cs2dev\hot`; each command builds the toy straight into it.

1. `dotnet build samples/HotReload.ToyModule -p:ToyVersion=v1 -p:HotDir=$hot`: loads normally. Note the bindings
   (N+2 after the load).
2. `... -p:ToyVersion=v2 -p:ToyFail=OnLoad`: an error pops up: "Hot reload of HotReload.ToyModule.dll failed:
   InvalidOperationException: deliberate failure in OnLoad … Rolled back to the previous build (hot1, now loaded as
   hot3)". The log shows v2's `ToySystem created` then `destroyed`, then v1 loading again.
3. `... -p:ToyVersion=v3 -p:ToyFail=Create`: same, failing in `ToyUISystem.OnCreate` after adding one binding.
4. `... -p:ToyVersion=v4 -p:ToyFail=GameLoaded`: same, failing in the replayed `OnGameLoadingComplete`.
5. `... -p:ToyVersion=v5`: loads normally, and its log line reads `bindings N+2 -> N -> N+2`. If the first number
   is higher, a failed load leaked bindings.
6. Quit normally: no exception in `Player.log`.

- Roll back to the previous generation when a load fails.
- Line numbers in stack traces: built 2026-12-13.
- Several hot DLLs that reference each other.
- Remove a module's Harmony patches on teardown.
- Re-register settings and localization.
- A notice on reload: built 2026-12-13. A hotkey, if it turns out to be needed.
- Startup self-check: refuse to run if `UpdateSystem`'s private layout changed (exists in the spike; keep it).

## Step 3: adopt it in Election Atlas (about half a day)

Done 2026-12-11 as described here. No longer needed: a full-size mod now reloads as one DLL.

- **Core DLL** (ordinary mod, never reloaded): components, saved systems (`ElectionStoreSystem`, dev
  `SpikeSaveProbeSystem`), settings, localization, the release `IMod`.
- **Hot DLL**: an `IMod`, `ElectionSystem`, `CityHallSystem`, `ElectionMapSystem`, `ElectionsUISystem`,
  `DevCommandsSystem`. It references the core, never the reverse.
- Release ships both DLLs in the mod folder (as `ElectionAtlas.Model.dll` already ships). Debug builds copy the
  core to Mods and the hot DLL to the loader's hot folder only; never both, or the systems load twice.

## Beyond hot reload: a dev-tools suite for CS2 modders (proposed 2026-12-09)

Decided 2026-12-12: one tool with two parts, not separate products.

- **Cimworks Dev**, everything while you work on a mod: hot reload, dev/store switching, launch, logs, smoke tests, and a
  new-mod template. Today: the first four.
- **Cimworks Release**, everything to ship it: checks, packaging, versioning and the Paradox Mods upload, which always
  asks for confirmation. Today: `cimworks release` ([releasing.md](releasing.md)), not yet used for a real upload.

"Core" isn't used for either, because in these docs it means the half of a mod that never reloads. Cimworks gives mods
no base classes or DLL to reference. Code that split mods need (such as running the hot module's setup after the
core's, whichever the game loads first) goes into the template as MIT code to copy.

The hot reloader becomes one piece of a broader kit. Most pieces already exist as Election Atlas-only scripts
(`tools\dev.ps1`, `logs.ps1`, `smoke.ps1`, the release script); the work is making them mod-agnostic.

### Mode switcher: dev build ↔ store copy (first) — built 2026-12-09

Decision: a separate **"Dev" playset** with the store copies disabled (option 1 below), with the loader's
startup warning as the backstop (option 3). Built as `cimworks mode` (`src/Cimworks`), tested on a sandbox copy
of the user-data folder. Still to check in game: the loader's duplicate warning (`DuplicateModCheck`).

- `cimworks mode dev <mod>`: put the local build in `Mods\<mod>` and keep the store copy from loading.
- `cimworks mode store <mod>`: move the local build out to a stash (never delete it), so the store copy loads.
- `cimworks mode`: show which copy of each mod the game will load.
- Refuses while the game runs. Always launches through Steam (`steam://rungameid/949230`).

**Open question (needs one in-game check):** what the game does when the local and the store copy are both
present. Both have the same assembly name, and Mono hands back the first-loaded assembly for a duplicate
name, so systems would likely register twice or the second copy would silently be the first. Until that's
known, dev mode must make sure the store copy is off. The options:
1. a separate "Dev" playset with the store copy disabled, switched in the launcher or in game (no tampering;
   one manual click);
2. script the playset switch (it's in the Paradox SDK / `launcher-v2.sqlite`; fragile and unsupported);
3. the always-loaded dev mod detects a duplicate at startup and warns loudly (cheap safety net either way).

### Rest of the suite, roughly by value

1. **Hot reloader**: this repo's loader (steps 1–2 above).
2. **Mode switcher**: above.
3. **Launch**: build, deploy, launch through Steam with dev flags, continue the last save.
4. **Logs**: one live view of the mod's log plus `Player.log` exceptions, filtered to that mod. **Built 2026-12-15** as
   `cimworks logs` (`src/cimworks-logs`, Rust). Tested on copies of real logs and with a pretend game session; not yet
   next to the running game.
5. **Smoke tests**: a flag file turns on a Debug-only self-test that logs PASS/FAIL per check
   (generalized from Election Atlas's `smoke.ps1`).
6. **Release**: preflight, version bump, Release build, payload check, zip + hash, publish with a confirmation
   (generalized from Election Atlas's release script). **Built 2026-12-14** as `cimworks release`; `tests/release` runs it
   against stand-ins for the toolchain and the publisher. Next: a first real upload, then GitHub releases and UI-only mods.
7. **New-mod template**: one DLL, with `[KeepOnReload]` and the hot build already set up.

### Later: test mods without opening the game (idea, 2026-12-14, not started)

Run the game's simulation as a background process with no window, load a save and a mod into it, step the simulation, and
report PASS/FAIL. Mod logic could then be tested from the command line, without opening the game.

- **Have:** `tests/one-dll/MonoHost` runs code on the game's own Mono runtime without the game. Unity's engine isn't
  there, so systems and saves don't run.
- **Find out first:** whether the game starts without graphics (Unity's `-batchmode -nographics`), given that it has to be
  launched through Steam.
- **Wouldn't cover:** anything on screen. UI still needs the game or a browser test.

Form: a `cimworks` command (a .NET tool, so it's C# like the loader and installs with one `dotnet tool install`)
plus the always-loaded dev mod (the loader, later with a small in-game dev panel).

## Ongoing risk

The reflection into `UpdateSystem`'s private fields can break on any game update. Re-run the member check
after each patch.
