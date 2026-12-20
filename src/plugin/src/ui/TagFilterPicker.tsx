import { useEffect, useMemo, useRef, useState } from "react";
import type { TagCount } from "../state/store";
import { CheckIcon, CloseIcon, MinusIcon, SearchIcon } from "./icons";

export interface TagFilterPickerProps {
  readonly searchQuery: string;
  readonly availableTags: readonly TagCount[];
  readonly selectedTags: readonly string[];
  readonly excludedTags: readonly string[];
  onSearchChange(query: string): void;
  /** Cycles a tag filter from the dropdown: unselected → include → exclude → unselected. */
  onToggleTag(tag: string): void;
  /** Toggles an active chip between include (`#tag`) and exclude (`#not tag`). */
  onFlipTagMode(tag: string): void;
  onRemoveTag(tag: string): void;
  onClearAll(): void;
}

export interface ParsedSearchDraft {
  /** Plain-text search query with any trailing `#tag` trigger token removed. */
  readonly searchText: string;
  /** Active `#` tag draft (without `#`), or `null` when not in `#` tag mode. */
  readonly tagDraft: string | null;
  /** Original prefix before the `#` token, preserved when a tag is chosen or dismissed. */
  readonly prefixBeforeHash: string;
}

/**
 * Splits a raw input draft into plain-text search and an optional trailing
 * `#tag` autocomplete token. Only a `#` at start-of-string or preceded by
 * whitespace triggers tag mode, so searching for terms like `C#` keeps working.
 */
