import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { Script } from "node:vm";
import { buildRendererAssets } from "../build.mjs";

test("production build bundles the CRT renderer, xterm and shared styles as offline assets", async () => {
  const assets = await buildRendererAssets();
  assert.deepEqual([...assets.keys()].sort(), [
    "app.css", "app.js", "index.html", "xterm-LICENSE.txt", "xterm-addon-fit-LICENSE.txt",
    "xterm-addon-search-LICENSE.txt", "xterm-addon-web-links-LICENSE.txt",
  ]);

  const js = Buffer.from(assets.get("app.js")).toString("utf8");
  assert.doesNotThrow(() => new Script(js));
  assert.match(js, /useCrtEffects/);

  const css = Buffer.from(assets.get("app.css")).toString("utf8");
  assert.match(css, /\.xterm \.xterm-viewport\{/);
  assert.match(css, /--color-canvas:/);
  assert.match(css, /\.terminal-mount\.crt-effects \.xterm-rows:{1,2}after\{[^}]*repeating-linear-gradient\(/);
  assert.match(css, /\.saved-commands-dialog\{width:min\(460px,calc\(100% - 16px\)\);overflow-wrap:anywhere\}/);
  assert.match(css, /\.saved-commands-list code\{white-space:pre-wrap\}/);
  assert.match(css, /\.saved-tabs-actions\{[^}]*flex-wrap:wrap/);
  assert.doesNotMatch(css, /@import\b/);

  assert.deepEqual(assets.get("index.html"), await readFile(new URL("../src/index.html", import.meta.url)));
});
