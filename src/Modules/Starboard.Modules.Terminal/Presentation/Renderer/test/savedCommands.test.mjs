import assert from "node:assert/strict";
import test from "node:test";
import { createHarness } from "./rendererHarness.mjs";

const first = "20000000000000000000000000000001";
const second = "20000000000000000000000000000002";
const renderer = "10000000000000000000000000000001";
const sample = { id: "example", name: "<img src=x> 예시", text: "  Write-Output '<b>한글</b>'  " };
const duplicate = { id: "duplicate", name: sample.name, text: "dotnet --version" };

function host(harness, type, payload, sessionId) {
  harness.deliver({ version: 2, type, payload, sessionId });
}

function upsert(harness, sessionId = first, state = "running", sessionGeneration = 7, name = "PowerShell") {
  host(harness, "session-upsert", {
    name, state, sessionGeneration, exitCode: null, order: sessionId === first ? 0 : 1,
    canAddSession: true, startingDirectory: "", homeDirectory: "", shellKind: "pwsh",
  }, sessionId);
}

function activate(harness, sessionId = first) {
  host(harness, "activate-session", {}, sessionId);
  harness.flushFrames();
}

function result(harness, request, operation, status = "succeeded", snapshot = undefined, extras = {}) {
  host(harness, "saved-command-operation-result", {
    requestId: request.payload.requestId, rendererInstanceId: renderer, operation, status, snapshot, ...extras,
  });
}

function lastRequest(harness, type) {
  const request = harness.posted.findLast((message) => message.type === type);
  assert.ok(request, `Expected ${type}`);
  return request;
}

function key(harness, keyName, options = {}) {
  return harness.dispatch("keydown", harness.document.activeElement, { key: keyName, code: keyName, ...options });
}

function activateButton(harness) {
  const focused = harness.document.activeElement;
  assert.equal(focused.tagName, "BUTTON");
  assert.notEqual(focused.disabled, true);
  if (key(harness, "Enter").defaultPrevented === false) {
    harness.dispatch("click", focused);
  }
}

function dialogs(harness) {
  return harness.document.body.children.filter((node) => node.tagName === "DIALOG" && node.open === true);
}

function open(harness) {
  harness.dispatch("click", harness.nodes.get("#saved-tabs"));
  harness.dispatch("click", harness.document.querySelector(".saved-commands-menu-item"));
  const [dialog] = dialogs(harness);
  assert.equal(dialog.getAttribute("aria-labelledby"), "saved-commands-title");
  return dialog;
}

function setup(commands = [sample], state = "running") {
  const harness = createHarness();
  if (state !== "absent") {
    upsert(harness, first, state);
    activate(harness);
  }
  const dialog = open(harness);
  result(harness, lastRequest(harness, "request-saved-commands"), "list", "succeeded", { revision: 7, commands });
  return { harness, dialog };
}

function click(harness, target) {
  assert.notEqual(target.disabled, true);
  harness.dispatch("pointerdown", target);
  harness.dispatch("click", target);
}

function buttonNamed(root, name) {
  for (const child of root.children) {
    if (child.tagName === "BUTTON" && child.textContent === name) {
      return child;
    }
    const match = buttonNamed(child, name);
    if (match !== undefined) {
      return match;
    }
  }
  return undefined;
}

function feedback(dialog) {
  return dialog.querySelector(".saved-commands-feedback").textContent;
}

function sendPaste(harness, request, data = sample.text, overrides = {}) {
  host(harness, "paste", {
    data, requestId: request.payload.requestId, sessionGeneration: request.payload.sessionGeneration,
    rendererInstanceId: request.payload.rendererInstanceId, ...overrides,
  }, request.sessionId);
}

function inputs(harness) {
  return harness.posted.filter(({ type }) => type === "input" || type === "saved-command-input")
    .map(({ sessionId, payload }) => [sessionId, payload.data]);
}

function selectionSetup() {
  const harness = createHarness();
  upsert(harness);
  activate(harness);
  const terminal = harness.api.sessions.get(first).terminal;
  terminal.selection = sample.text;
  terminal.focus();
  terminal.modes.sendFocusMode = true;
  return { harness, terminal };
}

function selectionContext(harness, terminal, options = {}) {
  return harness.dispatch("contextmenu", terminal.rowsElement, { button: 2, ...options });
}

function contextMenu(harness) {
  return harness.document.querySelector(".tab-context-menu");
}

