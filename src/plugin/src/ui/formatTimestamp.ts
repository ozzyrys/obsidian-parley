export interface FormatTimestampOptions {
  readonly hasLocalTimeZone?: () => boolean;
}

function pad2(value: number): string {
  return String(value).padStart(2, "0");
}

function defaultHasLocalTimeZone(): boolean {
  try {
    const tz = Intl.DateTimeFormat().resolvedOptions().timeZone;
    return typeof tz === "string" && tz.trim().length > 0;
  } catch {
    return false;
  }
}

/**
 * Formats an ISO-8601 UTC timestamp as full numeric `YYYY-MM-DD HH:mm` in the
 * user's local timezone (no relative dates). Falls back to explicit `UTC` if
 * local timezone resolution is unavailable. Returns `""` on invalid input.
 */
export function formatMessageTimestamp(
  iso: string,
  options?: FormatTimestampOptions,
): string {
  if (!iso || iso.trim().length === 0) {
    return "";
  }
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) {
    return "";
  }

  const useLocal = options?.hasLocalTimeZone
    ? options.hasLocalTimeZone()
    : defaultHasLocalTimeZone();

  if (useLocal) {
    const yyyy = date.getFullYear();
    const mm = pad2(date.getMonth() + 1);
    const dd = pad2(date.getDate());
    const hh = pad2(date.getHours());
    const min = pad2(date.getMinutes());
    return `${yyyy}-${mm}-${dd} ${hh}:${min}`;
  }

  const yyyy = date.getUTCFullYear();
  const mm = pad2(date.getUTCMonth() + 1);
  const dd = pad2(date.getUTCDate());
  const hh = pad2(date.getUTCHours());
  const min = pad2(date.getUTCMinutes());
  return `${yyyy}-${mm}-${dd} ${hh}:${min} UTC`;
}