export function parseSearchDraft(raw: string): ParsedSearchDraft {
  const match = raw.match(/(^|\s)#([^\s#]*)$/);
  if (!match || match.index === undefined) {
    return {
      searchText: raw,
      tagDraft: null,
      prefixBeforeHash: raw,
    };
  }
  const leadingSpace = match[1] ?? "";
  const prefixBeforeHash = raw.slice(0, match.index + leadingSpace.length);
  return {
    searchText: prefixBeforeHash.trim(),
    tagDraft: match[2] ?? "",
    prefixBeforeHash,
  };
}

function firstPreferredHighlight(
  matches: readonly TagCount[],
  selectedTags: readonly string[],
  excludedTags: readonly string[],
): number {
  const inactiveIdx = matches.findIndex(
    (m) => !selectedTags.includes(m.tag) && !excludedTags.includes(m.tag),
  );
  return inactiveIdx >= 0 ? inactiveIdx : 0;
}

export function TagFilterPicker({
  searchQuery,
  availableTags,
  selectedTags,
  excludedTags,
  onSearchChange,
  onToggleTag,
  onFlipTagMode,
  onRemoveTag,
  onClearAll,
}: TagFilterPickerProps) {
  const [rawDraft, setRawDraft] = useState(searchQuery);
  const [dropdownDismissed, setDropdownDismissed] = useState(false);
  const [highlight, setHighlight] = useState(0);
  const rootRef = useRef<HTMLDivElement>(null);
  const inputRef = useRef<HTMLInputElement>(null);
  const optionRefs = useRef<Array<HTMLButtonElement | null>>([]);
  const listboxId = "parley-tag-filter-listbox";

  const parsed = useMemo(() => parseSearchDraft(rawDraft), [rawDraft]);
  const inTagMode = parsed.tagDraft !== null;
  const open = inTagMode && !dropdownDismissed;

  // Keep local draft synced if `searchQuery` is updated externally (e.g. store reset)
  // without clobbering an active trailing `#tag` token.
  useEffect(() => {
    if (inTagMode) return;
    setRawDraft((current) => (current === searchQuery ? current : searchQuery));
  }, [searchQuery, inTagMode]);

  const matches = useMemo(() => {
    const q = (parsed.tagDraft ?? "").trim().toLowerCase();
    return availableTags.filter((t) => !q || t.tag.toLowerCase().includes(q));
  }, [availableTags, parsed.tagDraft]);

  const activeHighlight =
    matches.length === 0 ? 0 : Math.min(highlight, matches.length - 1);

  useEffect(() => {
    if (!open) return;
    setHighlight(firstPreferredHighlight(matches, selectedTags, excludedTags));
    // Reset only when opening or changing the `#` query; avoid resetting on
    // unrelated parent re-renders while the user navigates the list.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [open, parsed.tagDraft]);

  useEffect(() => {
    if (!open) return;
    optionRefs.current[activeHighlight]?.scrollIntoView?.({ block: "nearest" });
  }, [open, activeHighlight]);

  useEffect(() => {
    const onDoc = (e: MouseEvent) => {
      if (rootRef.current && !rootRef.current.contains(e.target as Node)) {
        setDropdownDismissed(true);
      }
    };
    document.addEventListener("mousedown", onDoc);
    return () => document.removeEventListener("mousedown", onDoc);
  }, []);

  const updateRawDraft = (next: string) => {
    setRawDraft(next);
    setDropdownDismissed(false);
    const nextParsed = parseSearchDraft(next);
    if (nextParsed.searchText !== searchQuery) {
      onSearchChange(nextParsed.searchText);
    }
  };

  const exitTagMode = () => {
    const cleaned = parsed.prefixBeforeHash;
    setRawDraft(cleaned);
    setDropdownDismissed(false);
    const nextSearch = cleaned.trim();
    if (nextSearch !== searchQuery) {
      onSearchChange(nextSearch);
    }
  };

  const pickTag = (tag: string) => {
    onToggleTag(tag);
    exitTagMode();
    inputRef.current?.focus();
  };

  const toggleHashTrigger = () => {
    if (open) {
      exitTagMode();
      inputRef.current?.focus();
      return;
    }
    if (inTagMode) {
      setDropdownDismissed(false);
      inputRef.current?.focus();
      return;
    }
    const next =
      rawDraft.length === 0 || /\s$/.test(rawDraft)
        ? `${rawDraft}#`
        : `${rawDraft} #`;
    updateRawDraft(next);
    inputRef.current?.focus();
  };

  const handleClear = () => {
    setRawDraft("");
    setDropdownDismissed(false);
    onClearAll();
    inputRef.current?.focus();
  };

  const onKeyDown = (e: React.KeyboardEvent<HTMLInputElement>) => {
    if (open) {
      if (e.key === "ArrowDown" && matches.length > 0) {
        e.preventDefault();
        setHighlight((h) => Math.min(h + 1, matches.length - 1));
        return;
      }
      if (e.key === "ArrowUp" && matches.length > 0) {
        e.preventDefault();
        setHighlight((h) => Math.max(h - 1, 0));
        return;
      }
      if (e.key === "Enter") {
        e.preventDefault();
        const target = matches[activeHighlight];
        if (target) pickTag(target.tag);
        return;
      }
      if (e.key === "Escape") {
        e.preventDefault();
        exitTagMode();
        return;
      }
    } else if (e.key === "Escape" && rawDraft.length > 0) {
      e.preventDefault();
      updateRawDraft("");
      return;
    }

    if (
      e.key === "Backspace" &&
      rawDraft.length === 0 &&
      (selectedTags.length > 0 || excludedTags.length > 0)
    ) {
      const last =
        excludedTags.length > 0
          ? excludedTags[excludedTags.length - 1]
          : selectedTags[selectedTags.length - 1];
      if (last !== undefined) {
        e.preventDefault();
        onRemoveTag(last);
      }
    }
  };

  const hasActiveTags = selectedTags.length > 0 || excludedTags.length > 0;
  const hasContent =
    rawDraft.length > 0 || searchQuery.length > 0 || hasActiveTags;
  const hasAnyTags = availableTags.length > 0 || hasActiveTags;
  const placeholder = hasActiveTags
    ? hasAnyTags
      ? "Search or #tag…"
      : "Search threads…"
    : hasAnyTags
      ? "Search threads or #tag…"
      : "Search threads…";

  return (
    <div className="parley-tag-picker" ref={rootRef}>
      <div
        className={`parley-tag-picker-box${open ? " is-open" : ""}`}
        onMouseDown={(e) => {
          if (e.target === e.currentTarget) {
            e.preventDefault();
            inputRef.current?.focus();
          }
        }}
      >
        <span className="parley-tag-picker-icon" aria-hidden="true">
          <SearchIcon size={13} />
        </span>
        {selectedTags.map((tag) => (
          <span key={`inc-${tag}`} className="parley-tag-chip is-included">
            <button
              type="button"
              className="parley-tag-chip-toggle"
              title={`Filtering for #${tag} — click to exclude`}
              aria-label={`Toggle tag filter ${tag}: included, click to exclude`}
              onClick={(e) => {
                e.stopPropagation();
                onFlipTagMode(tag);
                inputRef.current?.focus();
              }}
            >
              <span className="parley-tag-chip-hash" aria-hidden="true">#</span>
              <span className="parley-tag-chip-label">{tag}</span>
            </button>
            <button
              type="button"
              className="parley-tag-chip-x"
              aria-label={`Remove tag filter ${tag}`}
              onClick={(e) => {
                e.stopPropagation();
                onRemoveTag(tag);
                inputRef.current?.focus();
              }}
            >
              <CloseIcon size={10} />
            </button>
          </span>
        ))}
        {excludedTags.map((tag) => (
          <span key={`exc-${tag}`} className="parley-tag-chip is-excluded">
            <button
              type="button"
              className="parley-tag-chip-toggle"
              title={`Excluding #${tag} — click to include`}
              aria-label={`Toggle tag filter ${tag}: excluded, click to include`}
              onClick={(e) => {
                e.stopPropagation();
                onFlipTagMode(tag);
                inputRef.current?.focus();
              }}
            >
              <span className="parley-tag-chip-hash" aria-hidden="true">#</span>
              <span className="parley-tag-chip-not">not</span>
              <span className="parley-tag-chip-label">{tag}</span>
            </button>
            <button
              type="button"
              className="parley-tag-chip-x"
              aria-label={`Remove excluded tag filter ${tag}`}
              onClick={(e) => {
                e.stopPropagation();
                onRemoveTag(tag);
                inputRef.current?.focus();
              }}
            >
              <CloseIcon size={10} />
            </button>
          </span>
        ))}
        <input
          ref={inputRef}
          type="text"
          className="parley-tag-picker-input"
          value={rawDraft}
          role="combobox"
          aria-expanded={open}
          aria-controls={listboxId}
          aria-autocomplete="list"
          aria-activedescendant={
            open && matches[activeHighlight]
              ? `${listboxId}-opt-${matches[activeHighlight].tag}`
              : undefined
          }
          aria-label="Search threads and filter by tag"
          placeholder={placeholder}
          onChange={(e) => updateRawDraft(e.target.value)}
          onFocus={() => {
            if (inTagMode) setDropdownDismissed(false);
          }}
          onBlur={() => setDropdownDismissed(true)}
          onKeyDown={onKeyDown}
        />
        <span className="parley-tag-picker-actions">
          <button
            type="button"
            className={`parley-tag-picker-trigger${open ? " is-active" : ""}`}
            disabled={!hasAnyTags}
            title={
              hasAnyTags
                ? open
                  ? "Close tag picker"
                  : "Filter by tag (or type #)"
                : "No tags yet"
            }
            aria-label="Filter by tag"
            aria-pressed={open}
            onMouseDown={(e) => {
              e.preventDefault();
              toggleHashTrigger();
            }}
          >
            #
          </button>
          {hasContent && (
            <button
              type="button"
              className="parley-tag-picker-clear"
              title="Clear search and tag filters"
              aria-label="Clear search and tag filters"
              onMouseDown={(e) => {
                e.preventDefault();
                handleClear();
              }}
            >
              <CloseIcon size={12} />
            </button>
          )}
        </span>
      </div>
      {open && (
        <div
          className="parley-tag-dropdown"
          role="listbox"
          id={listboxId}
          aria-label="Tag filters"
        >
          <div className="parley-tag-dropdown-header">Tags</div>
          {availableTags.length === 0 ? (
            <div className="parley-tag-dropdown-empty">No tags yet</div>
          ) : matches.length === 0 ? (
            <div className="parley-tag-dropdown-empty">No matching tags</div>
          ) : (
            matches.map((t, idx) => {
              const selected = selectedTags.includes(t.tag);
              const excluded = excludedTags.includes(t.tag);
              return (
                <button
                  key={t.tag}
                  ref={(el) => {
                    optionRefs.current[idx] = el;
                  }}
                  type="button"
                  role="option"
                  id={`${listboxId}-opt-${t.tag}`}
                  aria-selected={selected || excluded}
                  className={`parley-tag-option${idx === activeHighlight ? " is-highlighted" : ""}${selected ? " is-selected" : ""}${excluded ? " is-excluded" : ""}`}
                  title={
                    excluded
                      ? `Excluded (#not ${t.tag}) — click to remove`
                      : selected
                        ? `Included (#${t.tag}) — click to exclude`
                        : `Click to filter for #${t.tag}`
                  }
                  onMouseDown={(e) => {
                    e.preventDefault();
                    pickTag(t.tag);
                  }}
                  onMouseEnter={() => setHighlight(idx)}
                >
                  <span className="parley-tag-option-check" aria-hidden="true">
                    {selected ? <CheckIcon size={13} /> : excluded ? <MinusIcon size={13} /> : null}
                  </span>
                  <span className="parley-tag-option-label">
                    <span className="parley-tag-option-hash" aria-hidden="true">#</span>
                    {excluded && <span className="parley-tag-option-not">not </span>}
                    {t.tag}
                  </span>
                  <span className="parley-tag-count">{t.count}</span>
                </button>
              );
            })
          )}
        </div>
      )}
    </div>
  );
}