function startSelectionDraft(harness) {
  activateButton(harness);
  const [dialog] = dialogs(harness);
  assert.equal(dialog.getAttribute("aria-labelledby"), "saved-commands-title");
  assert.equal(dialog.querySelector("form"), null);
  return { dialog, request: lastRequest(harness, "request-saved-commands") };
}

function editorFields(form) {
  return form.children.filter((child) => child.tagName === "LABEL").map((label) => label.children[0]);
}

function assertNoInputOrClipboard(harness) {
  assert.deepEqual(inputs(harness), []);
  assert.equal(harness.posted.some(({ type }) => ["copy", "copy-saved-command", "paste-request", "paste-saved-command"].includes(type)), false);
}

test("terminal body context menu captures exact selection and creates only on validated submit", () => {
  const { harness, terminal } = selectionSetup();
  const event = selectionContext(harness, terminal, { clientX: 795, clientY: 590 });
  assert.equal(event.defaultPrevented, true);
  assert.equal(terminal.nativeContextMenuCount, 0);
  const menu = contextMenu(harness);
  assert.equal(menu.getAttribute("role"), "menu");
  assert.equal(menu.style.left, "650px");
  assert.equal(menu.style.top, "572px");
  const item = buttonNamed(menu, "선택한 명령 저장…");
  assert.equal(harness.document.activeElement, item);
  assert.equal(item.getAttribute("role"), "menuitem");
  terminal.selection = "later selection";
  click(harness, item);
  const [dialog] = dialogs(harness);
  const request = lastRequest(harness, "request-saved-commands");
  assert.equal(contextMenu(harness), null);
  assert.deepEqual(Object.keys(request.payload).sort(), ["rendererInstanceId", "requestId"]);
  result(harness, request, "list", "succeeded", { revision: 12, commands: [] }, { rendererInstanceId: first });
  assert.equal(dialog.querySelector("form"), null);
  result(harness, request, "list", "succeeded", { revision: 12, commands: [] });
  const form = dialog.querySelector("form");
  const [name, text] = editorFields(form);
  assert.equal(harness.document.activeElement, name);
  assert.equal(name.value, "");
  assert.equal(text.value, sample.text);
  harness.dispatch("submit", form);
  assert.equal(harness.posted.some(({ type }) => type === "create-saved-command"), false);
  name.value = "한글 예시";
  harness.dispatch("submit", form);
  harness.dispatch("submit", form);
  const creates = harness.posted.filter(({ type }) => type === "create-saved-command");
  assert.equal(creates.length, 1);
  assert.equal(creates[0].payload.name, "한글 예시");
  assert.equal(creates[0].payload.text, sample.text);
  assert.equal(creates[0].payload.expectedRevision, 12);
  result(harness, creates[0], "create", "succeeded", { revision: 13, commands: [sample] });
  assert.equal(dialog.querySelector("code").textContent, sample.text);
  click(harness, buttonNamed(dialog, "닫기"));
  assert.equal(harness.document.activeElement, terminal.textarea);
  assertNoInputOrClipboard(harness);
});

test("both terminal context shortcuts prefill the editor and cancel without saving", () => {
  for (const [keyName, options] of [["ContextMenu", {}], ["F10", { shiftKey: true }]]) {
    const { harness, terminal } = selectionSetup();
    assert.equal(key(harness, keyName, options).defaultPrevented, true);
    assert.equal(contextMenu(harness).style.top, `${terminal.textarea.getBoundingClientRect().bottom}px`);
    const { dialog, request } = startSelectionDraft(harness);
    result(harness, request, "list", "succeeded", { revision: 7, commands: [] });
    const form = dialog.querySelector("form");
    const [name, text] = editorFields(form);
    assert.equal(text.value, sample.text);
    assert.equal(harness.document.activeElement, name);
    name.value = "취소할 명령";
    click(harness, buttonNamed(dialog, "취소"));
    assert.equal(dialog.querySelector("form"), null);
    harness.dispatch("submit", form);
    result(harness, request, "list", "succeeded", { revision: 8, commands: [] });
    assert.equal(dialog.querySelector("form"), null);
    assert.equal(key(harness, "Escape").defaultPrevented, true);
    assert.deepEqual(dialogs(harness), []);
    assert.equal(harness.document.activeElement, terminal.textarea);
    assert.equal(terminal.selection, sample.text);
    assert.equal(harness.posted.some(({ type }) => type === "create-saved-command"), false);
    assertNoInputOrClipboard(harness);
  }
});

