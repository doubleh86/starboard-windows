import assert from "node:assert/strict";
import test from "node:test";
import { createHarness } from "./rendererHarness.mjs";
import { themes } from "./themeFixtures.mjs";

const firstId = "20000000000000000000000000000001";
const secondId = "20000000000000000000000000000002";

function host(harness, type, payload, sessionId) {
  harness.deliver({ version: 2, type, payload, sessionId });
}

function upsert(harness, sessionId, state, exitCode = null, sessionGeneration = 1) {
  host(harness, "session-upsert", {
    name: "Very long terminal session title — 긴 터미널 세션 이름".repeat(5),
    state, exitCode, sessionGeneration, order: sessionId === firstId ? 0 : 1,
    canAddSession: true, startingDirectory: "C:\\Work", homeDirectory: "C:\\Home", shellKind: "pwsh",
  }, sessionId);
  return harness.api.sessions.get(sessionId);
}

function activate(harness, sessionId) {
  host(harness, "activate-session", {}, sessionId);
  harness.flushFrames();
}

function enterWindowed(harness) {
  host(harness, "panel-display-mode", { mode: "windowed" });
  host(harness, "panel-resize-affordance", { enabled: false });
  host(harness, "recover-layout", { clientLayoutRevision: 9 });
}

test("only the host's applied mode enables docking; Docked keeps its resize handle", () => {
  const harness = createHarness();
  const dock = harness.nodes.get("#dock-panel");
  const handle = harness.nodes.get("#panel-resize-zone");
  assert.equal(dock.hidden, true);
  host(harness, "panel-display-mode", { mode: "windowed" }, firstId);
  host(harness, "panel-display-mode", { mode: "unknown" });
  assert.equal(dock.hidden, true);
  harness.dispatch("click", dock);
  assert.equal(harness.posted.some((message) => message.type === "dock-panel"), false);

  enterWindowed(harness);
  assert.equal(dock.hidden, false);
  assert.equal(handle.dataset.resizeEnabled, "false");
  harness.dispatch("pointerdown", handle);
  assert.equal(harness.posted.some((message) => message.type === "begin-panel-resize"), false);
  dock.focus();
  harness.dispatch("click", dock);
  assert.equal(JSON.stringify(harness.posted.at(-1)), JSON.stringify({
    version: 2, type: "dock-panel", payload: { rendererInstanceId: "10000000000000000000000000000001" },
  }));
  assert.equal(dock.hidden, false);
  host(harness, "panel-display-mode", { mode: "windowed" });
  assert.equal(harness.document.activeElement, dock);
  host(harness, "panel-display-mode", { mode: "docked" });
  host(harness, "panel-resize-affordance", { enabled: true });
  assert.equal(dock.hidden, true);
  assert.equal(harness.document.activeElement, harness.nodes.get("#saved-tabs"));
  harness.dispatch("pointerdown", handle);
  assert.equal(harness.posted.at(-1).type, "begin-panel-resize");
});

test("repeated mode round trips keep tab order, output and scrollback while restoring Docked recovery", () => {
  const harness = createHarness();
  const ended = upsert(harness, firstId, "exited", 0, 2);
  const running = upsert(harness, secondId, "running", null, 3);
  host(harness, "session-error", { message: "shell이 종료됐습니다 (exit 0)." }, firstId);
  host(harness, "output", { sessionGeneration: 2, sequence: 1, data: "완료된 출력" }, firstId);
  host(harness, "output", { sessionGeneration: 3, sequence: 1, data: "이전 출력" }, secondId);
  activate(harness, secondId);
  const tabOrder = () => harness.nodes.get("#session-tabs").children.map((item) => item.children[0].id);
  const expectedOrder = [`session-tab-${firstId}`, `session-tab-${secondId}`];
  const terminal = running.terminal;
  const buffer = terminal.buffer.active;
  Object.assign(buffer, { viewportY: 12, baseY: 48, cursorY: 20 });

  for (const revision of [19, 20]) {
    host(harness, "panel-display-mode", { mode: "windowed" });
    host(harness, "panel-resize-affordance", { enabled: false });
    terminal.rows = 28;
    host(harness, "recover-layout", { clientLayoutRevision: revision });
    assert.equal(harness.posted.at(-1).payload.clientLayoutRevision, revision);
    assert.equal(harness.posted.at(-1).payload.rows, 28);
    assert.equal(ended.status.classList.contains("is-error"), false);
    assert.equal(ended.homeDirectoryButton.hidden, true);
    assert.equal(running.status.hidden, true);
    assert.deepEqual(tabOrder(), expectedOrder);
    assert.equal(harness.api.getActiveSessionId(), secondId);

    host(harness, "output", { sessionGeneration: 3, sequence: revision, data: `계속 ${revision}` }, secondId);
    host(harness, "panel-display-mode", { mode: "docked" });
    terminal.rows = 8;
    host(harness, "panel-resize-affordance", { enabled: true });
    assert.equal(harness.posted.at(-1).payload.clientLayoutRevision, 0);
    assert.equal(harness.posted.at(-1).payload.rows, 8);
    assert.equal(ended.status.classList.contains("is-error"), true);
    assert.equal(ended.homeDirectoryButton.hidden, false);
    assert.deepEqual(tabOrder(), expectedOrder);
    assert.equal(harness.api.getActiveSessionId(), secondId);
    assert.equal(buffer.viewportY, 12);
  }

  assert.equal(harness.api.sessions.get(secondId).terminal, terminal);
  assert.equal(running.sessionGeneration, 3);
  assert.deepEqual(terminal.writes, ["이전 출력", "계속 19", "계속 20"]);
  assert.deepEqual(ended.terminal.writes, ["완료된 출력"]);
  assert.equal(terminal.resetCount, 0);
  assert.equal(terminal.disposeCount, 0);
  terminal.completeWrites();
  assert.deepEqual(harness.posted.filter((message) => message.type === "output-ack")
    .map((message) => message.payload.sequence), [1, 19, 20]);
});

