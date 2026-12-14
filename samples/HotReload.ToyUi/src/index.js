// Copyright (c) 2026 Nicholas Gitman
// SPDX-License-Identifier: MIT

import { hot } from "./cimworks-hot";

const React = window.React;

// Tells the game to load HotReloadToyUi.css next to this module.
export const hasCSS = true;

const { bindValue, trigger, useValue } = window["cs2/api"];
// From the C# sample, HotReload.ToyMod. Without it, the fallback text shows.
const text$ = bindValue("hotReloadToyMod", "text", "C# sample not running");

// Change the text or the color in styles.css while the game runs.
function Badge() {
  const text = useValue(text$);
  const [clicks, setClicks] = React.useState(0);
  const onClick = () => {
    setClicks(clicks + 1);
    trigger("hotReloadToyMod", "click");
  };
  return React.createElement("div", { className: "hot-toy-badge", onClick }, `UI v1, clicked ${clicks} times since it loaded | ${text}`);
}

const register = (moduleRegistry) => {
  moduleRegistry.append("GameTopLeft", Badge);
};

// In a production build webpack drops the hot reload code completely.
export default process.env.NODE_ENV === "production" ? register : hot("HotReloadToyUi", register);
