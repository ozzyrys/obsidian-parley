import { StateField } from "@codemirror/state";

export class FileSystemAdapter {
  getBasePath(): string { return "C:/vault"; }
}

/** Mirrors Obsidian's core field; bare test states may not register it. */
export const editorInfoField = StateField.define<{ file: { path: string } | null }>({
  create: () => ({ file: null }),
  update: (value) => value,
});

export class Plugin {
  readonly app: unknown;
  readonly manifest: unknown;

  constructor(app?: unknown, manifest?: unknown) {
    // Tests may pass a partial app (e.g. only `workspace`); keep the default
    // vault so code paths that inspect `app.vault.adapter` still work.
    this.app = { vault: { adapter: new FileSystemAdapter() }, ...(app ?? {}) };
    this.manifest = manifest ?? {};
  }
}

export class ItemView {}
class MockNoticeElement {
  readonly style: { cursor: string } = { cursor: "" };
  private readonly listeners = new Map<string, Array<() => void>>();

  addEventListener(type: string, listener: () => void): void {
    const list = this.listeners.get(type) ?? [];
    list.push(listener);
    this.listeners.set(type, list);
  }

  click(): void {
    for (const listener of this.listeners.get("click") ?? []) {
      listener();
    }
  }
}

export class Notice {
  static readonly instances: Notice[] = [];

  readonly noticeEl = new MockNoticeElement();
  hidden = false;

  constructor(
    readonly message?: unknown,
    readonly duration?: number,
  ) {
    Notice.instances.push(this);
  }

  hide(): void {
    this.hidden = true;
  }
}
export class App {}
export class PluginSettingTab {}
export class Setting {}

export class Modal {
  constructor(readonly app?: unknown) {}

  open(): void {}

  close(): void {}
}

export class TFile {
  constructor(readonly path: string) {}
}

export class MarkdownView {}