test("terminal menu ignores invalid selections, TUI tracking, IME and an open dialog; tab menu is unchanged", () => {
  const { harness, terminal } = selectionSetup();
  const invalid = ["", " ", "first\r\nsecond", "a\tb", "a\u001bb", "a\u009bb", "a\u2028b", "a".repeat(2049)];
  for (const text of invalid) {
    terminal.selection = text;
    assert.equal(selectionContext(harness, terminal).defaultPrevented, false);
    assert.equal(key(harness, "F10", { shiftKey: true }).defaultPrevented, false);
    assert.equal(contextMenu(harness), null);
  }
  terminal.selection = sample.text;
  terminal.modes.mouseTrackingMode = "any";
  assert.equal(selectionContext(harness, terminal).defaultPrevented, false);
  assert.equal(key(harness, "ContextMenu").defaultPrevented, false);
  assert.equal(terminal.nativeContextMenuCount, invalid.length + 1);
  terminal.modes.mouseTrackingMode = "none";
  harness.dispatch("compositionstart", terminal.textarea);
  assert.equal(selectionContext(harness, terminal).defaultPrevented, false);
  assert.equal(key(harness, "ContextMenu").defaultPrevented, false);
  harness.dispatch("compositionend", terminal.textarea);
  assert.equal(key(harness, "ContextMenu", { isComposing: true }).defaultPrevented, false);
  assert.equal(contextMenu(harness), null);
  assert.equal(harness.posted.some(({ type }) => type === "request-saved-commands"), false);
  const tab = harness.api.sessions.get(first).tabButton;
  terminal.modes.sendFocusMode = false;
  assert.equal(harness.dispatch("contextmenu", tab, { button: 2 }).defaultPrevented, true);
  const menu = contextMenu(harness);
  for (const label of ["이름 변경", "시작 폴더 설정", "이 탭 구성 복제", "저장한 탭에 추가…"]) {
    assert.ok(buttonNamed(menu, label));
  }
  assert.equal(buttonNamed(menu, "선택한 명령 저장…"), undefined);
  key(harness, "Escape");
  assert.equal(harness.document.activeElement, tab);
  const dialog = open(harness);
  assert.equal(selectionContext(harness, terminal).defaultPrevented, false);
  assert.equal(harness.dispatch("keydown", terminal.textarea, { key: "ContextMenu", code: "ContextMenu" }).defaultPrevented, false);
  assert.deepEqual(dialogs(harness), [dialog]);
  assert.equal(contextMenu(harness), null);
  assert.equal(harness.posted.filter(({ type }) => type === "request-saved-commands").length, 1);
  assertNoInputOrClipboard(harness);
});

test("dismissal, tab and generation changes, and page teardown invalidate menus and late lists", () => {
  const { harness, terminal } = selectionSetup();
  upsert(harness, second);
  for (const dismiss of [() => key(harness, "Escape"), () => harness.dispatch("pointerdown", harness.document)]) {
    selectionContext(harness, terminal);
    const item = harness.document.activeElement;
    dismiss();
    assert.equal(contextMenu(harness), null);
    assert.equal(harness.document.activeElement, terminal.textarea);
    harness.dispatch("click", item);
    assert.equal(harness.posted.some(({ type }) => type === "request-saved-commands"), false);
  }
  selectionContext(harness, terminal);
  const staleItem = harness.document.activeElement;
  activate(harness, second);
  assert.equal(contextMenu(harness), null);
  assert.equal(harness.document.activeElement, harness.api.sessions.get(second).tabButton);
  harness.dispatch("click", staleItem);
  assert.deepEqual(dialogs(harness), []);

  const cancelLoad = [
    () => key(harness, "Escape"),
    () => activate(harness, second),
    () => upsert(harness, first, "running", 8),
    () => harness.dispatch("pagehide", harness.window),
  ];
  for (const dismiss of cancelLoad) {
    activate(harness);
    selectionContext(harness, terminal);
    const { request } = startSelectionDraft(harness);
    dismiss();
    assert.deepEqual(dialogs(harness), []);
    result(harness, request, "list", "succeeded", { revision: 7, commands: [] });
    assert.deepEqual(dialogs(harness), []);
  }
  assert.equal(harness.posted.some(({ type }) => type === "create-saved-command"), false);
  assertNoInputOrClipboard(harness);
});

