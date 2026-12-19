/** TS mirror of daemon `TagNormalizer.Normalize`: strip all whitespace, lowercase,
 * drop empties/over-length, dedupe first-occurrence, cap 16 tags / 32 chars. */
export const MAX_TAGS_PER_THREAD = 16;
export const MAX_TAG_LENGTH = 32;

export function normalizeTags(tags: readonly (string | null | undefined)[]): string[] {
  const seen = new Set<string>();
  const result: string[] = [];
  for (const tag of tags) {
    if (result.length >= MAX_TAGS_PER_THREAD) break;
    if (tag === null || tag === undefined) continue;
    const normalized = [...tag].filter((c) => !/\s/.test(c)).join("").toLowerCase();
    if (normalized.length === 0 || normalized.length > MAX_TAG_LENGTH || seen.has(normalized)) continue;
    seen.add(normalized);
    result.push(normalized);
  }
  return result;
}
