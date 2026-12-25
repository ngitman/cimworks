[← Back to the README](../README.md)

# Troubleshooting

| You see | Do this |
|---|---|
| `cimworks dev` keeps waiting for the game | The Paradox launcher or a question from Steam is open. Go on there. |
| `The running game doesn't have the loader, or an older one` | Quit the game and run `cimworks dev` again. It puts the loader into `Mods`. |
| `This copy of cimworks was built without the loader` | Install the game's modding toolchain (Options > Modding), open a new terminal, and [install `cimworks`](command-line.md#installing-it) again. |
| `Your game is version …, but this cimworks was made for …` | Go on, it may well work. If it doesn't, [get a newer version](command-line.md#installing-it). If you built `cimworks` yourself, build and install it again: that makes the loader and the test cities for the game you have. |
| `Settings file 'DotnetToolSettings.xml' was not found in the package`, when installing | Your .NET SDK is older than 8. Install a [newer one](https://dotnet.microsoft.com/download), and open a new terminal. |
| No `HotReload.log`, or no `Ready for builds` line in it | Check the loader is in `Mods\HotReloadLoader` and that you started the game through Steam. |
| `The C# compiler alone makes a different DLL than this project's build` | Nothing is wrong, but every save takes a second or two to build, instead of a few tenths. Your project has a build step of its own that changes the DLL, such as a tool that merges or rewrites DLLs, or its builds are never the same twice (`<Deterministic>false</Deterministic>`, or a version with a `*`). [Quick builds](how-it-works.md#quick-builds) |
| `Not watching …: it is inside the game's user-data folder` | Point `CS2_HOTRELOAD_DIR` outside it, or unset it to use the default. `cimworks dev` works either way. |
| `X needs a game restart: …` | The message names the change that can't be swapped in. The old version keeps running. [What needs a restart](hot-reloadable-mods.md#what-reloads-and-what-doesnt). |
| `Not reloading X: … was replaced while the game was running` | The copy in `Mods` is no longer the one the game started with, so the loader can't compare. Restart, and don't build the mod normally while the game runs. |
| `The game hasn't loaded this mod` | It wasn't in `Mods` when the game started. Quit the game and run `cimworks dev` again. |
| `Not reloading X: … calls UpdateAt<…> with a phase that isn't a constant` | Write the `SystemUpdatePhase` directly in `OnLoad`. |
| An old version of your mod runs after a restart | The game loads the copy in `Mods`, which reloads don't change. `cimworks dev` builds it again when the game closes; if you had stopped it before, build the mod normally. |
| `MySystem starts over: m_Grid can't be carried, …` | The system had made something for itself, such as native memory, that isn't there after `OnCreate`. None of its data is kept then, because a "ready" flag would be wrong. Make it in `OnCreate`. |
| `MySystem.m_Cache starts over: …` | This one value can't be kept, for the reason given, such as a callback in it that runs old code. If that's fine, mark the field with `[NonSerialized]`. |
| `MySystem.m_Grid still has native memory after OnDestroy` | The garbage collector doesn't free native memory. If the system made it, call `Dispose` on it in `OnDestroy`. If another system made it and still uses it, all is well. |
| Other data is gone after a reload | See [what starts over](hot-reloadable-mods.md#your-data). |
| A changed value has no effect, or something is in a list twice | [A kept value gets in the way](hot-reloadable-mods.md#when-a-kept-value-gets-in-the-way). R in `cimworks dev` starts over. |
| `X is loaded twice: a local build from the Mods folder and the Paradox Mods copy` | Switch to a playset with the store copy disabled, or run `cimworks mode store`. Restart. |
| `Game.UpdateSystem's private layout changed` | A game update changed what the loader relies on. Check for a newer version of this repo, or open an issue. |
| `The build didn't get to the game: …` | Something else had the build's files open, such as a virus scanner. Save again. |
| Nothing happens after copying a build to the hot folder | The loader waits until the folder has been quiet for about a second. Check the DLL actually landed there. |
| An error in a reloaded build has no line numbers | Build with `<DebugType>portable</DebugType>`, and if you copy builds yourself, copy the `.pdb` too. `HotReload.log` has a `No line numbers for X` line if the `.pdb` was there but didn't fit. |
| `'options.inputHintsType.update' was not called before getValueUnsafe!` in `UI.log` | Harmless: the game's old UI page complaining while a new one loads. See [Keeping the UI page](how-it-works.md#keeping-the-ui-page). |

Still stuck? [Open an issue](https://github.com/ngitman/cimworks/issues) with your game version, what `cimworks --version` says, and `HotReload.log`. Check the log for anything private first, such as your Windows user name in file paths.

## Folders, settings and logs

| What | Where | Override |
|---|---|---|
| Builds from `cimworks dev`, for one run of the game | `%LOCALAPPDATA%\cs2dev\hot\run-…` | |
| Hot folder, for DLLs that you copy yourself | `%LOCALAPPDATA%\cs2dev\hot` | `CS2_HOTRELOAD_DIR` |
| `cimworks` stash | `%LOCALAPPDATA%\cs2dev\stash` | `--stash` or `CS2DEV_STASH` |
| Game user data (Mods, Logs, saves) | `%USERPROFILE%\AppData\LocalLow\Colossal Order\Cities Skylines II` | `--user-data` or `CSII_USERDATAPATH` |
| Game DLLs used for building | `…\Cities Skylines II\Cities2_Data\Managed` | `CSII_MANAGEDPATH` |

Both the hot folder and the stash must be **outside** the game's user-data folder: the game loads any mod DLL it
finds anywhere in there at startup, not only in `Mods`. Both tools refuse a folder inside it.

### Logs

[`cimworks logs`](command-line.md#following-your-mods-logs) shows what all of these say about one mod, while the game runs.

In the user-data folder's `Logs`:

- `HotReload.log`: every load, teardown and reload, with timings and binding counts, and full stack traces.
- `HotReload.Loud.log`: failures that also pop up in game.
- `Player.log` (one level up): the game's own log.
