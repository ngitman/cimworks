[← Back to the README](../README.md)

# Troubleshooting

| You see | Do this |
|---|---|
| No `HotReload.log`, or no `Watching …` line | Check the loader is in `Mods\HotReloadLoader` and that you started the game through Steam. |
| `Hot reload is off: the hot folder … is inside the game's user-data folder` | Point `CS2_HOTRELOAD_DIR` outside it, or unset it to use the default. |
| `X needs a game restart: …` | The message names the change that can't be swapped in. The old version keeps running. [What needs a restart](hot-reloadable-mods.md#what-reloads-and-what-doesnt). |
| `Not reloading X: … was replaced while the game was running` | The copy in `Mods` is no longer the one the game started with, so the loader can't compare. Restart, and send new builds to the hot folder only. |
| `Not reloading X: … calls UpdateAt<…> with a phase that isn't a constant` | Write the `SystemUpdatePhase` directly in `OnLoad`. |
| An old version of your mod runs after a restart | A build is still in the hot folder, and replaces the one in `Mods` at startup. Delete it. |
| Your data is gone after a reload | Put `[KeepOnReload]` on the system that holds it. [How](hot-reloadable-mods.md#keep-data-across-a-reload). |
| `X is loaded twice: a local build from the Mods folder and the Paradox Mods copy` | Switch to a playset with the store copy disabled, or run `cimworks mode store`. Restart. |
| `Game.UpdateSystem's private layout changed` | A game update changed what the loader relies on. Check for a newer version of this repo, or open an issue. |
| Nothing happens after a build | The loader waits for the file to stop changing (about a second). Check the DLL actually landed in the hot folder. |
| An error in a reloaded build has no line numbers | Copy the `.pdb` to the hot folder too, before or together with the DLL, and build with `<DebugType>portable</DebugType>`. `HotReload.log` has a `No line numbers for X` line if the `.pdb` was there but didn't fit. |
| `'options.inputHintsType.update' was not called before getValueUnsafe!` in `UI.log` | Harmless: the game's old UI page complaining while a new one loads. See [Keeping the UI page](how-it-works.md#keeping-the-ui-page). |

Still stuck? [Open an issue](https://github.com/ngitman/cimworks/issues) with your game version and `HotReload.log`. Check the log for anything private first, such as your Windows user name in file paths.

## Folders, settings and logs

| What | Where | Override |
|---|---|---|
| Hot folder (watched by the loader) | `%LOCALAPPDATA%\cs2dev\hot` | `CS2_HOTRELOAD_DIR` |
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
