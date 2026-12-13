import { Notice } from "obsidian";
import { useEffect, useRef, useState } from "react";
import type { ReactNode } from "react";
import { createPortal } from "react-dom";
import { useStore } from "zustand";
import { ChevronDownIcon, SendIcon } from "./icons";
import { parseBatchTargetValue } from "./ReviewBatchBar";
import type { BatchTarget, ParleyThreadsController } from "./ThreadsSidebar";

export type SendTargetSelection = BatchTarget | "default";

export interface SendTargetOption {
  readonly value: string;
  readonly label: string;
}

export function buildSendTargetOptions(
  ptySessions: readonly {
    readonly session_id: string;
    readonly label: string;
    readonly is_running: boolean;
  }[],
  presets: readonly { readonly id: string; readonly label: string }[],
  defaultPresetId?: string,
): readonly SendTargetOption[] {
  const defaultPreset = presets.find((preset) => preset.id === defaultPresetId);
  return [
    {
      value: "default",
      label: defaultPreset ? `Default agent (${defaultPreset.label})` : "Default agent",
    },
    ...ptySessions
      .filter((session) => session.is_running)
      .map((session) => ({
        value: `existing:${session.session_id}`,
        label: session.label,
      })),
    ...presets.map((preset) => ({
      value: `spawn:${preset.id}`,
      label: `New: ${preset.label}`,
    })),
    { value: "headless", label: "External Watcher / MCP (no terminal)" },
  ];
}

/**
 * Resolves the shared "Default agent" pick: first running session, else the
 * default preset. Used by the per-thread send menus and the batch bar so
 * every target select agrees on what the first pick means.
 */
export function resolveAutoSendTarget(
  ptySessions: readonly { readonly session_id: string; readonly is_running: boolean }[],
  defaultPresetId: string,
): BatchTarget {
  const running = ptySessions.find((session) => session.is_running);
  return running
    ? { kind: "existing", sessionId: running.session_id }
    : { kind: "spawn", presetId: defaultPresetId };
}

export function resolveSendTargetValue(value: string): SendTargetSelection | null {
  if (value === "default") {
    return "default";
  }
  if (value === "headless") {
    return { kind: "headless" };
  }
  return parseBatchTargetValue(value);
}

interface SendTargetControlProps {
  readonly controller: ParleyThreadsController;
  readonly disabled: boolean;
  readonly title: string;
  readonly onSend: (target: SendTargetSelection) => Promise<void>;
  /** Extra segment rendered between Send and the caret (sidebar Save Draft). */
  readonly saveSlot?: ReactNode;
}

/**
 * Segmented [Send | (save) | caret] control. The main button sends with the
 * default target resolution; the caret opens an optional target picker
 * (running sessions, spawn presets, headless) mirroring ReviewBatchBar's
 * option set. Shared by the sidebar reply composer and the inline card header.
 */
export function SendTargetControl({
  controller,
  disabled,
  title,
  onSend,
  saveSlot,
}: SendTargetControlProps) {
  const ptySessions = useStore(controller.store, (s) => s.ptySessions);
  const presets = controller.getPresets();
  const [menuOpen, setMenuOpen] = useState(false);
  const [menuPos, setMenuPos] = useState<{ top: number; left: number } | null>(null);
  const [busy, setBusy] = useState(false);
  const rootRef = useRef<HTMLDivElement>(null);
  const caretRef = useRef<HTMLButtonElement>(null);
  const menuRef = useRef<HTMLUListElement>(null);

  useEffect(() => {
    if (!menuOpen) {
      return;
    }
    const onPointerDown = (event: MouseEvent) => {
      const target = event.target as Node;
      if (!rootRef.current?.contains(target) && !menuRef.current?.contains(target)) {
        setMenuOpen(false);
      }
    };
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key === "Escape") {
        setMenuOpen(false);
      }
    };
    // The menu is portaled to <body>; any scroll (editor included) invalidates
    // its viewport coordinates, so close instead of drifting away from the caret.
    const onScrollOrResize = () => setMenuOpen(false);
    document.addEventListener("mousedown", onPointerDown);
    document.addEventListener("keydown", onKeyDown);
    window.addEventListener("scroll", onScrollOrResize, true);
    window.addEventListener("resize", onScrollOrResize);
    return () => {
      document.removeEventListener("mousedown", onPointerDown);
      document.removeEventListener("keydown", onKeyDown);
      window.removeEventListener("scroll", onScrollOrResize, true);
      window.removeEventListener("resize", onScrollOrResize);
    };
  }, [menuOpen]);

  const send = async (value: string) => {
    setMenuOpen(false);
    const target = resolveSendTargetValue(value);
    if (target === null) {
      // MIN-PLG-11-style guard: a stale session/preset id must never reach
      // the daemon as an empty sessionId/presetId.
      new Notice("Send target is no longer valid — pick another one.");
      return;
    }
    setBusy(true);
    try {
      await onSend(target);
    } finally {
      setBusy(false);
    }
  };

  const openMenu = () => {
    const rect = caretRef.current?.getBoundingClientRect();
    if (rect) {
      const optionCount = buildSendTargetOptions(
        ptySessions,
        presets,
        controller.getDefaultPreset().id,
      ).length;
      const height = Math.min(optionCount * 34 + 8, 260);
      const below = rect.bottom + 4;
      // Flip above the caret when the menu would run off the viewport bottom.
      const top =
        below + height > window.innerHeight - 8
          ? Math.max(8, rect.top - height - 4)
          : below;
      setMenuPos({
        top,
        // Right-align the 240px menu to the caret, clamped inside the viewport.
        left: Math.max(8, Math.min(rect.right - 240, window.innerWidth - 248)),
      });
    }
    setMenuOpen(true);
  };

  const isBusy = disabled || busy;
  return (
    <div className="parley-send-group" ref={rootRef}>
      {saveSlot}
      <button
        type="button"
        className="parley-send-group-btn mod-cta"
        title={title}
        aria-label={title}
        disabled={isBusy}
        onClick={() => void send("default")}
      >
        <SendIcon size={14} />
      </button>
      <button
        type="button"
        className="parley-send-group-btn parley-send-group-caret"
        title="Choose send target"
        aria-label="Choose send target"
        aria-expanded={menuOpen}
        disabled={isBusy}
        ref={caretRef}
        onClick={() => (menuOpen ? setMenuOpen(false) : openMenu())}
      >
        <ChevronDownIcon size={12} />
      </button>
      {menuOpen &&
        menuPos !== null &&
        createPortal(
          <ul
            className="parley-send-target-menu"
            role="menu"
            ref={menuRef}
            style={{ top: `${menuPos.top}px`, left: `${menuPos.left}px` }}
          >
            {buildSendTargetOptions(ptySessions, presets, controller.getDefaultPreset().id).map(
              (option) => (
                <li key={option.value}>
                  <button type="button" role="menuitem" onClick={() => void send(option.value)}>
                    {option.label}
                  </button>
                </li>
              ),
            )}
          </ul>,
          document.body,
        )}
    </div>
  );
}