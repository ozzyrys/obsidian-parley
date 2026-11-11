using System.Text;
using DiffPlex;
using DiffPlex.Chunkers;
using DiffPlex.Model;
using Parley.Core.Diffing;
using Parley.Core.Models;

namespace Parley.Core.Anchoring;

public static class MarkdownAnchorEngine
{
    public const int ContextRadiusChars = 48;
    public const int FuzzyWindowRadiusChars = 4096;
    public const double FuzzySimilarityThreshold = 0.72;

    public static string NormalizeLineEndings(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (!text.Contains('\r', StringComparison.Ordinal))
        {
            return text;
        }

        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '\r')
            {
                sb.Append('\n');
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }
            }
            else
            {
                sb.Append(ch);
            }
        }

        return sb.ToString();
    }

    public static bool UsesCrLf(string rawText)
    {
        ArgumentNullException.ThrowIfNull(rawText);
        return rawText.Contains("\r\n", StringComparison.Ordinal);
    }

    public static int MapLfOffsetToRawOffset(string rawText, int lfOffset)
    {
        if (lfOffset <= 0)
        {
            return 0;
        }

        int rawIndex = 0;
        int lfIndex = 0;
        while (rawIndex < rawText.Length && lfIndex < lfOffset)
        {
            if (rawText[rawIndex] == '\r' && rawIndex + 1 < rawText.Length && rawText[rawIndex + 1] == '\n')
            {
                rawIndex += 2;
                lfIndex++;
            }
            else
            {
                rawIndex++;
                lfIndex++;
            }
        }

        return rawIndex;
    }

    public static (int StartLine, int EndLine) ComputeLineSpan(ReadOnlySpan<char> lfDocText, int startOffset, int endOffset)
    {
        int clampedStart = Math.Clamp(startOffset, 0, lfDocText.Length);
        int clampedEnd = Math.Clamp(endOffset, clampedStart, lfDocText.Length);

        int startLine = 1;
        for (int i = 0; i < clampedStart; i++)
        {
            if (lfDocText[i] == '\n')
            {
                startLine++;
            }
        }

        int endLine = startLine;
        int effectiveEnd = clampedEnd > clampedStart && lfDocText[clampedEnd - 1] == '\n'
            ? clampedEnd - 1
            : clampedEnd;

        for (int i = clampedStart; i < effectiveEnd; i++)
        {
            if (lfDocText[i] == '\n')
            {
                endLine++;
            }
        }

        return (startLine, endLine);
    }

    public static int GetOffsetForLine(ReadOnlySpan<char> lfDocText, int oneBasedLine)
    {
        if (oneBasedLine <= 1 || lfDocText.IsEmpty)
        {
            return 0;
        }

        int currentLine = 1;
        for (int i = 0; i < lfDocText.Length; i++)
        {
            if (lfDocText[i] == '\n')
            {
                currentLine++;
                if (currentLine == oneBasedLine)
                {
                    return i + 1;
                }
            }
        }

        return lfDocText.Length;
    }

    public static MarkdownTextAnchor CreateFromOffsets(string docText, int startOffset, int endOffset)
    {
        string lfDoc = NormalizeLineEndings(docText);
        if (startOffset < 0 || endOffset < startOffset || endOffset > lfDoc.Length)
        {
            throw new ParleyValidationException(
                $"Invalid anchor offsets [{startOffset}..{endOffset}] for document length {lfDoc.Length}.",
                "invalid_anchor");
        }

        string slice = lfDoc.Substring(startOffset, endOffset - startOffset);
        if (slice.Length == 0)
        {
            throw new ParleyValidationException("Markdown text anchor quote must not be empty.", "invalid_anchor");
        }

        int prefixStart = Math.Max(0, startOffset - ContextRadiusChars);
        int suffixEnd = Math.Min(lfDoc.Length, endOffset + ContextRadiusChars);

        string prefix = lfDoc.Substring(prefixStart, startOffset - prefixStart);
        string suffix = lfDoc.Substring(endOffset, suffixEnd - endOffset);
        (int startLine, int endLine) = ComputeLineSpan(lfDoc, startOffset, endOffset);

        return new MarkdownTextAnchor
        {
            Status = AnchorStatus.Attached,
            Exact = slice,
            CurrentText = slice,
            Prefix = prefix,
            Suffix = suffix,
            StartLine = startLine,
            EndLine = endLine,
            StartOffset = startOffset,
            EndOffset = endOffset
        };
    }

    public static MarkdownTextAnchor CreateFromQuote(
        string docText,
        string quote,
        string? prefix = null,
        string? suffix = null,
        int? lineHint = null)
    {
        string lfDoc = NormalizeLineEndings(docText);
        string normalizedQuote = NormalizeLineEndings(quote);
        if (string.IsNullOrEmpty(normalizedQuote))
        {
            throw new ParleyValidationException("Quote must not be empty when creating a markdown_text anchor.", "invalid_anchor");
        }

        string normalizedPrefix = prefix is not null ? NormalizeLineEndings(prefix) : string.Empty;
        string normalizedSuffix = suffix is not null ? NormalizeLineEndings(suffix) : string.Empty;
        int expectedOffset = lineHint.HasValue && lineHint.Value > 0
            ? GetOffsetForLine(lfDoc, lineHint.Value)
            : 0;

        List<int> matches = FindAllOrdinalOccurrences(lfDoc, normalizedQuote);
        if (matches.Count == 1)
        {
            return CreateFromOffsets(lfDoc, matches[0], matches[0] + normalizedQuote.Length);
        }

        if (matches.Count > 1)
        {
            int bestStart = SelectBestExactOccurrence(
                lfDoc,
                matches,
                normalizedQuote.Length,
                normalizedPrefix,
                normalizedSuffix,
                expectedOffset,
                lineHint);
            return CreateFromOffsets(lfDoc, bestStart, bestStart + normalizedQuote.Length);
        }

        var syntheticAnchor = new MarkdownTextAnchor
        {
            Status = AnchorStatus.Orphaned,
            Exact = normalizedQuote,
            CurrentText = normalizedQuote,
            Prefix = normalizedPrefix,
            Suffix = normalizedSuffix,
            StartLine = Math.Max(1, lineHint ?? 1),
            EndLine = Math.Max(1, lineHint ?? 1),
            StartOffset = expectedOffset,
            EndOffset = Math.Min(lfDoc.Length, expectedOffset + normalizedQuote.Length)
        };

        return Reconcile(syntheticAnchor, lfDoc);
    }

    public static MarkdownTextAnchor Reconcile(MarkdownTextAnchor anchor, string lfDocText)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        ArgumentNullException.ThrowIfNull(lfDocText);

        string doc = lfDocText.Contains('\r', StringComparison.Ordinal)
            ? NormalizeLineEndings(lfDocText)
            : lfDocText;

        // Tier 1: O(1) exact slice check at StartOffset..EndOffset against CurrentText or Exact
        if (TryMatchAtOffsets(doc, anchor, out MarkdownTextAnchor? tier1Result))
        {
            return tier1Result;
        }

        // Tier 2: Ordinal substring search across document (CurrentText first, then Exact)
        if (TryTier2ExactSearch(doc, anchor, out MarkdownTextAnchor? tier2Result))
        {
            return tier2Result;
        }

        // Tier 3: Windowed fuzzy match around StartOffset +- 4096, falling back to full document
        if (TryTier3FuzzySearch(doc, anchor, out MarkdownTextAnchor? tier3Result))
        {
            return tier3Result;
        }

        return anchor with
        {
            Status = AnchorStatus.Orphaned
        };
    }

    private static bool TryMatchAtOffsets(string doc, MarkdownTextAnchor anchor, out MarkdownTextAnchor result)
    {
        result = anchor;
        int start = anchor.StartOffset;
        int end = anchor.EndOffset;
        if (start < 0 || end <= start || end > doc.Length)
        {
            return false;
        }

        ReadOnlySpan<char> slice = doc.AsSpan(start, end - start);
        if (anchor.CurrentText.Length > 0 && slice.SequenceEqual(anchor.CurrentText.AsSpan()))
        {
            // Keep Drifted status if CurrentText had already drifted away from Exact; otherwise Attached
            AnchorStatus status = string.Equals(anchor.CurrentText, anchor.Exact, StringComparison.Ordinal)
                ? AnchorStatus.Attached
                : AnchorStatus.Drifted;
            (int startLine, int endLine) = ComputeLineSpan(doc, start, end);
            result = UpdateContextAndLines(doc, anchor, start, end, anchor.CurrentText, status, startLine, endLine);
            return true;
        }

        if (anchor.Exact.Length > 0 && slice.SequenceEqual(anchor.Exact.AsSpan()))
        {
            (int startLine, int endLine) = ComputeLineSpan(doc, start, end);
            result = UpdateContextAndLines(doc, anchor, start, end, anchor.Exact, AnchorStatus.Attached, startLine, endLine);
            return true;
        }

        return false;
    }

    private static bool TryTier2ExactSearch(string doc, MarkdownTextAnchor anchor, out MarkdownTextAnchor result)
    {
        result = anchor;

        if (!string.IsNullOrEmpty(anchor.CurrentText))
        {
            List<int> currentHits = FindAllOrdinalOccurrences(doc, anchor.CurrentText);
            if (currentHits.Count > 0)
            {
                int bestStart = currentHits.Count == 1
                    ? currentHits[0]
                    : SelectBestExactOccurrence(
                        doc,
                        currentHits,
                        anchor.CurrentText.Length,
                        anchor.Prefix,
                        anchor.Suffix,
                        anchor.StartOffset,
                        anchor.StartLine);

                int bestEnd = bestStart + anchor.CurrentText.Length;
                AnchorStatus status = string.Equals(anchor.CurrentText, anchor.Exact, StringComparison.Ordinal)
                    ? AnchorStatus.Attached
                    : AnchorStatus.Drifted;
                (int startLine, int endLine) = ComputeLineSpan(doc, bestStart, bestEnd);
                result = UpdateContextAndLines(doc, anchor, bestStart, bestEnd, anchor.CurrentText, status, startLine, endLine);
                return true;
            }
        }

        if (!string.IsNullOrEmpty(anchor.Exact)
            && !string.Equals(anchor.Exact, anchor.CurrentText, StringComparison.Ordinal))
        {
            List<int> exactHits = FindAllOrdinalOccurrences(doc, anchor.Exact);
            if (exactHits.Count > 0)
            {
                int bestStart = exactHits.Count == 1
                    ? exactHits[0]
                    : SelectBestExactOccurrence(
                        doc,
                        exactHits,
                        anchor.Exact.Length,
                        anchor.Prefix,
                        anchor.Suffix,
                        anchor.StartOffset,
                        anchor.StartLine);

                int bestEnd = bestStart + anchor.Exact.Length;
                (int startLine, int endLine) = ComputeLineSpan(doc, bestStart, bestEnd);
                result = UpdateContextAndLines(doc, anchor, bestStart, bestEnd, anchor.Exact, AnchorStatus.Attached, startLine, endLine);
                return true;
            }
        }

        return false;
    }

    private static bool TryTier3FuzzySearch(string doc, MarkdownTextAnchor anchor, out MarkdownTextAnchor result)
    {
        result = anchor;
        if (doc.Length == 0 || string.IsNullOrEmpty(anchor.Exact))
        {
            return false;
        }

        int center = Math.Clamp(anchor.StartOffset, 0, doc.Length);
        int winStart = Math.Max(0, center - FuzzyWindowRadiusChars);
        int winEnd = Math.Min(doc.Length, center + anchor.Exact.Length + FuzzyWindowRadiusChars);

        bool searchedWholeDoc = winStart == 0 && winEnd == doc.Length;
        if (TryFuzzyMatchInRange(doc, winStart, winEnd, anchor, out int matchStart, out int matchEnd, out _))
        {
            result = BuildDriftedResult(doc, anchor, matchStart, matchEnd);
            return true;
        }

        if (!searchedWholeDoc
            && TryFuzzyMatchInRange(doc, 0, doc.Length, anchor, out matchStart, out matchEnd, out _))
        {
            result = BuildDriftedResult(doc, anchor, matchStart, matchEnd);
            return true;
        }

        return false;
    }

    private static MarkdownTextAnchor BuildDriftedResult(string doc, MarkdownTextAnchor anchor, int matchStart, int matchEnd)
    {
        string newCurrent = doc.Substring(matchStart, matchEnd - matchStart);
        AnchorStatus status = string.Equals(newCurrent, anchor.Exact, StringComparison.Ordinal)
            ? AnchorStatus.Attached
            : AnchorStatus.Drifted;
        (int startLine, int endLine) = ComputeLineSpan(doc, matchStart, matchEnd);
        return UpdateContextAndLines(doc, anchor, matchStart, matchEnd, newCurrent, status, startLine, endLine);
    }

    private static MarkdownTextAnchor UpdateContextAndLines(
        string doc,
        MarkdownTextAnchor anchor,
        int startOffset,
        int endOffset,
        string currentText,
        AnchorStatus status,
        int startLine,
        int endLine)
    {
        int prefixStart = Math.Max(0, startOffset - ContextRadiusChars);
        int suffixEnd = Math.Min(doc.Length, endOffset + ContextRadiusChars);
        string updatedPrefix = doc.Substring(prefixStart, startOffset - prefixStart);
        string updatedSuffix = doc.Substring(endOffset, suffixEnd - endOffset);

        return anchor with
        {
            Status = status,
            CurrentText = currentText,
            Prefix = updatedPrefix,
            Suffix = updatedSuffix,
            StartOffset = startOffset,
            EndOffset = endOffset,
            StartLine = startLine,
            EndLine = endLine
        };
    }

    private static bool TryFuzzyMatchInRange(
        string doc,
        int windowStart,
        int windowEnd,
        MarkdownTextAnchor anchor,
        out int bestStart,
        out int bestEnd,
        out double bestScore)
    {
        bestStart = -1;
        bestEnd = -1;
        bestScore = 0.0;

        int windowLen = windowEnd - windowStart;
        if (windowLen <= 0)
        {
            return false;
        }

        string windowText = doc.Substring(windowStart, windowLen);
        var candidates = new List<(int Start, int End)>(8);

        // Strategy A: Context bracketing using Prefix / Suffix exact or tail/head anchors
        CollectContextBracketedCandidates(windowText, windowStart, anchor, candidates);

        // Strategy B: DiffPlex word-level alignment of (Prefix + Exact + Suffix) against windowText
        CollectDiffPlexAlignedCandidates(windowText, windowStart, anchor, candidates);

        // Strategy C: Line/sentence candidates for modified wording when prefix/suffix also changed
        CollectStructuralSpanCandidates(windowText, windowStart, anchor, candidates);

        foreach ((int candStart, int candEnd) in candidates)
        {
            if (candStart < windowStart || candEnd <= candStart || candEnd > windowEnd)
            {
                continue;
            }

            // Trim accidental leading/trailing whitespace drift if Exact wasn't whitespace-padded
            (int trimmedStart, int trimmedEnd) = TrimMatchingBounds(doc, candStart, candEnd, anchor.Exact);
            if (trimmedEnd <= trimmedStart)
            {
                continue;
            }

            string candidateSlice = doc.Substring(trimmedStart, trimmedEnd - trimmedStart);
            double score = ComputeFuzzyCandidateScore(doc, trimmedStart, trimmedEnd, candidateSlice, anchor);
            if (score > bestScore)
            {
                bestScore = score;
                bestStart = trimmedStart;
                bestEnd = trimmedEnd;
            }
        }

        return bestScore >= FuzzySimilarityThreshold && bestStart >= 0 && bestEnd > bestStart;
    }

    private static void CollectContextBracketedCandidates(
        string windowText,
        int windowStart,
        MarkdownTextAnchor anchor,
        List<(int Start, int End)> candidates)
    {
        string prefixProbe = GetTailProbe(anchor.Prefix, 24);
        string suffixProbe = GetHeadProbe(anchor.Suffix, 24);

        if (prefixProbe.Length < 4 && anchor.Prefix.Length > 0)
        {
            prefixProbe = anchor.Prefix;
        }

        if (suffixProbe.Length < 4 && anchor.Suffix.Length > 0)
        {
            suffixProbe = anchor.Suffix;
        }

        int maxPlausibleLen = Math.Max(anchor.Exact.Length * 4, anchor.Exact.Length + 256);

        if (prefixProbe.Length >= 3 && suffixProbe.Length >= 3)
        {
            List<int> pHits = FindAllOrdinalOccurrences(windowText, prefixProbe);
            List<int> sHits = FindAllOrdinalOccurrences(windowText, suffixProbe);

            foreach (int p in pHits)
            {
                int contentStart = p + prefixProbe.Length;
                foreach (int s in sHits)
                {
                    int spanLen = s - contentStart;
                    if (spanLen > 0 && spanLen <= maxPlausibleLen)
                    {
                        candidates.Add((windowStart + contentStart, windowStart + s));
                        break;
                    }
                }
            }
        }

        // If only prefix matched (suffix edited) or only suffix matched (prefix edited), project span up to newline/sentence boundary
        if (prefixProbe.Length >= 5)
        {
            foreach (int p in FindAllOrdinalOccurrences(windowText, prefixProbe))
            {
                int contentStart = p + prefixProbe.Length;
                int approxEnd = FindNaturalEndNear(windowText, contentStart, anchor.Exact);
                if (approxEnd > contentStart)
                {
                    candidates.Add((windowStart + contentStart, windowStart + approxEnd));
                }
            }
        }

        if (suffixProbe.Length >= 5)
        {
            foreach (int s in FindAllOrdinalOccurrences(windowText, suffixProbe))
            {
                int approxStart = FindNaturalStartNear(windowText, s, anchor.Exact);
                if (approxStart < s)
                {
                    candidates.Add((windowStart + approxStart, windowStart + s));
                }
            }
        }
    }

    private static void CollectDiffPlexAlignedCandidates(
        string windowText,
        int windowStart,
        MarkdownTextAnchor anchor,
        List<(int Start, int End)> candidates)
    {
        string target = anchor.CurrentText.Length > 0 ? anchor.CurrentText : anchor.Exact;
        string composite = string.Concat(anchor.Prefix, target, anchor.Suffix);
        if (composite.Length == 0)
        {
            return;
        }

        string[] compTokens = WordDiffEngine.Tokenizer.Chunk(composite);
        string[] winTokens = WordDiffEngine.Tokenizer.Chunk(windowText);
        if (compTokens.Length == 0 || winTokens.Length == 0)
        {
            return;
        }

        // Compute character start offsets for every token in composite and windowText
        int[] compOffsets = ComputeTokenOffsets(compTokens);
        int[] winOffsets = ComputeTokenOffsets(winTokens);

        int targetCharStart = anchor.Prefix.Length;
        int targetCharEnd = anchor.Prefix.Length + target.Length;

        int targetStartToken = FindTokenAtOrAfter(compOffsets, compTokens, targetCharStart);
        int targetEndTokenExclusive = FindTokenEndAtOrBefore(compOffsets, compTokens, targetCharEnd);
        if (targetEndTokenExclusive <= targetStartToken)
        {
            return;
        }

        DiffResult diff = Differ.Instance.CreateDiffs(
            composite,
            windowText,
            ignoreWhiteSpace: false,
            ignoreCase: false,
            WordDiffEngine.Tokenizer);

        // Map unchanged tokens in [targetStartToken, targetEndTokenExclusive) from composite -> windowText
        int aIdx = 0;
        int bIdx = 0;
        int firstMatchedWinToken = -1;
        int lastMatchedWinToken = -1;
        int matchedPrefixEndWinToken = -1;
        int matchedSuffixStartWinToken = -1;

        foreach (DiffBlock block in diff.DiffBlocks)
        {
            while (aIdx < block.DeleteStartA)
            {
                RecordAlignedToken(
                    aIdx,
                    bIdx,
                    targetStartToken,
                    targetEndTokenExclusive,
                    ref matchedPrefixEndWinToken,
                    ref firstMatchedWinToken,
                    ref lastMatchedWinToken,
                    ref matchedSuffixStartWinToken);
                aIdx++;
                bIdx++;
            }

            aIdx = block.DeleteStartA + block.DeleteCountA;
            bIdx = block.InsertStartB + block.InsertCountB;
        }

        while (aIdx < compTokens.Length && bIdx < winTokens.Length)
        {
            RecordAlignedToken(
                aIdx,
                bIdx,
                targetStartToken,
                targetEndTokenExclusive,
                ref matchedPrefixEndWinToken,
                ref firstMatchedWinToken,
                ref lastMatchedWinToken,
                ref matchedSuffixStartWinToken);
            aIdx++;
            bIdx++;
        }

        if (firstMatchedWinToken >= 0 && lastMatchedWinToken >= firstMatchedWinToken)
        {
            int startChar = winOffsets[firstMatchedWinToken];
            int endChar = winOffsets[lastMatchedWinToken] + winTokens[lastMatchedWinToken].Length;
            candidates.Add((windowStart + startChar, windowStart + endChar));
        }

        if (matchedPrefixEndWinToken >= 0 && matchedSuffixStartWinToken > matchedPrefixEndWinToken + 1)
        {
            int bracketStart = winOffsets[matchedPrefixEndWinToken + 1];
            int bracketEnd = winOffsets[matchedSuffixStartWinToken];
            if (bracketEnd > bracketStart && bracketEnd - bracketStart <= Math.Max(target.Length * 4, target.Length + 256))
            {
                candidates.Add((windowStart + bracketStart, windowStart + bracketEnd));
            }
        }
    }

    private static void RecordAlignedToken(
        int aIdx,
        int bIdx,
        int targetStartToken,
        int targetEndTokenExclusive,
        ref int matchedPrefixEndWinToken,
        ref int firstMatchedWinToken,
        ref int lastMatchedWinToken,
        ref int matchedSuffixStartWinToken)
    {
        if (aIdx < targetStartToken)
        {
            matchedPrefixEndWinToken = bIdx;
        }
        else if (aIdx < targetEndTokenExclusive)
        {
            if (firstMatchedWinToken < 0)
            {
                firstMatchedWinToken = bIdx;
            }

            lastMatchedWinToken = bIdx;
        }
        else if (matchedSuffixStartWinToken < 0)
        {
            matchedSuffixStartWinToken = bIdx;
        }
    }

    private static void CollectStructuralSpanCandidates(
        string windowText,
        int windowStart,
        MarkdownTextAnchor anchor,
        List<(int Start, int End)> candidates)
    {
        int targetLineCount = Math.Max(1, CountNewlines(anchor.Exact) + 1);

        // Collect line start/end offsets within windowText
        var lineBounds = new List<(int Start, int End)>();
        int lineStart = 0;
        for (int i = 0; i < windowText.Length; i++)
        {
            if (windowText[i] == '\n')
            {
                lineBounds.Add((lineStart, i));
                lineStart = i + 1;
            }
        }

        if (lineStart <= windowText.Length)
        {
            lineBounds.Add((lineStart, windowText.Length));
        }

        for (int i = 0; i < lineBounds.Count; i++)
        {
            int endLineIdx = Math.Min(lineBounds.Count - 1, i + targetLineCount - 1);
            int spanStart = lineBounds[i].Start;
            int spanEnd = lineBounds[endLineIdx].End;
            int len = spanEnd - spanStart;
            if (len <= 0)
            {
                continue;
            }

            // Quick length filter to avoid scoring wildly unrelated huge/tiny lines
            if (len >= anchor.Exact.Length / 3 && len <= anchor.Exact.Length * 3 + 64)
            {
                candidates.Add((windowStart + spanStart, windowStart + spanEnd));
            }
        }
    }

    private static double ComputeFuzzyCandidateScore(
        string doc,
        int candStart,
        int candEnd,
        string candidateSlice,
        MarkdownTextAnchor anchor)
    {
        double charSimExact = ComputeCharacterSimilarity(anchor.Exact, candidateSlice);
        double wordSimExact = ComputeWordSimilarity(anchor.Exact, candidateSlice);
        double textSim = Math.Max(charSimExact, (charSimExact * 0.65) + (wordSimExact * 0.35));

        if (!string.Equals(anchor.CurrentText, anchor.Exact, StringComparison.Ordinal) && anchor.CurrentText.Length > 0)
        {
            double charSimCurr = ComputeCharacterSimilarity(anchor.CurrentText, candidateSlice);
            textSim = Math.Max(textSim, charSimCurr * 0.95);
        }

        // Guard against completely unrelated strings bracketed by similar headings/whitespace
        if (textSim < 0.45)
        {
            return 0.0;
        }

        bool hasPrefix = anchor.Prefix.Length > 0;
        bool hasSuffix = anchor.Suffix.Length > 0;

        if (!hasPrefix && !hasSuffix)
        {
            return textSim;
        }

        int docPrefixStart = Math.Max(0, candStart - anchor.Prefix.Length);
        ReadOnlySpan<char> docPrefix = doc.AsSpan(docPrefixStart, candStart - docPrefixStart);
        int docSuffixLen = Math.Min(anchor.Suffix.Length, doc.Length - candEnd);
        ReadOnlySpan<char> docSuffix = doc.AsSpan(candEnd, docSuffixLen);

        double prefixScore = hasPrefix
            ? (double)LongestCommonSuffixLength(docPrefix, anchor.Prefix.AsSpan()) / anchor.Prefix.Length
            : 0.0;
        double suffixScore = hasSuffix
            ? (double)LongestCommonPrefixLength(docSuffix, anchor.Suffix.AsSpan()) / anchor.Suffix.Length
            : 0.0;

        double contextScore = hasPrefix && hasSuffix
            ? (prefixScore + suffixScore) * 0.5
            : (hasPrefix ? prefixScore : suffixScore);

        // Combine text similarity and surrounding context bonus (if context matched cleanly, a reworded sentence easily clears 0.72;
        // if context also shifted slightly, high text similarity alone still carries it).
        double blended = (textSim * 0.78) + (contextScore * 0.22);
        return Math.Max(textSim, blended);
    }

    public static double ComputeCharacterSimilarity(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.Ordinal))
        {
            return 1.0;
        }

        if (a.Length == 0 || b.Length == 0)
        {
            return 0.0;
        }

        DiffResult diff = Differ.Instance.CreateCharacterDiffs(a, b, ignoreWhitespace: false, ignoreCase: false);
        int deleted = 0;
        foreach (DiffBlock block in diff.DiffBlocks)
        {
            deleted += block.DeleteCountA;
        }

        int unchanged = a.Length - deleted;
        return (2.0 * unchanged) / (a.Length + b.Length);
    }

    private static double ComputeWordSimilarity(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.Ordinal))
        {
            return 1.0;
        }

        DiffResult diff = Differ.Instance.CreateDiffs(
            a,
            b,
            ignoreWhiteSpace: true,
            ignoreCase: false,
            WordChunker.Instance);

        int totalTokens = diff.PiecesOld.Length + diff.PiecesNew.Length;
        if (totalTokens == 0)
        {
            return 0.0;
        }

        int deleted = 0;
        foreach (DiffBlock block in diff.DiffBlocks)
        {
            deleted += block.DeleteCountA;
        }

        int unchanged = diff.PiecesOld.Length - deleted;
        return (2.0 * unchanged) / totalTokens;
    }

    private static int SelectBestExactOccurrence(
        string doc,
        List<int> matchOffsets,
        int matchLength,
        string expectedPrefix,
        string expectedSuffix,
        int expectedStartOffset,
        int? expectedStartLine)
    {
        int bestOffset = matchOffsets[0];
        double bestScore = double.NegativeInfinity;
        int docScale = Math.Max(1, doc.Length);

        foreach (int candidateStart in matchOffsets)
        {
            int candidateEnd = candidateStart + matchLength;

            double prefixOverlap = 0.0;
            if (expectedPrefix.Length > 0)
            {
                int sliceStart = Math.Max(0, candidateStart - expectedPrefix.Length);
                ReadOnlySpan<char> actualPrefix = doc.AsSpan(sliceStart, candidateStart - sliceStart);
                int lcs = LongestCommonSuffixLength(actualPrefix, expectedPrefix.AsSpan());
                prefixOverlap = (double)lcs / expectedPrefix.Length;
            }

            double suffixOverlap = 0.0;
            if (expectedSuffix.Length > 0)
            {
                int sliceLen = Math.Min(expectedSuffix.Length, doc.Length - candidateEnd);
                ReadOnlySpan<char> actualSuffix = doc.AsSpan(candidateEnd, sliceLen);
                int lcp = LongestCommonPrefixLength(actualSuffix, expectedSuffix.AsSpan());
                suffixOverlap = (double)lcp / expectedSuffix.Length;
            }

            int delta = Math.Abs(candidateStart - expectedStartOffset);
            double distanceScore = 1.0 / (1.0 + ((double)delta / Math.Min(docScale, 1024)));

            if (expectedStartLine.HasValue && expectedStartLine.Value > 0)
            {
                (int candLine, _) = ComputeLineSpan(doc, candidateStart, candidateEnd);
                if (candLine == expectedStartLine.Value)
                {
                    distanceScore = Math.Min(1.0, distanceScore + 0.25);
                }
            }

            // Canonical weights from docs/01-storage-and-anchoring.md:
            // prefix LCSuffix (0.45) + suffix LCPrefix (0.45) + inverse distance decay (0.10)
            double score = (0.45 * prefixOverlap) + (0.45 * suffixOverlap) + (0.10 * distanceScore);
            if (score > bestScore
                || (Math.Abs(score - bestScore) < 1e-9 && delta < Math.Abs(bestOffset - expectedStartOffset)))
            {
                bestScore = score;
                bestOffset = candidateStart;
            }
        }

        return bestOffset;
    }

    private static List<int> FindAllOrdinalOccurrences(string haystack, string needle)
    {
        var results = new List<int>();
        if (needle.Length == 0 || haystack.Length < needle.Length)
        {
            return results;
        }

        int searchFrom = 0;
        while (searchFrom <= haystack.Length - needle.Length)
        {
            int idx = haystack.IndexOf(needle, searchFrom, StringComparison.Ordinal);
            if (idx < 0)
            {
                break;
            }

            results.Add(idx);
            searchFrom = idx + 1;
        }

        return results;
    }

    private static int LongestCommonSuffixLength(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        int len = Math.Min(a.Length, b.Length);
        int matched = 0;
        while (matched < len && a[a.Length - 1 - matched] == b[b.Length - 1 - matched])
        {
            matched++;
        }

        return matched;
    }

    private static int LongestCommonPrefixLength(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        int len = Math.Min(a.Length, b.Length);
        int matched = 0;
        while (matched < len && a[matched] == b[matched])
        {
            matched++;
        }

        return matched;
    }

    private static string GetTailProbe(string text, int maxLen)
        => text.Length <= maxLen ? text : text.Substring(text.Length - maxLen);

    private static string GetHeadProbe(string text, int maxLen)
        => text.Length <= maxLen ? text : text.Substring(0, maxLen);

    private static int FindNaturalEndNear(string text, int start, string referenceExact)
    {
        int maxEnd = Math.Min(text.Length, start + Math.Max(referenceExact.Length * 2, referenceExact.Length + 80));
        bool singleLine = !referenceExact.Contains('\n', StringComparison.Ordinal);
        char terminalPunct = referenceExact.Length > 0 ? referenceExact[^1] : '\0';

        for (int i = start; i < maxEnd; i++)
        {
            char ch = text[i];
            if (singleLine && ch == '\n')
            {
                return i;
            }

            if ((terminalPunct is '.' or '!' or '?')
                && ch == terminalPunct
                && i - start >= referenceExact.Length / 2)
            {
                return i + 1;
            }
        }

        return Math.Min(text.Length, start + referenceExact.Length);
    }

    private static int FindNaturalStartNear(string text, int end, string referenceExact)
    {
        int minStart = Math.Max(0, end - Math.Max(referenceExact.Length * 2, referenceExact.Length + 80));
        bool singleLine = !referenceExact.Contains('\n', StringComparison.Ordinal);

        for (int i = end - 1; i >= minStart; i--)
        {
            if (singleLine && text[i] == '\n')
            {
                return i + 1;
            }
        }

        return Math.Max(0, end - referenceExact.Length);
    }

    private static (int Start, int End) TrimMatchingBounds(string doc, int start, int end, string referenceExact)
    {
        bool leadingWs = referenceExact.Length > 0 && char.IsWhiteSpace(referenceExact[0]);
        bool trailingWs = referenceExact.Length > 0 && char.IsWhiteSpace(referenceExact[^1]);

        while (!leadingWs && start < end && char.IsWhiteSpace(doc[start]))
        {
            start++;
        }

        while (!trailingWs && end > start && char.IsWhiteSpace(doc[end - 1]))
        {
            end--;
        }

        return (start, end);
    }

    private static int[] ComputeTokenOffsets(string[] tokens)
    {
        int[] offsets = new int[tokens.Length];
        int running = 0;
        for (int i = 0; i < tokens.Length; i++)
        {
            offsets[i] = running;
            running += tokens[i].Length;
        }

        return offsets;
    }

    private static int FindTokenAtOrAfter(int[] offsets, string[] tokens, int charPos)
    {
        for (int i = 0; i < tokens.Length; i++)
        {
            if (offsets[i] + tokens[i].Length > charPos)
            {
                return i;
            }
        }

        return tokens.Length;
    }

    private static int FindTokenEndAtOrBefore(int[] offsets, string[] tokens, int charEnd)
    {
        for (int i = tokens.Length - 1; i >= 0; i--)
        {
            if (offsets[i] < charEnd)
            {
                return i + 1;
            }
        }

        return 0;
    }

    private static int CountNewlines(string text)
    {
        int count = 0;
        foreach (char ch in text)
        {
            if (ch == '\n')
            {
                count++;
            }
        }

        return count;
    }
}
