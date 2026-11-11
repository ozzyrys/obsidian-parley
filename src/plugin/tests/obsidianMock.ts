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
  readonly app = { vault: { adapter: new FileSystemAdapter() } };
  readonly manifest = {};
}

export class ItemView {}
export class Notice {}
export class App {}
export class PluginSettingTab {}
export class Setting {}

export class Modal {
  constructor(readonly app?: unknown) {}

  open(): void {}

  close(): void {}
}
