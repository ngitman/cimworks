// Copyright (c) 2026 Nicholas Gitman
// SPDX-License-Identifier: MIT

const fs = require("fs");
const path = require("path");
const webpack = require("webpack");

const id = "HotReloadToyUi";
const cssSource = path.join(__dirname, "src", "styles.css");

// The game loads <id>.css next to <id>.mjs. This copies styles.css there as it is.
class EmitStyles {
  apply(compiler) {
    compiler.hooks.thisCompilation.tap("EmitStyles", (compilation) => {
      compilation.fileDependencies.add(cssSource);
      compilation.hooks.processAssets.tap({ name: "EmitStyles", stage: webpack.Compilation.PROCESS_ASSETS_STAGE_ADDITIONAL }, () =>
        compilation.emitAsset(`${id}.css`, new webpack.sources.RawSource(fs.readFileSync(cssSource, "utf8"))));
    });
  }
}

// The game registers a UI module from this comment.
const header = `/**\n * Cities: Skylines II UI Module\n * Id: ${id}\n * Author: Cimworks\n * Version: 0.1.0\n * Dependencies: \n */`;

// Builds into dist, never into the game's Mods folder: the game may watch that one itself, and would then reload its
// whole UI page after every build. Copy dist to Mods\HotReloadToyUi once; cimworks-ui sends later builds from dist.
module.exports = {
  entry: { [id]: path.join(__dirname, "src", "index.js") },
  output: {
    path: path.join(__dirname, "dist"),
    filename: "[name].mjs",
    library: { type: "module" },
    publicPath: "coui://ui-mods/",
  },
  experiments: { outputModule: true },
  plugins: [
    new EmitStyles(),
    new webpack.BannerPlugin({ banner: header, raw: true, stage: webpack.Compilation.PROCESS_ASSETS_STAGE_REPORT }),
  ],
  devtool: false,
  performance: { hints: false },
};
