const MaximumCommands = 50;
const MaximumNameLength = 80;
const MaximumTextLength = 2_048;
const ForbiddenCharacters = /[\u0000-\u001f\u007f-\u009f\u2028\u2029]/u;

type SavedCommand = { id: string; name: string; text: string };
type Snapshot = { revision: number; commands: SavedCommand[] };
type Operation = "list" | "create" | "update" | "delete" | "copy" | "paste";
export type SavedCommandGlobalRequest = "request-saved-commands" | "create-saved-command" | "update-saved-command" |
  "delete-saved-command" | "copy-saved-command";
type Reference = { id: string; expectedRevision: number };
type Draft = { revision: number; command?: SavedCommand; initialText?: string };
type Pending = { requestId: string; operation: Operation; target?: SavedCommandTarget; keepFeedback?: boolean };

export type SavedCommandTarget = {
  sessionId: string;
  sessionGeneration: number;
  rendererInstanceId: string;
  name: string;
  ready: boolean;
};

const TargetChanged = "붙여넣기 대상 탭이 변경되었거나 준비되지 않았습니다. 대상 탭을 확인한 후 다시 시도하세요.";
const ListChanged = "목록이 변경되었습니다. 갱신된 목록에서 항목을 다시 선택하세요.";

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && Array.isArray(value) === false;
}

function isName(value: unknown): value is string {
  return typeof value === "string" && value.trim().length > 0 && value.trim().length <= MaximumNameLength &&
    ForbiddenCharacters.test(value) === false;
}

export function isCommandText(value: unknown): value is string {
  return typeof value === "string" && value.length <= MaximumTextLength &&
    value.trim().length > 0 && ForbiddenCharacters.test(value) === false;
}

function parseSnapshot(value: unknown): Snapshot | undefined {
  if (isRecord(value) === false || typeof value.revision !== "number" || Number.isSafeInteger(value.revision) === false ||
      value.revision < 0 || Array.isArray(value.commands) === false || value.commands.length > MaximumCommands) {
    return undefined;
  }
  const commands: SavedCommand[] = [];
  const ids = new Set<string>();
  for (const command of value.commands) {
    if (isRecord(command) === false || typeof command.id !== "string" || command.id.length === 0 ||
        ids.has(command.id) === true || isName(command.name) === false || isCommandText(command.text) === false) {
      return undefined;
    }
    ids.add(command.id);
    commands.push({ id: command.id, name: command.name, text: command.text });
  }
  return { revision: value.revision, commands };
}

function failureLabel(operation: Operation, status: unknown): string {
  switch (status) {
    case "revision-conflict":
    case "not-found":
      return ListChanged;
    case "target-changed":
    case "target-unavailable":
      return TargetChanged;
    case "invalid-input":
      return "이름과 명령을 확인하세요. 줄바꿈과 제어 문자는 사용할 수 없습니다.";
    case "limit-reached":
      return `저장한 명령은 최대 ${MaximumCommands}개입니다.`;
    default:
      if (operation === "list") {
        return "저장한 명령을 불러오지 못했습니다.";
      }
      if (operation === "copy") {
        return "명령을 클립보드에 복사하지 못했습니다.";
      }
      if (operation === "paste") {
        return "현재 탭에 명령을 붙여넣지 못했습니다.";
      }
      return "변경을 저장하지 못했습니다. 다시 시도하세요.";
  }
}

function button(label: string, onClick?: () => void): HTMLButtonElement {
  const element = document.createElement("button");
  element.type = onClick === undefined ? "submit" : "button";
  element.textContent = label;
  if (onClick !== undefined) {
    element.addEventListener("click", onClick);
  }
  return element;
}

function sameReadyTarget(target: SavedCommandTarget, current: SavedCommandTarget | undefined): boolean {
  return current?.ready === true && current.sessionId === target.sessionId &&
    current.sessionGeneration === target.sessionGeneration && current.rendererInstanceId === target.rendererInstanceId;
}

