import { App, Modal } from "obsidian";

export interface CommentComposerOptions {
  readonly filePath: string;
  /** Quoted selection preview; `null` renders the whole-file note. */
  readonly quotedText: string | null;
  onSave(body: string, sendNow: boolean): Promise<void> | void;
}

/**
 * Compact modal for a thread's initial comment. Ctrl+Enter sends now;
 * plain Enter stays inside the textarea.
 */
export class CommentComposerModal extends Modal {
  private bodyEl: HTMLTextAreaElement | null = null;
  private saveButton: HTMLButtonElement | null = null;
  private sendButton: HTMLButtonElement | null = null;

  constructor(
    app: App,
    private readonly options: CommentComposerOptions,
  ) {
    super(app);
  }

  override onOpen(): void {
    const { contentEl } = this;
    contentEl.empty();
    contentEl.addClass("parley-composer-modal");

    contentEl.createEl("h4", { text: "New Parley comment" });
    contentEl.createDiv({ text: this.options.filePath, cls: "parley-composer-file" });

    const quote = this.options.quotedText;
    if (quote !== null && quote.trim().length > 0) {
      contentEl.createDiv({ text: quote.slice(0, 400), cls: "parley-composer-quote" });
    } else {
      contentEl.createDiv({ text: "Whole-file comment", cls: "parley-composer-wholefile" });
    }

    this.bodyEl = contentEl.createEl("textarea", {
      cls: "parley-textarea parley-composer-body",
      placeholder: "Describe the issue or request for the agent...",
    });
    this.bodyEl.addEventListener("keydown", (event) => {
      if (event.key === "Enter" && event.ctrlKey) {
        event.preventDefault();
        void this.save(true);
      }
    });

    const actions = contentEl.createDiv({ cls: "parley-composer-actions" });
    this.saveButton = actions.createEl("button", {
      text: "Save Draft",
      cls: "parley-btn",
    });
    this.saveButton.addEventListener("click", () => void this.save(false));

    this.sendButton = actions.createEl("button", {
      text: "Send Now",
      cls: "parley-btn parley-btn-primary",
    });
    this.sendButton.addEventListener("click", () => void this.save(true));

    window.setTimeout(() => this.bodyEl?.focus(), 0);
  }

  override onClose(): void {
    this.contentEl.empty();
    this.bodyEl = null;
    this.saveButton = null;
    this.sendButton = null;
  }

  private async save(sendNow: boolean): Promise<void> {
    const body = this.bodyEl?.value.trim() ?? "";
    if (body.length === 0) {
      return;
    }
    if (this.saveButton) {
      this.saveButton.disabled = true;
    }
    if (this.sendButton) {
      this.sendButton.disabled = true;
    }
    try {
      await this.options.onSave(body, sendNow);
      this.close();
    } catch {
      if (this.saveButton) {
        this.saveButton.disabled = false;
      }
      if (this.sendButton) {
        this.sendButton.disabled = false;
      }
    }
  }
}
