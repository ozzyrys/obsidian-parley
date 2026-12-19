namespace Parley.Core;

public static class TagNormalizer
{
    public const int MaxTagsPerThread = 16;
    public const int MaxTagLength = 32;

    public static IReadOnlyList<string> Normalize(IReadOnlyList<string>? tags)
    {
        if (tags is null || tags.Count == 0)
        {
            return Array.Empty<string>();
        }

        var result = new List<string>(Math.Min(tags.Count, MaxTagsPerThread));
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var tag in tags)
        {
            if (result.Count >= MaxTagsPerThread)
            {
                break;
            }

            if (tag is null)
            {
                continue;
            }

            var normalized = string.Concat(tag.Where(c => !char.IsWhiteSpace(c) && c != '\uFEFF')).ToLowerInvariant();

            if (normalized.Length is 0 or > MaxTagLength || !seen.Add(normalized))
            {
                continue;
            }

            result.Add(normalized);
        }

        return result;
    }
}