export class SavedCommandsDialog {
  private dialog: HTMLDialogElement | undefined;
  private snapshot: Snapshot | undefined;
  private pending: Pending | undefined;
  private draft: Draft | undefined;
  private content!: HTMLElement;
  private targetLabel!: HTMLElement;
  private feedback!: HTMLElement;
  private closeButton!: HTMLButtonElement;
  private controls: (HTMLButtonElement | HTMLTextAreaElement)[] = [];
  private pasteButtons: HTMLButtonElement[] = [];
  private saveButton: HTMLButtonElement | undefined;
  private previousFocus: Element | null = null;
  private initialText: string | undefined;
  private restoreSelectionFocus: (() => boolean) | undefined;

  constructor(
    private readonly opener: HTMLButtonElement,
    private readonly hasHost: () => boolean,
    private readonly getTarget: () => SavedCommandTarget | undefined,
    private readonly postGlobal: (type: SavedCommandGlobalRequest, payload: Record<string, unknown>) => void,
    private readonly postPaste: (target: SavedCommandTarget, payload: Reference & { requestId: string }) => void,
    private readonly suppressKey: (code: string) => void,
  ) {}

  get isOpen(): boolean {
    return this.dialog?.open === true;
  }

  open(selection?: { text: string; restoreFocus: () => boolean }): void {
    if (this.dialog !== undefined || document.querySelector("dialog[open]") !== null) {
      return;
    }

    this.initialText = selection?.text;
    this.restoreSelectionFocus = selection?.restoreFocus;
    const dialog = document.createElement("dialog");
    dialog.className = "saved-tabs-dialog saved-commands-dialog";
    const title = document.createElement("h2");
    title.id = "saved-commands-title";
    title.textContent = "저장한 명령";
    dialog.setAttribute("aria-labelledby", title.id);
    this.targetLabel = document.createElement("p");
    this.targetLabel.className = "saved-commands-target";
    this.targetLabel.setAttribute("aria-live", "polite");
    this.feedback = document.createElement("p");
    this.feedback.className = "saved-commands-feedback";
    this.feedback.setAttribute("role", "status");
    this.content = document.createElement("div");
    this.closeButton = button("닫기", () => this.close());
    const footer = document.createElement("div");
    footer.className = "saved-tabs-actions";
    footer.append(this.closeButton);
    dialog.append(title, this.targetLabel, this.feedback, this.content, footer);

    let composing = false;
    const cancel = (code: string) => {
      this.suppressKey(code);
      if (this.draft === undefined || this.pending !== undefined) {
        this.close();
      } else {
        this.setFeedback("");
        this.renderList();
      }
    };
    dialog.addEventListener("compositionstart", () => { composing = true; });
    dialog.addEventListener("compositionend", () => { composing = false; });
    dialog.addEventListener("keydown", (event) => {
      if (event.key === "Escape" && event.isComposing === false && composing === false) {
        event.preventDefault();
        event.stopPropagation();
        if (event.repeat === false) {
          cancel(event.code);
        }
      } else if (event.key === "Enter" && this.pasteButtons.some((paste) => paste === document.activeElement) &&
          event.isComposing === false && composing === false) {
        if (event.repeat === true) {
          event.preventDefault();
        } else {
          this.suppressKey(event.code);
        }
      } else if (event.key === "Tab" && event.ctrlKey === false && event.altKey === false && event.metaKey === false) {
        const first = this.controls.find((control) => control.disabled === false) ?? this.closeButton;
        if (event.shiftKey ? document.activeElement === first : document.activeElement === this.closeButton) {
          event.preventDefault();
          (event.shiftKey ? this.closeButton : first).focus();
        }
      }
    });
    dialog.addEventListener("cancel", (event) => {
      event.preventDefault();
      if (composing === false) {
        cancel("Escape");
      }
    });
    dialog.addEventListener("close", () => {
      if (this.dialog === dialog) {
        this.close();
      }
    });

    this.dialog = dialog;
    document.body.append(dialog);
    dialog.showModal();
    this.closeButton.focus();
    this.refreshTarget();
    if (this.hasHost() === true) {
      this.requestList();
    } else {
      this.setFeedback("Starboard에 연결되지 않아 저장한 명령을 사용할 수 없습니다.", true);
    }
  }

