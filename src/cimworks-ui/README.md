# cimworks-ui (prototype)

Shows changes to a mod's UI in the running game without reloading the UI page. It worked in the game with the sample below
(game 1.7.0, one session), but no real mod has used it yet.

1. `webpack --watch` rebuilds the mod's UI, as usual.
2. `cimworks-ui` (this program, Rust, no dependencies) notices the new file, turns the module into code the open page can
   run, and sends it over a WebSocket on this PC.
3. [`cimworks-hot.js`](../../samples/HotReload.ToyUi/src/cimworks-hot.js), bundled into the mod's development build,
   runs it and swaps the mod's components. A production build doesn't contain it.

Errors in the new build show up in this program's window, and inside the component that failed instead of taking down the
game's whole UI.

## Try it with the sample

```powershell
cargo build --release --manifest-path src/cimworks-ui/Cargo.toml
cd samples/HotReload.ToyUi
npm install
npx webpack --mode development
```

With the game closed, copy `dist` to `Mods\HotReloadToyUi` in the game's user data folder. Then start the game, and in two
terminals run `npm run dev` in the sample's folder and `cimworks-ui samples/HotReload.ToyUi/dist`. Change the text in
`src/index.js` or a color in `src/styles.css`.

**Don't build into the game's Mods folder.** The game can watch it, and then reloads its whole UI page after every build.

## Limits

- State inside the mod's own components resets with every build. The rest of the UI keeps its state.
- Something registered in a new place, or a changed style override of the game's own classes, only shows after a page
  reload. The program says so.
- Timers and event listeners that a module starts outside its components keep running in old builds too.
- One mod per port. Give a second mod its own with `hot(id, register, { port: 9778 })` and `--port 9778`.