test("actual active lifecycle distinguishes neutral, unknown and warning outcomes", () => {
  const harness = createHarness();
  enterWindowed(harness);
  const first = upsert(harness, firstId, "starting");
  const second = upsert(harness, secondId, "running");
  activate(harness, firstId);
  assert.equal(first.status.hidden, true);
  upsert(harness, firstId, "exited", 0);
  host(harness, "session-error", { message: "shell이 종료됐습니다 (exit 0)." }, firstId);
  assert.equal(first.status.hidden, false);
  assert.equal(first.statusMessage.textContent, "세션 종료 · exit 0");
  assert.equal(first.status.classList.contains("is-error"), false);
  assert.equal(first.tabItem.dataset.neutralExit, "true");

  activate(harness, secondId);
  assert.equal(first.pane.hidden, true);
  assert.equal(second.pane.hidden, false);
  assert.equal(second.status.hidden, true);
  upsert(harness, secondId, "unknown", 0);
  assert.equal(second.state, "running");
  host(harness, "session-error", { message: "작업 요청이 실패했습니다." }, secondId);
  assert.equal(second.status.hidden, true);
  assert.equal(second.terminal.options.disableStdin, false);
  assert.equal(second.pane.querySelector(".session-operation-feedback").textContent, "작업 요청이 실패했습니다.");
  upsert(harness, secondId, "exited", null);
  assert.equal(second.statusMessage.textContent, "세션 종료 · 종료 코드 확인 불가 · 작업 요청이 실패했습니다.");
  assert.equal(second.status.classList.contains("is-error"), false);
  upsert(harness, secondId, "restarting", null, 2);
  assert.equal(second.status.hidden, true);
  assert.equal(second.terminal.options.disableStdin, false);

  upsert(harness, secondId, "exited", -1, 2);
  assert.equal(second.statusMessage.textContent, "세션 종료 · exit -1");
  assert.equal(second.status.getAttribute("role"), "alert");
  assert.equal(second.status.classList.contains("is-error"), true);
  upsert(harness, secondId, "failed", null, 2);
  host(harness, "session-error", { message: "시작 폴더가 없습니다." }, secondId);
  assert.equal(second.statusMessage.textContent, "시작 폴더가 없습니다.");
  assert.equal(second.tabItem.dataset.neutralExit, "false");

  host(harness, "panel-display-mode", { mode: "docked" });
  assert.equal(first.status.classList.contains("is-error"), true);
  assert.equal(first.statusMessage.textContent, "shell이 종료됐습니다 (exit 0).");
  assert.equal(first.homeDirectoryButton.hidden, false);
  assert.equal(first.recoveryMoreButton.hidden, true);
  assert.equal(first.terminal.options.disableStdin, false);
});