  private close(restoreFocus = true): void {
    const dialog = this.dialog;
    if (dialog === undefined) {
      return;
    }
    const restoreSelectionFocus = this.restoreSelectionFocus;
    this.dialog = undefined;
    this.snapshot = undefined;
    this.pending = undefined;
    this.draft = undefined;
    this.previousFocus = null;
    this.initialText = undefined;
    this.restoreSelectionFocus = undefined;
    this.resetControls();
    this.content.replaceChildren();
    if (dialog.open === true) {
      dialog.close();
    }
    dialog.remove();
    if (restoreFocus === true && document.hasFocus() === true && restoreSelectionFocus?.() !== true) {
      this.opener.focus();
    }
  }

  cancelSelectionLoad(): boolean {
    if (this.initialText === undefined) {
      return false;
    }
    this.close(false);
    return true;
  }

  refreshTarget(): void {
    if (this.isOpen === false) {
      return;
    }
    const current = this.getTarget();
    const target = this.pending?.target;
    if (target !== undefined && sameReadyTarget(target, current) === false) {
      this.rejectPaste(target.sessionId);
      return;
    }
    const label = current === undefined ? "붙여넣기 대상: 활성 탭 없음" :
      `붙여넣기 대상: ${current.name}${current.ready === true ? "" : " (준비되지 않음)"}`;
    if (this.targetLabel.textContent !== label) {
      this.targetLabel.textContent = label;
    }
    for (const paste of this.pasteButtons) {
      paste.disabled = this.pending !== undefined || current?.ready !== true;
      const text = current === undefined ? "현재 탭에 붙여넣기" : `현재 탭에 붙여넣기: ${current.name}`;
      if (paste.textContent !== text) {
        paste.textContent = text;
      }
    }
  }

  rejectPaste(sessionId: string): void {
    if (this.pending?.target?.sessionId === sessionId) {
      this.finishRequest();
      this.setFeedback(TargetChanged, true);
    }
  }

  acceptPaste(sessionId: string, payload: Record<string, unknown>): string | undefined {
    const pending = this.pending;
    const target = pending?.target;
    if (this.isOpen === false || pending === undefined || target === undefined || pending.requestId !== payload.requestId) {
      return undefined;
    }
    if (target.sessionId !== sessionId || target.sessionGeneration !== payload.sessionGeneration ||
        target.rendererInstanceId !== payload.rendererInstanceId || sameReadyTarget(target, this.getTarget()) === false) {
      this.rejectPaste(target.sessionId);
      return undefined;
    }
    if (isCommandText(payload.data) === false) {
      this.finishRequest();
      this.setFeedback(failureLabel("paste", undefined), true);
      return undefined;
    }

    this.close(false);
    return pending.requestId;
  }

