import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";

// Use the shipped palettes and explicit opt-in, including CRT in interaction regressions.
const source = await readFile(new URL("../../../../Starboard.Modules.Preferences/Application/ThemeCatalog.cs", import.meta.url), "utf8");
export const themes = [...source.matchAll(/Create\("([^"]+)", ([^\n]+)\n\s+\[([^\]]+)\]\)(?: with\s*\{([^}]+)\})?/g)].map((match) => {
  const colors = [...match[2].matchAll(/"(#[0-9A-F]+)"/g)].map((color) => color[1]);
  return { name: match[1], canvas: colors[0], foreground: colors[1], muted: colors[2], accent: colors[3],
    cursor: colors[4], selection: colors[5], ansiPalette: [...match[3].matchAll(/"(#[0-9A-F]+)"/g)].map((color) => color[1]),
    useCrtEffects: /UseCrtEffects\s*=\s*true/.test(match[4] ?? "") };
});
assert.deepEqual(themes.map((theme) => theme.name), ["Dark", "Light", "One Dark", "Tokyo Night", "CRT Green"]);
assert.deepEqual(themes.map((theme) => theme.useCrtEffects), [false, false, false, false, true]);
