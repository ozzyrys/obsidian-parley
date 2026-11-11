import { ItemView, Plugin, WorkspaceLeaf } from "obsidian";
import { createRoot, type Root } from "react-dom/client";
import { createParleyStore, type ParleyStore } from "./state/store";

export const PARLEY_THREADS_VIEW_TYPE = "parley-threads-view";

class ParleyThreadsView extends ItemView {
  private reactRoot: Root | null = null;
  private readonly store: ParleyStore;

  constructor(leaf: WorkspaceLeaf, store: ParleyStore) {
    super(leaf);
    this.store = store;
  }

  getViewType(): string {
    return PARLEY_THREADS_VIEW_TYPE;
  }

  getDisplayText(): string {
    return "Parley Threads";
  }

  getIcon(): string {
    return "message-square";
  }

  async onOpen(): Promise<void> {
    const container = this.containerEl.children[1] as HTMLElement;
    container.empty();
    const mountEl = container.createDiv({ cls: "parley-sidebar-root" });
    this.reactRoot = createRoot(mountEl);
    const { connected, vaultId } = this.store.getState();
    this.reactRoot.render(
      <div className="parley-status-pill">
        <span>Parley</span>
        <span>{connected ? `Connected (${vaultId ?? "vault"})` : "Daemon offline"}</span>
      </div>,
    );
  }

  async onClose(): Promise<void> {
    this.reactRoot?.unmount();
    this.reactRoot = null;
  }
}

export default class ParleyPlugin extends Plugin {
  private readonly store = createParleyStore();

  async onload(): Promise<void> {
    this.registerView(
      PARLEY_THREADS_VIEW_TYPE,
      (leaf) => new ParleyThreadsView(leaf, this.store),
    );

    this.addRibbonIcon("message-square", "Open Parley Threads", () => {
      void this.activateThreadsView();
    });

    this.addCommand({
      id: "open-threads-panel",
      name: "Open threads panel",
      callback: () => {
        void this.activateThreadsView();
      },
    });
  }

  onunload(): void {
    // Intentionally does NOT terminate `parley serve` so running PTY sessions survive reloads.
  }

  private async activateThreadsView(): Promise<void> {
    const { workspace } = this.app;
    let leaf = workspace.getLeavesOfType(PARLEY_THREADS_VIEW_TYPE)[0] ?? null;
    if (!leaf) {
      leaf = workspace.getRightLeaf(false);
      if (leaf) {
        await leaf.setViewState({ type: PARLEY_THREADS_VIEW_TYPE, active: true });
      }
    }
    if (leaf) {
      await workspace.revealLeaf(leaf);
    }
  }
}