  receiveResult(payload: Record<string, unknown>): void {
    const pending = this.pending;
    if (this.isOpen === false || pending === undefined || payload.requestId !== pending.requestId ||
        payload.operation !== pending.operation) {
      return;
    }
    const { operation } = pending;
    if (operation === "paste" && payload.status === "succeeded") {
      return;
    }
    const snapshot = parseSnapshot(payload.snapshot);
    const conflict = payload.status === "revision-conflict" || payload.status === "not-found";
    const succeeded = payload.status === "succeeded" && (operation === "copy" || snapshot !== undefined);
    if (conflict === true || (succeeded === true && operation !== "copy")) {
      this.snapshot = snapshot;
    }
    this.finishRequest();
    if (succeeded === true) {
      const label = operation === "copy" ? "명령을 클립보드에 복사했습니다." :
        operation === "delete" ? "명령을 삭제했습니다." : operation === "list" ? "" : "명령을 저장했습니다.";
      if (pending.keepFeedback !== true) {
        this.setFeedback(label);
      }
      if (operation === "list" && snapshot !== undefined && this.initialText !== undefined) {
        const initialText = this.initialText;
        this.initialText = undefined;
        if (snapshot.commands.length < MaximumCommands) {
          this.showEditor({ revision: snapshot.revision, initialText });
          return;
        }
        this.setFeedback(failureLabel("create", "limit-reached"), true);
      }
      if (operation !== "copy" && (operation !== "list" || this.draft === undefined)) {
        this.renderList();
      }
    } else {
      this.setFeedback(failureLabel(operation, payload.status), true);
      if ((conflict === true || operation === "list") && this.draft === undefined) {
        this.renderList();
      }
      if (conflict === true && snapshot === undefined && operation !== "list") {
        this.requestList(true);
      }
    }
  }

  private requestList(keepFeedback = false): void {
    const requestId = this.beginRequest("list", keepFeedback ? undefined : "저장한 명령을 불러오는 중입니다.", { keepFeedback });
    this.postGlobal("request-saved-commands", { requestId });
  }

  private beginRequest(operation: Operation, message?: string, options?: Pick<Pending, "target" | "keepFeedback">): string {
    const requestId = crypto.randomUUID().replaceAll("-", "").toLowerCase();
    this.previousFocus = document.activeElement;
    this.pending = { requestId, operation, ...options };
    this.updateControls();
    if (this.controls.some((control) => control === this.previousFocus)) {
      this.closeButton.focus();
    }
    if (message !== undefined) {
      this.setFeedback(message);
    }
    return requestId;
  }

  private finishRequest(): void {
    this.pending = undefined;
    this.updateControls();
    if (document.activeElement === this.closeButton && document.hasFocus() === true) {
      this.controls.find((control) => control === this.previousFocus && control.disabled === false)?.focus();
    }
    this.previousFocus = null;
  }

  private setFeedback(message: string, error = false): void {
    this.feedback.textContent = message;
    this.feedback.classList.toggle("is-error", error);
  }

  private resetControls(): void {
    this.controls = [];
    this.pasteButtons = [];
    this.saveButton = undefined;
  }

  private updateControls(): void {
    for (const control of this.controls) {
      control.disabled = this.pending !== undefined;
    }
    if (this.saveButton !== undefined && this.draft?.revision !== this.snapshot?.revision) {
      this.saveButton.disabled = true;
    }
    this.refreshTarget();
  }

  private renderList(): void {
    this.draft = undefined;
    this.resetControls();
    this.content.replaceChildren();
    const snapshot = this.snapshot;
    if (snapshot === undefined) {
      const retry = button("다시 불러오기", () => { if (this.pending === undefined) { this.requestList(); } });
      this.controls.push(retry);
      this.content.append(retry);
    } else {
      const add = button("명령 추가…", () => this.showEditor({ revision: snapshot.revision }));
      if (snapshot.commands.length < MaximumCommands) {
        this.controls.push(add);
      } else {
        add.disabled = true;
      }
      this.content.append(add);
      if (snapshot.commands.length === 0) {
        const empty = document.createElement("p");
        empty.textContent = "저장한 명령이 없습니다.";
        this.content.append(empty);
      } else {
        const list = document.createElement("ul");
        list.className = "saved-commands-list";
        for (const command of snapshot.commands) {
          list.append(this.createRow(command, snapshot.revision));
        }
        this.content.append(list);
      }
    }
    this.updateControls();
    if (document.hasFocus() === true) {
      (this.controls.find((control) => control.disabled === false) ?? this.closeButton).focus();
    }
  }

