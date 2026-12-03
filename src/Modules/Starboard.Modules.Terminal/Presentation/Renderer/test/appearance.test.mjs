import assert from "node:assert/strict";
import test from "node:test";
import { readFile } from "node:fs/promises";
import { createHarness } from "./rendererHarness.mjs";
import { themes } from "./themeFixtures.mjs";

const id = "10000000000000000000000000000001";
const other = "10000000000000000000000000000002";
function appearance(useCrtEffects, canvas = "#070D09") {
  return { fontFamily: "Cascadia Mono", fontSize: 14, theme: {
    canvas, foreground: "#A8DFB4", muted: "#63846C", accent: "#30F66C",
    cursor: "#30F66C", selection: "#1D4C2D",
    ansiPalette: Array.from({ length: 16 }, (_, i) => `#${i.toString(16).repeat(6)}`),
    ...(useCrtEffects === undefined ? {} : { useCrtEffects }),
  } };
}
function apply(h, payload, type = "apply-appearance") {
  h.deliver({ version: 2, type, payload });
}
function add(h, sessionId = id, order = 0) {
  h.deliver({ version: 2, type: "session-upsert", sessionId, payload: {
    name: "tab", state: "running", exitCode: null, order, canAddSession: true,
    sessionGeneration: 7, startingDirectory: "C:\\Work", homeDirectory: "", shellKind: "pwsh",
  } });
  return h.api.sessions.get(sessionId);
}

test("initial/live explicit effects apply to existing and new tabs and clear on flat/legacy rollback", () => {
  const h = createHarness();
  apply(h, appearance(true), "initialize");
  const first = add(h);
  const second = add(h, other, 1);
  for (const entry of [first, second]) {
    assert.equal(entry.mount.classList.contains("crt-effects"), true);
    assert.equal(entry.terminal.options.theme.background, "#070D09");
  }
  for (const value of [false, true, undefined, true, false]) {
    apply(h, appearance(value, "#ffffff"));
    for (const entry of [first, second]) {
      assert.equal(entry.mount.classList.contains("crt-effects"), value === true);
      assert.equal(entry.terminal.options.theme.background, "#ffffff");
      assert.equal(entry.terminal.options.theme.red, "#111111");
      assert.equal(entry.terminal.options.theme.brightWhite, "#ffffff");
      assert.equal(entry.terminal.options.fontFamily, "Cascadia Mono");
    }
    assert.equal(h.document.documentElement.style.getPropertyValue("--color-canvas"), "#ffffff");
  }
});

for (const [missing, capability] of [
  ["DOM rows", { domRenderer: false }],
  ["text shadow", { cssSupports: (property) => property !== "text-shadow" }],
  ["scanline gradient", { cssSupports: (property) => property !== "background-image" }],
]) {
  test(`unsupported ${missing} retains readable palette only`, () => {
    const h = createHarness(capability);
    const entry = add(h);
    apply(h, appearance(true), "initialize");
    assert.equal(entry.mount.classList.contains("crt-effects"), false);
    assert.equal(entry.terminal.options.theme.foreground, "#A8DFB4");
    assert.equal(entry.terminal.options.theme.cursor, "#30F66C");
    assert.equal(entry.terminal.options.theme.selectionBackground, "#1D4C2D");
  });
}

test("loss of DOM text surface clears effects on the next appearance update", () => {
  const h = createHarness();
  const entry = add(h);
  apply(h, appearance(true));
  assert.equal(entry.mount.classList.contains("crt-effects"), true);
  entry.terminal.rowsElement.remove();
  apply(h, appearance(true));
  assert.equal(entry.mount.classList.contains("crt-effects"), false);
});

test("theme transitions preserve session identity, focus, input, pending output and ACK ordering", () => {
  const h = createHarness();
  const entry = add(h);
  add(h, other, 1);
  h.deliver({ version: 2, type: "activate-session", sessionId: id, payload: {} });
  h.flushFrames();
  entry.terminal.focus();
  const focused = h.document.activeElement;
  const focusCount = entry.terminal.focusCount;
  const order = [...h.api.sessions.keys()];
  h.posted.length = 0;
  for (let sequence = 1; sequence <= 3; sequence++) {
    h.deliver({ version: 2, type: "output", sessionId: id,
      payload: { sessionGeneration: 7, sequence, data: `한글\u001b[31m${sequence}` } });
    apply(h, appearance(sequence !== 2));
  }
  assert.equal(h.api.sessions.get(id), entry);
  assert.equal(entry.sessionGeneration, 7);
  assert.equal(entry.startingDirectory, "C:\\Work");
  assert.equal(entry.terminal.disposeCount, 0);
  assert.equal(entry.terminal.resetCount, 0);
  assert.equal(h.document.activeElement, focused);
  assert.equal(entry.terminal.focusCount, focusCount);
  assert.deepEqual([...h.api.sessions.keys()], order);
  assert.equal(h.posted.some(m => m.type === "output-ack"), false);
  assert.deepEqual(entry.terminal.writes, ["한글\u001b[31m1", "한글\u001b[31m2", "한글\u001b[31m3"]);
  entry.terminal.completeWrites();
  assert.deepEqual(h.posted.filter(m => m.type === "output-ack").map(m => m.payload.sequence), [1, 2, 3]);
  h.dispatch("keydown", entry.terminal.textarea, { code: "KeyC", ctrlKey: true });
  entry.terminal.onInput("한글 입력");
  assert.deepEqual(h.posted.filter(m => m.type === "input").map(m => m.payload.data), ["\u0003", "한글 입력"]);
  assert.equal(h.posted.some(m => ["restart-session", "select-session", "reorder-session"].includes(m.type)), false);
});