test("moving focus away dismisses the selection menu without taking focus back", () => {
  const { harness, terminal } = selectionSetup();
  selectionContext(harness, terminal);
  const staleItem = harness.document.activeElement;
  const opener = harness.nodes.get("#saved-tabs");
  opener.focus();
  assert.equal(contextMenu(harness), null);
  assert.equal(harness.document.activeElement, opener);
  harness.dispatch("click", staleItem);
  assert.equal(harness.posted.some(({ type }) => type === "request-saved-commands"), false);
  assertNoInputOrClipboard(harness);
});

test("a host confirmation cancels a selection draft still waiting for its list", () => {
  const { harness, terminal } = selectionSetup();
  selectionContext(harness, terminal);
  const { dialog, request } = startSelectionDraft(harness);
  host(harness, "confirmation-request", {
    requestId: second, sessionGeneration: 7, kind: "paste", sessionName: "PowerShell", clipboardText: "one\ntwo",
  }, first);
  const [confirmation] = dialogs(harness);
  assert.equal(confirmation.className, "confirmation-dialog");
  assert.deepEqual(dialogs(harness), [confirmation]);
  result(harness, request, "list", "succeeded", { revision: 7, commands: [] });
  assert.equal(dialog.open, false);
  assert.equal(dialog.querySelector("form"), null);
  assert.equal(confirmation.contains(harness.document.activeElement), true);
  assert.equal(harness.posted.some(({ type }) => type === "create-saved-command"), false);
  assertNoInputOrClipboard(harness);
});

test("existing dropdown keeps the saved-tab section and keyboard access in a narrow viewport", () => {
  const harness = createHarness();
  host(harness, "saved-tabs-snapshot", {
    schemaVersion: 1, maximumSavedTabs: 20, runningTabCount: 0, maximumRunningTabs: 8,
    tabs: [{ savedTabId: first, name: "프로젝트 탭", startingDirectory: "C:\\Work", shellKind: "pwsh" }],
  });
  harness.window.innerWidth = 240;
  const opener = harness.nodes.get("#saved-tabs");
  opener.rect = { right: 228, bottom: 31 };
  opener.focus();
  activateButton(harness);
  const menu = harness.document.querySelector(".saved-tabs-menu");
  const [launch, manage, commands] = menu.children.filter((child) => child.tagName === "BUTTON");
  assert.equal(menu.style.right, "12px");
  assert.equal(menu.style.top, "31px");
  assert.equal(launch.querySelector(".saved-tab-launch-name").textContent, "프로젝트 탭");
  assert.equal(manage.textContent, "저장한 탭 관리…");
  assert.equal(commands.textContent, "저장한 명령…");
  assert.equal(harness.document.activeElement, launch);
  assert.equal(key(harness, "ArrowDown").defaultPrevented, true);
  assert.equal(harness.document.activeElement, manage);
  activateButton(harness);
  assert.equal(dialogs(harness)[0].className, "saved-tabs-dialog");
  dialogs(harness)[0].close();
  assert.equal(harness.document.activeElement, opener);

  activateButton(harness);
  assert.equal(key(harness, "End").defaultPrevented, true);
  assert.equal(harness.document.activeElement.textContent, "저장한 명령…");
  activateButton(harness);
  const [dialog] = dialogs(harness);
  const close = buttonNamed(dialog, "닫기");
  result(harness, lastRequest(harness, "request-saved-commands"), "list", "succeeded", { revision: 0, commands: [] });
  const add = buttonNamed(dialog, "명령 추가…");
  assert.equal(harness.document.activeElement, add);
  assert.equal(key(harness, "Tab", { shiftKey: true }).defaultPrevented, true);
  assert.equal(harness.document.activeElement, close);
  assert.equal(key(harness, "Tab").defaultPrevented, true);
  assert.equal(harness.document.activeElement, add);
  activateButton(harness);
  const form = dialog.querySelector("form");
  assert.equal(harness.document.activeElement, form.querySelector("textarea"));
  assert.equal(key(harness, "Escape", { isComposing: true }).defaultPrevented, false);
  assert.equal(dialog.querySelector("form"), form);
  key(harness, "Escape");
  assert.equal(dialog.querySelector("form"), null);
  key(harness, "Escape");
  assert.equal(dialogs(harness).length, 0);
  assert.equal(harness.document.activeElement, opener);
  assert.deepEqual(inputs(harness), []);
});

