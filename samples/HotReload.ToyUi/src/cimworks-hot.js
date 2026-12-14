// Copyright (c) 2026 Nicholas Gitman
// SPDX-License-Identifier: MIT

// Swaps a mod's UI components while the game runs, without reloading the UI page. Copy this file into your mod and
// wrap your registrar with it in development builds only (see index.js). Works together with the cimworks-ui tool,
// which sends every new build over a WebSocket on this PC.
//
// The game's page reads a mod's registrations once, when it loads. So the mod registers stand-ins, which show
// whatever the newest build registered in the same place.

const React = window.React;
// Survives from build to build: a new build's copy of this file finds the running one here.
const mods = (window.__cimworksHot = window.__cimworksHot || {});

/** Returns a registrar that keeps showing the newest build of `register`. `id` is the mod's id, as in mod.json. */
export function hot(id, register, { port = 9777 } = {}) {
  const running = mods[id];
  if (running) {
    running.incoming = register; // this is a new build being run by update(), below
    return running.install;
  }
  const mod = (mods[id] = createMod(id, register));
  connect(mod, port);
  return mod.install;
}

function createMod(id, register) {
  const mod = { id, register, incoming: null, early: null, slots: new Map(), registry: null, send: () => {} };
  mod.install = (registry) => {
    // The page runs every registrar again when the active mods change, after undoing what they registered.
    mod.registry = registry;
    mod.slots.clear();
    for (const call of record(mod.register, registry)) {
      const slot = createSlot(mod, call);
      mod.slots.set(call.key, slot);
      slot.install(registry);
    }
    // The tool can be quicker than the page, which waits for every mod before it runs the registrars.
    const { early } = mod;
    mod.early = null;
    if (early) setTimeout(() => update(mod, early));
  };
  return mod;
}

/** Runs a registrar and returns what it registered, without registering it. */
function record(register, registry) {
  const calls = [];
  const counts = {};
  const add = (kind, args) => {
    const place = `${kind} ${args.filter((a) => typeof a === "string").join(" ")}`;
    counts[place] = (counts[place] || 0) + 1;
    calls.push({ kind, args, place, key: `${place} #${counts[place]}` });
  };
  const recorder = Object.create(registry); // get, find, ... still reach the game's registry
  for (const kind of ["append", "extend", "override"]) recorder[kind] = (...args) => add(kind, args);
  register(recorder);
  return calls;
}

// A slot is one registration. install() makes it with the game; prepare() checks a newer build's version of it and
// returns a function that shows it, so that a build which throws changes nothing.
function createSlot(mod, call) {
  const value = call.args.findIndex((a) => typeof a === "function");
  const original = {};
  let live;

  if (call.kind === "extend" && value >= 0) {
    return {
      place: call.place,
      install: (registry) =>
        registry.extend(...call.args.slice(0, value), (current) => {
          original.value = snapshot(current);
          live = createLive(mod, call, call.args[value](current), original.value);
          return live.value;
        }),
      prepare: (next) => live.prepare(next ? next.args[value](snapshot(original.value)) : snapshot(original.value)),
    };
  }
  if (value >= 0) {
    live = createLive(mod, call, call.args[value]);
    return {
      place: call.place,
      install: (registry) => registry[call.kind](...call.args.map((a, i) => (i === value ? live.value : a))),
      prepare: (next) => live.prepare(next ? next.args[value] : null),
    };
  }
  // Style classes and other plain values: the game copies them, so they can't be swapped.
  const before = JSON.stringify(call.args);
  return {
    place: call.place,
    install: (registry) => registry[call.kind](...call.args),
    prepare: (next) => (next && JSON.stringify(next.args) === before ? () => {} : null),
  };
}

const isComponent = (value, name) => (value && value.$$typeof) || (typeof value === "function" && /^[A-Z]/.test(name));
const isPlain = (value) => !!value && Object.getPrototypeOf(value) === Object.prototype && !value.$$typeof;
const snapshot = (value) => (isPlain(value) ? { ...value } : value);

/** Wraps a value so that a later build's value can take its place. prepare() returns null if it can't. */
function createLive(mod, call, first, original) {
  if (isPlain(first)) {
    // A table, such as the game's selected-info sections by type name: only the entries the mod changed are ours.
    const ours = new Map();
    const put = (key, value) => {
      const entry = createComponent(mod, key, value);
      ours.set(key, entry);
      first[key] = entry.value;
    };
    const changed = (table) => Object.keys(table).filter((key) => typeof table[key] === "function" && table[key] !== (original || {})[key]);
    changed(first).forEach((key) => put(key, first[key]));
    return {
      value: first,
      prepare: (next) => {
        if (!isPlain(next)) return null;
        const keys = changed(next);
        return () => {
          for (const [key, entry] of ours) if (!keys.includes(key)) entry.show((original || {})[key] || null);
          for (const key of keys) ours.has(key) ? ours.get(key).show(next[key]) : put(key, next[key]);
        };
      },
    };
  }
  const name = call.args.filter((a) => typeof a === "string").pop() || "";
  if (call.kind === "append" || isComponent(first, name)) {
    const entry = createComponent(mod, name, first);
    return { value: entry.value, prepare: (next) => () => entry.show(next) };
  }
  if (typeof first === "function") {
    let current = first;
    return {
      value: (...args) => current(...args),
      prepare: (next) => (typeof next === "function" ? () => { current = next; } : null),
    };
  }
  return { value: first, prepare: (next) => (next === first ? () => {} : null) };
}