test("effect CSS clips static scanlines without trapping selected glyphs below the selection", async () => {
  const css = await readFile(new URL("../src/styles.css", import.meta.url), "utf8");
  const rules = [...css.matchAll(/([^{}]+)\{([^{}]*)\}/g)].filter(m => m[1].includes("crt-effects"));
  assert.equal(rules.length, 3);
  for (const [, selector, declarations] of rules) {
    assert.match(selector, /\.terminal-mount\.crt-effects \.xterm-rows/);
    assert.doesNotMatch(declarations, /animation|transition|filter\s*:|backdrop-filter/);
  }
  const overlay = rules.find(m => m[1].includes("::after"))[2];
  assert.match(overlay, /pointer-events:\s*none/);
  assert.match(overlay, /position:\s*absolute/);
  assert.match(overlay, /inset:\s*0/);
  assert.match(overlay, /z-index:\s*0\s*;/);
  const gradient = overlay.match(/background-image:\s*([^;]+);/)[1];
  assert.match(gradient, /^repeating-linear-gradient\(to bottom,/);
  const glyphs = rules.find(m => m[1].trim().endsWith("span"))[2];
  const shadow = glyphs.match(/text-shadow:\s*([^;]+);/)[1];
  assert.match(shadow, /0 0 1px color-mix\(in srgb, currentColor .*0 0 3px color-mix\(in srgb, currentColor/);
  const container = rules.find(m => m[1].trim().endsWith(".xterm-rows"))[2];
  assert.match(container, /^\s*position:\s*relative;\s*overflow:\s*hidden;\s*$/);

  const cssDeclarations = new Map([["text-shadow", shadow], ["background-image", gradient]]);
  const h = createHarness({ cssSupports: (property, value) => cssDeclarations.get(property) === value });
  const entry = add(h);
  apply(h, appearance(true));
  assert.equal(entry.mount.classList.contains("crt-effects"), true);
  h.deliver({ version: 2, type: "activate-session", sessionId: id, payload: {} });
  h.api.showSearch(id);
  h.api.startRename(id);
  const search = h.document.querySelector(".terminal-search");
  const editor = h.document.querySelector(".tab-name-dialog");
  assert.ok(search);
  assert.ok(editor);
  assert.equal(entry.mount.contains(search), false);
  assert.equal(entry.mount.contains(editor), false);
  assert.equal(entry.mount.contains(entry.status), false);
  assert.equal(h.nodes.get("#session-tabs").classList.contains("crt-effects"), false);
});

for (const flat of themes.filter(theme => theme.useCrtEffects === false)) {
  test(`catalog CRT/live/${flat.name} transitions preserve search, composition routing and clipboard`, () => {
    const h = createHarness();
    const entry = add(h);
    add(h, other, 1);
    h.deliver({ version: 2, type: "activate-session", sessionId: id, payload: {} });
    h.flushFrames();
    entry.terminal.focus();
    entry.terminal.selection = "선택 output";
    const crt = themes.find(theme => theme.useCrtEffects === true);
    for (const [index, theme] of [flat, crt, flat].entries()) {
      apply(h, { fontFamily: "Cascadia Mono", fontSize: 13, theme }, index === 0 ? "initialize" : "apply-appearance");
      h.flushFrames();
      assert.equal(entry.mount.classList.contains("crt-effects"), theme.useCrtEffects);
      assert.equal(entry.terminal.options.cursorStyle, "block");
      assert.equal(entry.terminal.getSelection(), "선택 output");
      assert.equal(entry.terminal.options.theme.red, theme.ansiPalette[1]);
      assert.equal(entry.terminal.options.theme.yellow, theme.ansiPalette[3]);
      h.posted.length = 0;
      // Composing shortcuts must not invoke application actions; this does not emulate an IME engine.
      for (const code of ["KeyC", "KeyV", "KeyF"]) {
        h.dispatch("keydown", entry.terminal.textarea, { code, ctrlKey: true, isComposing: true });
      }
      assert.equal(h.posted.some(m => ["copy", "paste-request", "input"].includes(m.type)), false);
      for (const shiftKey of [false, true]) {
        h.dispatch("keydown", entry.terminal.textarea, { code: "KeyC", ctrlKey: true, shiftKey });
      }
      assert.deepEqual(h.posted.filter(m => m.type === "copy").map(m => m.payload.data), ["선택 output", "선택 output"]);
      h.dispatch("keydown", entry.terminal.textarea, { code: "KeyV", ctrlKey: true });
      assert.equal(h.posted.filter(m => m.type === "paste-request").length, 1);
      h.deliver({ version: 2, type: "paste", sessionId: id, payload: { data: "붙여넣기", sessionGeneration: 7 } });
      assert.deepEqual(h.posted.filter(m => m.type === "input").map(m => m.payload.data), ["붙여넣기"]);
    }

    h.api.showSearch(id);
    const input = h.document.querySelector(".terminal-search-input");
    input.value = "한글 query";
    const searches = [];
    entry.searchAddon.findNext = (term, options) => { searches.push({ term, options }); return true; };
    entry.searchAddon.findPrevious = entry.searchAddon.findNext;
    for (const theme of [crt, flat]) {
      const focusCount = entry.terminal.focusCount;
      apply(h, { fontFamily: "Cascadia Mono", fontSize: 13, theme });
      h.flushFrames();
      assert.equal(h.document.activeElement, input);
      assert.equal(input.value, "한글 query");
      assert.equal(entry.terminal.focusCount, focusCount);
      h.posted.length = 0;
      assert.equal(h.dispatch("keydown", input, { key: "Enter", code: "Enter", isComposing: true }).defaultPrevented, false);
      assert.equal(h.dispatch("keydown", input, { key: "Escape", code: "Escape", isComposing: true }).defaultPrevented, false);
      assert.equal(h.document.querySelector(".terminal-search-input"), input);
      const before = searches.length;
      h.dispatch("input", input);
      h.dispatch("keydown", input, { key: "Enter", code: "Enter", shiftKey: true });
      assert.equal(searches.length, before + 2);
      assert.equal(searches.at(-1).term, "한글 query");
      assert.equal(searches.at(-1).options.decorations.activeMatchBackground, theme.accent);
      assert.equal(searches.at(-1).options.decorations.matchBackground, theme.selection);
      assert.equal(h.posted.some(m => m.type === "input"), false);
    }
    h.dispatch("keydown", input, { key: "Escape", code: "Escape" });
    assert.equal(h.document.querySelector(".terminal-search-input"), null);
    assert.equal(h.document.activeElement, entry.terminal.textarea);
    assert.equal(entry.terminal.resetCount, 0);
    assert.equal(entry.terminal.disposeCount, 0);
  });
}

test("repeated CRT transitions drain 4 Mi code units without lost output, duplicate ACKs or session replacement", () => {
  const h = createHarness();
  const entry = add(h);
  add(h, other, 1);
  h.deliver({ version: 2, type: "activate-session", sessionId: id, payload: {} });
  h.flushFrames();
  entry.terminal.focus();
  const focused = h.document.activeElement;
  const chunk = "한글\u001b[31mX".repeat(1024);
  assert.equal(chunk.length, 8192);
  h.posted.length = 0;
  for (let sequence = 1; sequence <= 512; sequence++) {
    h.deliver({ version: 2, type: "output", sessionId: id,
      payload: { sessionGeneration: 7, sequence, data: chunk } });
    if (sequence % 8 === 0) {
      apply(h, { fontFamily: "Cascadia Mono", fontSize: 13, theme: themes[(sequence / 8) % themes.length] });
      h.flushFrames();
    }
    if (sequence % 32 === 0) { entry.terminal.completeWrites(); }
  }
  assert.equal(entry.terminal.writes.length, 512);
  assert.equal(entry.terminal.writes.every(data => data === chunk), true);
  assert.deepEqual(h.posted.filter(m => m.type === "output-ack").map(m => m.payload.sequence),
    Array.from({ length: 512 }, (_, index) => index + 1));
  assert.equal(entry.terminal.writeCallbacks.length, 0);
  assert.equal(h.api.sessions.get(id), entry);
  assert.deepEqual([...h.api.sessions.keys()], [id, other]);
  assert.equal(entry.sessionGeneration, 7);
  assert.equal(entry.startingDirectory, "C:\\Work");
  assert.equal(entry.terminal.resetCount, 0);
  assert.equal(entry.terminal.disposeCount, 0);
  assert.equal(h.document.activeElement, focused);
  assert.equal(h.frameCount(), 0);
  assert.equal(h.posted.some(m => ["restart-session", "select-session", "reorder-session"].includes(m.type)), false);
});