test("CRUD preserves text and unsaved drafts, validates single-line input and matches request IDs", () => {
  const { harness, dialog } = setup([sample, duplicate]);
  const rows = () => dialog.querySelector(".saved-commands-list").children;
  assert.equal(rows()[0].querySelector("h3").textContent, sample.name);
  assert.equal(rows()[0].querySelector("code").textContent, sample.text);
  assert.equal(rows()[0].querySelector("img"), null);
  assert.equal(rows()[0].querySelector("b"), null);

  click(harness, buttonNamed(dialog, "명령 추가…"));
  const form = dialog.querySelector("form");
  const [name, text] = form.children.filter((child) => child.tagName === "LABEL").map((label) => label.children[0]);
  assert.equal(name.value, "");
  assert.equal(text.value, "");
  assert.ok(form.children.some((child) => child.textContent.includes("비밀번호나 토큰")));
  name.value = "  빌드  ";
  for (const invalid of ["", "  ", "echo A\necho B", "echo A\u2028echo B", "echo\tA", "echo\u009bA", "x".repeat(2049)]) {
    text.value = invalid;
    harness.dispatch("submit", form);
    assert.match(feedback(dialog), /줄바꿈과 제어 문자/);
  }
  assert.equal(harness.posted.some(({ type }) => type === "create-saved-command"), false);
  text.value = sample.text;
  assert.equal(harness.dispatch("submit", form).defaultPrevented, true);
  const create = lastRequest(harness, "create-saved-command");
  assert.match(create.payload.requestId, /^[a-f0-9]{32}$/);
  assert.equal(create.payload.expectedRevision, 7);
  assert.equal(create.payload.name, "  빌드  ");
  assert.equal(create.payload.text, sample.text);
  result(harness, { payload: { requestId: first } }, "create", "succeeded", { revision: 8, commands: [] });
  result(harness, create, "delete", "succeeded", { revision: 8, commands: [] });
  assert.equal(dialog.querySelector("form"), form);
  result(harness, create, "create", "write-failed", { revision: 22, commands: [] }, { failureMessage: sample.text });
  assert.equal(dialog.querySelector("form"), form);
  assert.equal(name.value, "  빌드  ");
  assert.equal(text.value, sample.text);
  assert.match(feedback(dialog), /저장하지 못했습니다/);
  assert.equal(feedback(dialog).includes(sample.text), false);

  harness.dispatch("submit", form);
  const retry = lastRequest(harness, "create-saved-command");
  assert.notEqual(retry.payload.requestId, create.payload.requestId);
  assert.equal(retry.payload.expectedRevision, 7);
  const created = { ...sample, id: "new", name: "빌드" };
  result(harness, retry, "create", "succeeded", { revision: 8, commands: [sample, duplicate, created] });
  assert.equal(rows().length, 3);
  assert.equal(rows()[2].querySelector("h3").textContent, "빌드");

  click(harness, buttonNamed(rows()[1], "수정…"));
  const editor = dialog.querySelector("form");
  assert.equal(editor.querySelector("textarea").value, sample.name);
  harness.dispatch("submit", editor);
  const update = lastRequest(harness, "update-saved-command");
  assert.equal(update.payload.id, duplicate.id);
  assert.equal(update.payload.expectedRevision, 8);
  assert.equal(update.payload.text, duplicate.text);
  const updated = { ...duplicate, text: "새 본문" };
  result(harness, update, "update", "succeeded", { revision: 9, commands: [sample, updated, created] });

  click(harness, buttonNamed(rows()[1], "삭제"));
  const remove = lastRequest(harness, "delete-saved-command");
  assert.deepEqual(Object.keys(remove.payload).sort(), ["expectedRevision", "id", "rendererInstanceId", "requestId"]);
  assert.equal(remove.payload.id, duplicate.id);
  assert.equal(remove.payload.expectedRevision, 9);
  result(harness, remove, "delete", "succeeded", { revision: 10, commands: [sample, created] });
  assert.equal(rows().length, 2);
  click(harness, buttonNamed(rows()[0], "수정…"));
  click(harness, buttonNamed(dialog, "취소"));
  assert.equal(rows()[0].querySelector("code").textContent, sample.text);
  assert.deepEqual(inputs(harness), []);
});