test("mode and status changes preserve search, selection and output, refit the mount, and gate input", () => {
  const harness = createHarness();
  const entry = upsert(harness, firstId, "running");
  activate(harness, firstId);
  entry.terminal.write("existing output");
  entry.terminal.selection = "existing";
  harness.api.showSearch(firstId);
  const search = harness.document.activeElement;
  search.value = "existing";
  enterWindowed(harness);
  const fitBefore = entry.fitAddon.fitCount;

  upsert(harness, firstId, "exited", 0);
  entry.terminal.rows = 20;
  harness.notifyResize(entry.mount);
  assert.equal(entry.fitAddon.fitCount, fitBefore + 1);
  assert.equal(harness.posted.at(-1).type, "resize");
  assert.equal(harness.posted.at(-1).payload.rows, 20);
  assert.equal(harness.posted.at(-1).payload.clientLayoutRevision, 9);
  assert.equal(entry.pane.dataset.ended, "true");
  assert.equal(entry.terminal.options.disableStdin, true);
  assert.equal(entry.terminal.getSelection(), "existing");
  assert.deepEqual(entry.terminal.writes, ["existing output"]);
  assert.equal(entry.terminal.resetCount, 0);
  assert.equal(entry.terminal.disposeCount, 0);
  assert.equal(harness.document.activeElement, search);
  assert.equal(search.value, "existing");
  const escapeSearch = harness.dispatch("keydown", search, { key: "Escape", code: "Escape" });
  assert.equal(escapeSearch.defaultPrevented, true);
  assert.equal(harness.document.activeElement, entry.terminal.textarea);

  entry.terminal.onInput("blocked");
  harness.dispatch("keydown", entry.terminal.textarea, { ctrlKey: true, code: "KeyV" });
  host(harness, "paste", { data: "stale clipboard data", sessionGeneration: 1 }, firstId);
  harness.dispatch("keydown", entry.terminal.textarea, { ctrlKey: true, code: "KeyC" });
  assert.equal(harness.posted.some((message) => ["input", "paste-request"].includes(message.type)), false);
  assert.equal(harness.posted.at(-1).type, "copy");
  assert.equal(harness.posted.at(-1).payload.data, "existing");

  harness.dispatch("click", entry.restartButton);
  assert.equal(harness.posted.at(-1).type, "restart-session");
  assert.equal(harness.posted.at(-1).sessionId, firstId);
  host(harness, "reset", {}, firstId);
  upsert(harness, firstId, "restarting", null, 2);
  entry.terminal.rows = 24;
  harness.notifyResize(entry.mount);
  assert.equal(harness.posted.at(-1).payload.rows, 24);
  upsert(harness, firstId, "running", null, 2);
  activate(harness, firstId);
  entry.terminal.onInput("running");
  assert.equal(entry.pane.dataset.ended, "false");
  assert.equal(harness.posted.at(-1).type, "input");
});

test("recovery disclosure preserves folder actions and keyboard focus", () => {
  const harness = createHarness();
  enterWindowed(harness);
  const entry = upsert(harness, firstId, "failed");
  upsert(harness, secondId, "running");
  activate(harness, firstId);
  const { recoveryMoreButton: more, recoveryHomeButton: home } = entry;
  assert.match(more.getAttribute("aria-label"), /복구 더보기$/);
  assert.equal(more.getAttribute("aria-controls"), home.id);
  assert.equal(home.hidden, true);
  harness.dispatch("click", more);
  assert.equal(more.getAttribute("aria-expanded"), "true");
  assert.equal(home.hidden, false);
  assert.equal(harness.document.activeElement, home);
  assert.equal(harness.dispatch("keydown", home, { key: "Escape", code: "Escape" }).defaultPrevented, true);
  assert.equal(home.hidden, true);
  assert.equal(harness.document.activeElement, more);

  harness.dispatch("click", more);
  activate(harness, secondId);
  assert.equal(home.hidden, true);
  activate(harness, firstId);
  harness.dispatch("click", more);
  harness.dispatch("click", home);
  const [folder, restart] = harness.posted.slice(-2);
  assert.equal(folder.type, "set-starting-directory");
  assert.equal(folder.payload.startingDirectory, "C:\\Home");
  assert.equal(restart.type, "restart-session");
  assert.equal(restart.sessionId, firstId);

  harness.dispatch("click", entry.changeDirectoryButton);
  const dialog = harness.document.querySelector("dialog[open]");
  assert.equal(dialog.className, "starting-directory-dialog");
  assert.equal(harness.document.activeElement.value, "C:\\Work");
  harness.dispatch("keydown", harness.document.activeElement, { key: "Escape", code: "Escape" });
  assert.equal(harness.document.querySelector("dialog[open]"), null);
});

test("refit retains the viewed scrollback line even when xterm shifts its viewport", () => {
  const harness = createHarness();
  enterWindowed(harness);
  const entry = upsert(harness, firstId, "running");
  activate(harness, firstId);
  const terminal = entry.terminal;
  const buffer = terminal.buffer.active;
  Object.assign(buffer, { viewportY: 0, baseY: 48, cursorY: 22 });
  entry.fitAddon.fit = () => {
    assert.equal(terminal.marker.line, 0);
    buffer.baseY += 3;
    buffer.viewportY += 3;
  };

  upsert(harness, firstId, "exited", 0);
  harness.notifyResize(entry.mount);
  assert.equal(buffer.viewportY, 0);
  assert.equal(terminal.marker.isDisposed, true);
});

test("theme palette and CRT opt-in update live in Windowed without rebuilding terminal", () => {
  const harness = createHarness();
  enterWindowed(harness);
  const entry = upsert(harness, firstId, "exited", 0);
  activate(harness, firstId);
  for (const theme of [...themes, themes[0]]) {
    host(harness, "apply-appearance", { fontFamily: "Cascadia Mono", fontSize: 14, theme });
    const root = harness.document.documentElement;
    assert.equal(root.dataset.crtTheme, theme.useCrtEffects.toString());
    assert.equal(root.style.getPropertyValue("--color-neutral"), theme.muted);
    assert.equal(root.style.getPropertyValue("--color-session-warning"), theme.ansiPalette[1]);
    assert.equal(entry.terminal.options.theme.background, theme.canvas);
    assert.equal(entry.status.hidden, false);
    assert.equal(entry.terminal.options.disableStdin, true);
  }
  assert.equal(entry.terminal.disposeCount, 0);
});