function createComponent(mod, name, first) {
  let current = first;
  let version = 0;
  const listeners = new Set();
  const subscribe = (listener) => {
    listeners.add(listener);
    return () => listeners.delete(listener);
  };
  const StandIn = (props) => {
    const shown = React.useSyncExternalStore(subscribe, () => version);
    return current && React.createElement(Guard, { key: shown, mod, name }, React.createElement(current, props));
  };
  StandIn.displayName = `Hot(${name})`;
  return {
    value: StandIn,
    show: (next) => {
      current = next;
      version++;
      listeners.forEach((listener) => listener());
    },
  };
}

/** The message and the nearest few places in the code; the rest of a React stack is the game's. */
const describe = (error) => String((error && error.stack) || error).split("\n").slice(0, 4).join("\n");

/** Without this, an error in one component makes React remove the game's whole UI. */
class Guard extends React.Component {
  constructor(props) {
    super(props);
    this.state = { error: null };
  }
  static getDerivedStateFromError(error) {
    return { error };
  }
  componentDidCatch(error) {
    this.props.mod.send(`error ${this.props.name}: ${describe(error)}`);
  }
  render() {
    const { error } = this.state;
    if (!error) return this.props.children;
    const style = { color: "#ffb4a8", backgroundColor: "rgba(60, 10, 5, 0.9)", padding: "6rem", fontSize: "13rem" };
    return React.createElement("div", { style }, `${this.props.mod.id}, ${this.props.name}: ${(error && error.message) || error}`);
  }
}

function connect(mod, port) {
  let wait = 2000;
  const open = () => {
    const socket = new WebSocket(`ws://127.0.0.1:${port}/`);
    socket.onopen = () => {
      wait = 2000;
      mod.send = (text) => socket.send(text);
    };
    socket.onmessage = (event) => update(mod, event.data);
    socket.onclose = () => {
      mod.send = () => {};
      setTimeout(open, wait);
      wait = Math.min(wait * 2, 15000); // the tool may simply not be running
    };
  };
  open();
}

/** "update <build> <length of the CSS> <mod id>", a line break, the CSS, and the module as a function body. */
function update(mod, message) {
  const end = message.indexOf("\n");
  const [kind, build, cssLength, ...id] = message.slice(0, end).split(" ");
  if (kind !== "update") return;
  if (!mod.registry) {
    mod.early = message;
    return;
  }
  try {
    if (id.join(" ") !== mod.id) throw new Error(`cimworks-ui is sending ${id.join(" ")}, but this page runs ${mod.id} on that port`);
    const css = message.slice(end + 1, end + 1 + Number(cssLength));
    const code = message.slice(end + 1 + Number(cssLength));

    mod.incoming = null;
    new Function(`${code}\n//# sourceURL=${mod.id}.hot${build}.mjs`)();
    const register = mod.incoming;
    if (!register) throw new Error(`the new build doesn't call hot("${mod.id}", ...); is it a production build?`);

    const calls = new Map(record(register, mod.registry).map((call) => [call.key, call]));
    const later = [];
    const commits = [];
    for (const [key, slot] of mod.slots) {
      const commit = slot.prepare(calls.get(key));
      commit ? commits.push(commit) : later.push(slot.place);
    }
    for (const [key, call] of calls) if (!mod.slots.has(key)) later.push(call.place);

    mod.register = register;
    showStyles(mod, css);
    commits.forEach((commit) => commit());
    requestAnimationFrame(() => mod.send(`shown ${build}`));
    if (later.length) mod.send(`reload ${later.join("; ")}`);
  } catch (error) {
    mod.send(`error build ${build} was not shown: ${describe(error)}`);
  }
}

function showStyles(mod, css) {
  const id = `cimworks-hot-${mod.id}`;
  let style = document.getElementById(id);
  if (!style && !css) return;
  if (!style) {
    style = document.createElement("style");
    style.id = id;
    document.head.appendChild(style);
  }
  style.textContent = css;
  const loaded = document.getElementById(mod.id); // the <link> the game made for the mod's .css
  if (loaded) loaded.remove();
}