test("copy remains usable without a ready tab, waits for success, then refreshes on revision conflict", () => {
  const { harness, dialog } = setup([sample], "starting");
  assert.equal(buttonNamed(dialog, "현재 탭에 붙여넣기: PowerShell").disabled, true);
  assert.match(dialog.querySelector(".saved-commands-target").textContent, /PowerShell \(준비되지 않음\)/);
  click(harness, buttonNamed(dialog, "복사"));
  const firstCopy = lastRequest(harness, "copy-saved-command");
  assert.deepEqual(Object.keys(firstCopy.payload).sort(), ["expectedRevision", "id", "rendererInstanceId", "requestId"]);
  assert.doesNotMatch(feedback(dialog), /복사했습니다/);
  result(harness, firstCopy, "copy", "clipboard-failed", undefined, { failureMessage: sample.text });
  assert.equal(feedback(dialog), "명령을 클립보드에 복사하지 못했습니다.");
  click(harness, buttonNamed(dialog, "복사"));
  const retry = lastRequest(harness, "copy-saved-command");
  result(harness, firstCopy, "copy");
  result(harness, retry, "copy", "succeeded", undefined, { rendererInstanceId: second });
  assert.doesNotMatch(feedback(dialog), /복사했습니다/);
  result(harness, retry, "copy");
  assert.equal(feedback(dialog), "명령을 클립보드에 복사했습니다.");
  assert.equal(dialog.querySelector(".saved-commands-feedback").getAttribute("role"), "status");

  click(harness, buttonNamed(dialog, "복사"));
  result(harness, lastRequest(harness, "copy-saved-command"), "copy", "revision-conflict");
  assert.match(feedback(dialog), /갱신된 목록/);
  result(harness, lastRequest(harness, "request-saved-commands"), "list", "succeeded", { revision: 8, commands: [duplicate] });
  assert.match(feedback(dialog), /갱신된 목록/);
  click(harness, buttonNamed(dialog, "복사"));
  const current = lastRequest(harness, "copy-saved-command");
  assert.equal(current.payload.expectedRevision, 8);
  assert.equal(current.payload.id, duplicate.id);
  assert.deepEqual(inputs(harness), []);
});

test("paste click sends only the item reference and target; matching host paste uses xterm exactly once", () => {
  const { harness, dialog } = setup();
  const paste = buttonNamed(dialog, "현재 탭에 붙여넣기: PowerShell");
  assert.equal(paste.disabled, false);
  click(harness, paste);
  harness.dispatch("click", paste);
  const requests = harness.posted.filter(({ type }) => type === "paste-saved-command");
  assert.equal(requests.length, 1);
  const [request] = requests;
  assert.equal(request.sessionId, first);
  assert.deepEqual(JSON.parse(JSON.stringify(request.payload)), {
    requestId: request.payload.requestId, id: sample.id, expectedRevision: 7, sessionGeneration: 7, rendererInstanceId: renderer,
  });
  assert.deepEqual(inputs(harness), []);
  assert.equal(harness.posted.some(({ type }) => type === "copy" || type === "copy-saved-command" || type === "paste-request"), false);

  host(harness, "paste", { data: "unrelated clipboard", sessionGeneration: 7 }, first);
  result(harness, request, "paste");
  assert.deepEqual(inputs(harness), []);
  sendPaste(harness, request);
  sendPaste(harness, request);
  assert.deepEqual(inputs(harness), [[first, sample.text]]);
  const delivery = lastRequest(harness, "saved-command-input");
  assert.equal(delivery.payload.requestId, request.payload.requestId);
  assert.equal(delivery.payload.sessionGeneration, 7);
  assert.equal(delivery.payload.rendererInstanceId, renderer);
  assert.equal(harness.posted.some(({ type }) => type === "input"), false);
  assert.equal(dialog.open, false);
  assert.equal(harness.document.activeElement, harness.api.sessions.get(first).terminal.textarea);
});

test("saved command uses actual xterm bracketed mode and ordinary input remains unchanged", () => {
  const { harness, dialog } = setup();
  const terminal = harness.api.sessions.get(first).terminal;
  terminal.bracketedPasteMode = true;
  click(harness, buttonNamed(dialog, "현재 탭에 붙여넣기: PowerShell"));
  sendPaste(harness, lastRequest(harness, "paste-saved-command"));
  assert.equal(lastRequest(harness, "saved-command-input").payload.data, `\u001b[200~${sample.text}\u001b[201~`);
  terminal.onInput("user input");
  assert.equal(lastRequest(harness, "input").payload.data, "user input");
});