  private createRow(command: SavedCommand, revision: number): HTMLElement {
    const item = document.createElement("li");
    const name = document.createElement("h3");
    name.textContent = command.name;
    const text = document.createElement("code");
    text.textContent = command.text;
    const actions = document.createElement("div");
    actions.className = "saved-tabs-actions";
    const reference = { id: command.id, expectedRevision: revision };
    const edit = button("수정…", () => this.showEditor({ command, revision }));
    const remove = button("삭제", () => this.requestCommand("delete", reference));
    const copy = button("복사", () => this.requestCommand("copy", reference));
    const paste = button("현재 탭에 붙여넣기", () => this.requestCommand("paste", reference));
    this.controls.push(edit, remove, copy, paste);
    this.pasteButtons.push(paste);
    actions.append(edit, remove, copy, paste);
    item.append(name, text, actions);
    return item;
  }

  private requestCommand(operation: "delete" | "copy" | "paste", reference: Reference): void {
    if (this.pending !== undefined || this.snapshot?.revision !== reference.expectedRevision) {
      return;
    }
    if (operation === "paste") {
      const target = this.getTarget();
      if (target?.ready !== true) {
        this.setFeedback(TargetChanged, true);
        this.refreshTarget();
        return;
      }
      const requestId = this.beginRequest(operation, "붙여넣기 요청을 확인하는 중입니다.", { target });
      this.postPaste(target, { requestId, ...reference });
      return;
    }
    const requestId = this.beginRequest(operation, operation === "copy" ? "복사하는 중입니다." : "삭제하는 중입니다.");
    this.postGlobal(operation === "copy" ? "copy-saved-command" : "delete-saved-command", { requestId, ...reference });
  }

  private showEditor(draft: Draft): void {
    if (this.pending !== undefined || this.snapshot?.revision !== draft.revision) {
      return;
    }
    this.draft = draft;
    this.resetControls();
    this.setFeedback("");
    const form = document.createElement("form");
    form.autocomplete = "off";
    const heading = document.createElement("h3");
    heading.textContent = draft.command === undefined ? "새 명령" : "명령 수정";
    const makeField = (label: string, value: string): [HTMLLabelElement, HTMLTextAreaElement] => {
      const field = document.createElement("label");
      field.textContent = label;
      const input = document.createElement("textarea");
      input.rows = 1;
      input.value = value;
      input.spellcheck = false;
      field.append(input);
      return [field, input];
    };
    const [nameField, name] = makeField("이름", draft.command?.name ?? "");
    const [commandField, command] = makeField("명령 (한 줄)", draft.command?.text ?? draft.initialText ?? "");
    const guidance = document.createElement("p");
    guidance.textContent = "명령은 이 PC에 저장됩니다. 비밀번호나 토큰이 든 명령은 저장하지 마세요.";
    const save = button("저장");
    save.className = "saved-tab-primary";
    this.saveButton = save;
    const cancel = button("취소", () => { this.setFeedback(""); this.renderList(); });
    const actions = document.createElement("div");
    actions.className = "saved-tabs-actions";
    actions.append(cancel, save);
    form.append(heading, nameField, commandField, guidance, actions);
    form.addEventListener("submit", (event) => {
      event.preventDefault();
      if (this.draft !== draft || this.pending !== undefined || this.snapshot?.revision !== draft.revision) {
        return;
      }
      if (isName(name.value) === false || isCommandText(command.value) === false) {
        this.setFeedback("이름은 1~80자, 명령은 1~2,048자로 입력하세요. 줄바꿈과 제어 문자는 사용할 수 없습니다.", true);
        return;
      }
      const values = { name: name.value, text: command.value, expectedRevision: draft.revision };
      const requestId = this.beginRequest(draft.command === undefined ? "create" : "update", "저장하는 중입니다.");
      if (draft.command === undefined) {
        this.postGlobal("create-saved-command", { requestId, ...values });
      } else {
        this.postGlobal("update-saved-command", { requestId, id: draft.command.id, ...values });
      }
    });
    this.controls.push(name, command, cancel, save);
    this.content.replaceChildren(form);
    name.focus();
  }
}
