import { createStore, type StoreApi } from "zustand/vanilla";
import type { CommentThread } from "../protocol";

export interface ParleyClientState {
  readonly connected: boolean;
  readonly vaultId: string | null;
  readonly threadsByFile: Readonly<Record<string, readonly CommentThread[]>>;
  setConnection(connected: boolean, vaultId: string | null): void;
  setFileThreads(filePath: string, threads: readonly CommentThread[]): void;
}

export type ParleyStore = StoreApi<ParleyClientState>;

export function createParleyStore(): ParleyStore {
  return createStore<ParleyClientState>((set) => ({
    connected: false,
    vaultId: null,
    threadsByFile: {},
    setConnection: (connected, vaultId) => set({ connected, vaultId }),
    setFileThreads: (filePath, threads) =>
      set((prev) => ({
        threadsByFile: {
          ...prev.threadsByFile,
          [filePath]: threads,
        },
      })),
  }));
}