test("holding Enter on the paste button cannot repeat into the terminal after focus returns", () => {
  const { harness, dialog } = setup();
  buttonNamed(dialog, "현재 탭에 붙여넣기: PowerShell").focus();
  activateButton(harness);
  sendPaste(harness, lastRequest(harness, "paste-saved-command"));
  assert.equal(key(harness, "Enter", { repeat: true }).defaultPrevented, true);
  assert.deepEqual(inputs(harness), [[first, sample.text]]);
  harness.dispatch("keyup", harness.document.activeElement, { code: "Enter" });
  assert.equal(key(harness, "Enter").defaultPrevented, false);
});

test("a host confirmation invalidates a queued paste and disables the action until dismissed", () => {
  const { harness, dialog } = setup();
  const paste = buttonNamed(dialog, "현재 탭에 붙여넣기: PowerShell");
  click(harness, paste);
  const request = lastRequest(harness, "paste-saved-command");
  host(harness, "confirmation-request", {
    requestId: second, sessionGeneration: 7, kind: "paste", sessionName: "PowerShell", clipboardText: "one\ntwo",
  }, first);
  assert.equal(paste.disabled, true);
  assert.match(feedback(dialog), /대상 탭이 변경되었거나 준비되지 않았습니다/);
  sendPaste(harness, request);
  assert.deepEqual(inputs(harness), []);
  host(harness, "confirmation-cancel", { requestId: second, sessionGeneration: 7 }, first);
  assert.equal(paste.disabled, false);
});

for (const [description, invalidate] of [
  ["active tab switches away and back", (harness) => {
    upsert(harness, second, "running", 1, "WSL");
    activate(harness, second);
    activate(harness, first);
  }],
  ["session restarts in a new generation", (harness) => upsert(harness, first, "running", 8)],
  ["session is reset", (harness) => host(harness, "reset", {}, first)],
  ["session closes", (harness) => host(harness, "remove-session", {}, first)],
  ["reply is for a different renderer", (harness, request) => sendPaste(harness, request, sample.text, { rendererInstanceId: second })],
  ["host rejects the target", (harness, request) => result(harness, request, "paste", "target-changed", undefined,
    { failureMessage: sample.text })],
]) {
  test(`paste request is rejected when ${description}`, () => {
    const { harness, dialog } = setup();
    click(harness, buttonNamed(dialog, "현재 탭에 붙여넣기: PowerShell"));
    const request = lastRequest(harness, "paste-saved-command");
    invalidate(harness, request);
    assert.match(feedback(dialog), /대상 탭이 변경되었거나 준비되지 않았습니다/);
    assert.equal(feedback(dialog).includes(sample.text), false);
    sendPaste(harness, request);
    assert.deepEqual(inputs(harness), []);
    assert.equal(dialog.open, true);
  });
}

test("explicit close, late responses, malformed paste and no-host mode never create terminal input", () => {
  const { harness, dialog } = setup();
  click(harness, buttonNamed(dialog, "현재 탭에 붙여넣기: PowerShell"));
  const cancelled = lastRequest(harness, "paste-saved-command");
  click(harness, buttonNamed(dialog, "닫기"));
  sendPaste(harness, cancelled);
  const reopened = open(harness);
  result(harness, lastRequest(harness, "request-saved-commands"), "list", "succeeded", { revision: 7, commands: [sample] });
  click(harness, buttonNamed(reopened, "현재 탭에 붙여넣기: PowerShell"));
  const fresh = lastRequest(harness, "paste-saved-command");
  sendPaste(harness, cancelled);
  assert.equal(reopened.open, true);
  sendPaste(harness, fresh, `${sample.text}\n`);
  assert.match(feedback(reopened), /붙여넣지 못했습니다/);
  assert.deepEqual(inputs(harness), []);

  const offline = createHarness({ hasHost: false });
  const offlineDialog = open(offline);
  assert.match(feedback(offlineDialog), /연결되지 않아/);
  assert.equal(buttonNamed(offlineDialog, "명령 추가…"), undefined);
  assert.equal(buttonNamed(offlineDialog, "현재 탭에 붙여넣기"), undefined);
  key(offline, "Escape");
  assert.equal(offlineDialog.open, false);
  assert.deepEqual(offline.posted, []);
});
