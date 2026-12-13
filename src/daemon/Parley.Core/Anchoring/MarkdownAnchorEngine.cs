using System.Text;
using DiffPlex;
using DiffPlex.Chunkers;
using Parley.Core.Diffing;
using Parley.Core.Models;

namespace Parley.Core.Anchoring;

public static class MarkdownAnchorEngine
{
    public const int ContextRadiusChars = 48;
    private const int FuzzyWindowRadiusChars = 4096;
    private const double FuzzySimilarityThreshold = 0.72;

    public static string NormalizeLineEndings(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (!text.Contains('\r', StringComparison.Ordinal))
        {
            return text;
        }

        var sb = new StringBuilder(text.Length);

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];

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

        var rawIndex = 0;
        var lfIndex = 0;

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
        var clampedStart = Math.Clamp(startOffset, 0, lfDocText.Length);
        var clampedEnd = Math.Clamp(endOffset, clampedStart, lfDocText.Length);

        var startLine = 1;

        for (var i = 0; i < clampedStart; i++)
        {
            if (lfDocText[i] == '\n')
            {
                startLine++;
            }
        }

        var endLine = startLine;
        var effectiveEnd = clampedEnd > clampedStart && lfDocText[clampedEnd - 1] == '\n' ? clampedEnd - 1 : clampedEnd;

        for (var i = clampedStart; i < effectiveEnd; i++)
        {
            if (lfDocText[i] == '\n')
            {
                endLine++;
            }
        }

        return (startLine, endLine);
    }

    private static int GetOffsetForLine(ReadOnlySpan<char> lfDocText, int oneBasedLine)
    {
        if (oneBasedLine <= 1 || lfDocText.IsEmpty)
        {
            return 0;
        }

        var currentLine = 1;

        for (var i = 0; i < lfDocText.Length; i++)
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
        var lfDoc = NormalizeLineEndings(docText);

        if (startOffset < 0 || endOffset < startOffset || endOffset > lfDoc.Length)
        {
            throw new ParleyValidationException(
                $"Invalid anchor offsets [{startOffset}..{endOffset}] for document length {lfDoc.Length}.",
                "invalid_anchor");
        }

        var slice = lfDoc.Substring(startOffset, endOffset - startOffset);

        if (slice.Length == 0)
        {
            throw new ParleyValidationException("Markdown text anchor quote must not be empty.", "invalid_anchor");
        }

        var prefixStart = Math.Max(0, startOffset - ContextRadiusChars);
        var suffixEnd = Math.Min(lfDoc.Length, endOffset + ContextRadiusChars);

        var prefix = lfDoc.Substring(prefixStart, startOffset - prefixStart);
        var suffix = lfDoc.Substring(endOffset, suffixEnd - endOffset);
        var (startLine, endLine) = ComputeLineSpan(lfDoc, startOffset, endOffset);

        return new()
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

    public static MarkdownTextAnchor CreateFromQuote(string docText, string quote, string? prefix = null, string? suffix = null, int? lineHint = null)
    {
        var lfDoc = NormalizeLineEndings(docText);
        var normalizedQuote = NormalizeLineEndings(quote);

        if (string.IsNullOrEmpty(normalizedQuote))
        {
            throw new ParleyValidationException("Quote must not be empty when creating a markdown_text anchor.", "invalid_anchor");
        }

        var normalizedPrefix = prefix is not null ? NormalizeLineEndings(prefix) : string.Empty;
        var normalizedSuffix = suffix is not null ? NormalizeLineEndings(suffix) : string.Empty;
        var expectedOffset = lineHint.HasValue && lineHint.Value > 0 ? GetOffsetForLine(lfDoc, lineHint.Value) : 0;

        var matches = FindAllOrdinalOccurrences(lfDoc, normalizedQuote);

        if (matches.Count == 1)
        {
            return CreateFromOffsets(lfDoc, matches[0], matches[0] + normalizedQuote.Length);
        }

        if (matches.Count > 1)
        {
            var bestStart = SelectBestExactOccurrence(
                lfDoc,
                matches,
                normalizedQuote.Length,
                normalizedPrefix,
                normalizedSuffix,
                expectedOffset,
                lineHint);

            return CreateFromOffsets(lfDoc, bestStart, bestStart + normalizedQuote.Length);
        }

        var wsMatches = FindAllHorizontalWhitespaceOccurrences(lfDoc, normalizedQuote);

        if (wsMatches.Count == 1)
        {
            return CreateFromOffsets(lfDoc, wsMatches[0].Start, wsMatches[0].End);
        }

        if (wsMatches.Count > 1)
        {
            var bestSpan = SelectBestOccurrence(
                lfDoc,
                wsMatches,
                normalizedPrefix,
                normalizedSuffix,
                expectedOffset,
                lineHint);

            return CreateFromOffsets(lfDoc, bestSpan.Start, bestSpan.End);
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

        var doc = lfDocText.Contains('\r', StringComparison.Ordinal) ? NormalizeLineEndings(lfDocText) : lfDocText;

        // Tier 1: O(1) exact slice check at StartOffset..EndOffset against CurrentText or Exact
        if (TryMatchAtOffsets(doc, anchor, out var tier1Result))
        {
            return tier1Result;
        }

        // Tier 2: Ordinal substring search across document (CurrentText first, then Exact)
        if (TryTier2ExactSearch(doc, anchor, out var tier2Result))
        {
            return tier2Result;
        }

        // Tier 3: Windowed fuzzy match around StartOffset +- 4096, falling back to full document
        if (TryTier3FuzzySearch(doc, anchor, out var tier3Result))
        {
            return tier3Result;
        }

        return anchor with
        {
            Status = AnchorStatus.Orphaned
        };
    }

    private static AnchorStatus ResolveStatus(string currentText, string exact)
        => HorizontalWhitespaceEquals(currentText.AsSpan(), exact.AsSpan())
            ? AnchorStatus.Attached
            : AnchorStatus.Drifted;

    private static bool TryMatchAtOffsets(string doc, MarkdownTextAnchor anchor, out MarkdownTextAnchor result)
    {
        result = anchor;
        var start = anchor.StartOffset;
        var end = anchor.EndOffset;

        if (start < 0 || end <= start || end > doc.Length)
        {
            return false;
        }

        var slice = doc.AsSpan(start, end - start);

        if (anchor.CurrentText.Length > 0 && slice.SequenceEqual(anchor.CurrentText.AsSpan()))
        {
            // Keep Drifted status if CurrentText had already drifted away from Exact; otherwise Attached
            var status = ResolveStatus(anchor.CurrentText, anchor.Exact);
            var (startLine, endLine) = ComputeLineSpan(doc, start, end);
            result = UpdateContextAndLines(doc, anchor, start, end, anchor.CurrentText, status, startLine, endLine);

            return true;
        }

        if (anchor.Exact.Length > 0 && slice.SequenceEqual(anchor.Exact.AsSpan()))
        {
            var (startLine, endLine) = ComputeLineSpan(doc, start, end);
            result = UpdateContextAndLines(doc, anchor, start, end, anchor.Exact, AnchorStatus.Attached, startLine, endLine);

            return true;
        }

        if (anchor.Exact.Length > 0 && HorizontalWhitespaceEquals(slice, anchor.Exact.AsSpan()))
        {
            var sliceStr = doc.Substring(start, end - start);
            var (startLine, endLine) = ComputeLineSpan(doc, start, end);
            result = UpdateContextAndLines(doc, anchor, start, end, sliceStr, AnchorStatus.Attached, startLine, endLine);

            return true;
        }

        if (anchor.CurrentText.Length > 0 && HorizontalWhitespaceEquals(slice, anchor.CurrentText.AsSpan()))
        {
            var sliceStr = doc.Substring(start, end - start);
            var status = ResolveStatus(sliceStr, anchor.Exact);
            var (startLine, endLine) = ComputeLineSpan(doc, start, end);
            result = UpdateContextAndLines(doc, anchor, start, end, sliceStr, status, startLine, endLine);

            return true;
        }

        return false;
    }

    private static bool TryTier2ExactSearch(string doc, MarkdownTextAnchor anchor, out MarkdownTextAnchor result)
    {
        result = anchor;

        if (!string.IsNullOrEmpty(anchor.CurrentText))
        {
            var currentHits = FindAllOrdinalOccurrences(doc, anchor.CurrentText);

            if (currentHits.Count > 0)
            {
                var bestStart = currentHits.Count == 1
                    ? currentHits[0]
                    : SelectBestExactOccurrence(
                        doc,
                        currentHits,
                        anchor.CurrentText.Length,
                        anchor.Prefix,
                        anchor.Suffix,
                        anchor.StartOffset,
                        anchor.StartLine);

                var bestEnd = bestStart + anchor.CurrentText.Length;
                var status = ResolveStatus(anchor.CurrentText, anchor.Exact);
                var (startLine, endLine) = ComputeLineSpan(doc, bestStart, bestEnd);
                result = UpdateContextAndLines(doc, anchor, bestStart, bestEnd, anchor.CurrentText, status, startLine, endLine);

                return true;
            }
        }

        if (!string.IsNullOrEmpty(anchor.Exact) && !string.Equals(anchor.Exact, anchor.CurrentText, StringComparison.Ordinal))
        {
            var exactHits = FindAllOrdinalOccurrences(doc, anchor.Exact);

            if (exactHits.Count > 0)
            {
                var bestStart = exactHits.Count == 1
                    ? exactHits[0]
                    : SelectBestExactOccurrence(
                        doc,
                        exactHits,
                        anchor.Exact.Length,
                        anchor.Prefix,
                        anchor.Suffix,
                        anchor.StartOffset,
                        anchor.StartLine);

                var bestEnd = bestStart + anchor.Exact.Length;
                var (startLine, endLine) = ComputeLineSpan(doc, bestStart, bestEnd);
                result = UpdateContextAndLines(doc, anchor, bestStart, bestEnd, anchor.Exact, AnchorStatus.Attached, startLine, endLine);

                return true;
            }
        }

        if (!string.IsNullOrEmpty(anchor.Exact))
        {
            var exactWsHits = FindAllHorizontalWhitespaceOccurrences(doc, anchor.Exact);

            if (exactWsHits.Count > 0)
            {
                var bestSpan = exactWsHits.Count == 1
                    ? exactWsHits[0]
                    : SelectBestOccurrence(
                        doc,
                        exactWsHits,
                        anchor.Prefix,
                        anchor.Suffix,
                        anchor.StartOffset,
                        anchor.StartLine);

                var currentText = doc.Substring(bestSpan.Start, bestSpan.End - bestSpan.Start);
                var (startLine, endLine) = ComputeLineSpan(doc, bestSpan.Start, bestSpan.End);
                result = UpdateContextAndLines(doc, anchor, bestSpan.Start, bestSpan.End, currentText, AnchorStatus.Attached, startLine, endLine);

                return true;
            }
        }

        if (!string.IsNullOrEmpty(anchor.CurrentText) && !string.Equals(anchor.Exact, anchor.CurrentText, StringComparison.Ordinal))
        {
            var currentWsHits = FindAllHorizontalWhitespaceOccurrences(doc, anchor.CurrentText);

            if (currentWsHits.Count > 0)
            {
                var bestSpan = currentWsHits.Count == 1
                    ? currentWsHits[0]
                    : SelectBestOccurrence(
                        doc,
                        currentWsHits,
                        anchor.Prefix,
                        anchor.Suffix,
                        anchor.StartOffset,
                        anchor.StartLine);

                var currentText = doc.Substring(bestSpan.Start, bestSpan.End - bestSpan.Start);
                var status = ResolveStatus(currentText, anchor.Exact);
                var (startLine, endLine) = ComputeLineSpan(doc, bestSpan.Start, bestSpan.End);
                result = UpdateContextAndLines(doc, anchor, bestSpan.Start, bestSpan.End, currentText, status, startLine, endLine);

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

        var center = Math.Clamp(anchor.StartOffset, 0, doc.Length);
        var winStart = Math.Max(0, center - FuzzyWindowRadiusChars);
        var winEnd = Math.Min(doc.Length, center + anchor.Exact.Length + FuzzyWindowRadiusChars);

        var searchedWholeDoc = winStart == 0 && winEnd == doc.Length;

        if (TryFuzzyMatchInRange(doc, winStart, winEnd, anchor, out var matchStart, out var matchEnd, out _))
        {
            result = BuildDriftedResult(doc, anchor, matchStart, matchEnd);

            return true;
        }

        if (!searchedWholeDoc && TryFuzzyMatchInRange(doc, 0, doc.Length, anchor, out matchStart, out matchEnd, out _))
        {
            result = BuildDriftedResult(doc, anchor, matchStart, matchEnd);

            return true;
        }

        return false;
    }

    private static MarkdownTextAnchor BuildDriftedResult(string doc, MarkdownTextAnchor anchor, int matchStart, int matchEnd)
    {
        var newCurrent = doc.Substring(matchStart, matchEnd - matchStart);
        var status = ResolveStatus(newCurrent, anchor.Exact);
        var (startLine, endLine) = ComputeLineSpan(doc, matchStart, matchEnd);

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
        var prefixStart = Math.Max(0, startOffset - ContextRadiusChars);
        var suffixEnd = Math.Min(doc.Length, endOffset + ContextRadiusChars);
        var updatedPrefix = doc.Substring(prefixStart, startOffset - prefixStart);
        var updatedSuffix = doc.Substring(endOffset, suffixEnd - endOffset);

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

        var windowLen = windowEnd - windowStart;

        if (windowLen <= 0)
        {
            return false;
        }

        var windowText = doc.Substring(windowStart, windowLen);
        var candidates = new List<(int Start, int End)>(8);

        // Strategy A: Context bracketing using Prefix / Suffix exact or tail/head anchors
        CollectContextBracketedCandidates(windowText, windowStart, anchor, candidates);

        // Strategy B: DiffPlex word-level alignment of (Prefix + Exact + Suffix) against windowText
        CollectDiffPlexAlignedCandidates(windowText, windowStart, anchor, candidates);

        // Strategy C: Line/sentence candidates for modified wording when prefix/suffix also changed
        CollectStructuralSpanCandidates(windowText, windowStart, anchor, candidates);

        foreach (var (candStart, candEnd) in candidates)
        {
            if (candStart < windowStart || candEnd <= candStart || candEnd > windowEnd)
            {
                continue;
            }

            // Trim accidental leading/trailing whitespace drift if Exact wasn't whitespace-padded
            var (trimmedStart, trimmedEnd) = TrimMatchingBounds(doc, candStart, candEnd, anchor.Exact);

            if (trimmedEnd <= trimmedStart)
            {
                continue;
            }

            var candidateSlice = doc.Substring(trimmedStart, trimmedEnd - trimmedStart);
            var score = ComputeFuzzyCandidateScore(doc, trimmedStart, trimmedEnd, candidateSlice, anchor);

            if (score > bestScore)
            {
                bestScore = score;
                bestStart = trimmedStart;
                bestEnd = trimmedEnd;
            }
        }

        return bestScore >= FuzzySimilarityThreshold && bestStart >= 0 && bestEnd > bestStart;
    }

    private static void CollectContextBracketedCandidates(string windowText, int windowStart, MarkdownTextAnchor anchor, List<(int Start, int End)> candidates)
    {
        var prefixProbe = GetTailProbe(anchor.Prefix, 24);
        var suffixProbe = GetHeadProbe(anchor.Suffix, 24);

        if (prefixProbe.Length < 4 && anchor.Prefix.Length > 0)
        {
            prefixProbe = anchor.Prefix;
        }

        if (suffixProbe.Length < 4 && anchor.Suffix.Length > 0)
        {
            suffixProbe = anchor.Suffix;
        }

        var maxPlausibleLen = Math.Max(anchor.Exact.Length * 4, anchor.Exact.Length + 256);

        if (prefixProbe.Length >= 3 && suffixProbe.Length >= 3)
        {
            var pHits = FindAllOrdinalOccurrences(windowText, prefixProbe);
            var sHits = FindAllOrdinalOccurrences(windowText, suffixProbe);

            foreach (var p in pHits)
            {
                var contentStart = p + prefixProbe.Length;

                foreach (var s in sHits)
                {
                    var spanLen = s - contentStart;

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
            foreach (var p in FindAllOrdinalOccurrences(windowText, prefixProbe))
            {
                var contentStart = p + prefixProbe.Length;
                var approxEnd = FindNaturalEndNear(windowText, contentStart, anchor.Exact);

                if (approxEnd > contentStart)
                {
                    candidates.Add((windowStart + contentStart, windowStart + approxEnd));
                }
            }
        }

        if (suffixProbe.Length >= 5)
        {
            foreach (var s in FindAllOrdinalOccurrences(windowText, suffixProbe))
            {
                var approxStart = FindNaturalStartNear(windowText, s, anchor.Exact);

                if (approxStart < s)
                {
                    candidates.Add((windowStart + approxStart, windowStart + s));
                }
            }
        }
    }

    private static void CollectDiffPlexAlignedCandidates(string windowText, int windowStart, MarkdownTextAnchor anchor, List<(int Start, int End)> candidates)
    {
        var target = anchor.CurrentText.Length > 0 ? anchor.CurrentText : anchor.Exact;
        var composite = string.Concat(anchor.Prefix, target, anchor.Suffix);

        if (composite.Length == 0)
        {
            return;
        }

        IReadOnlyList<string> compTokens = WordDiffEngine.Tokenizer.Chunk(composite);
        IReadOnlyList<string> winTokens = WordDiffEngine.Tokenizer.Chunk(windowText);

        if (compTokens.Count == 0 || winTokens.Count == 0)
        {
            return;
        }

        // Compute character start offsets for every token in composite and windowText
        var compOffsets = ComputeTokenOffsets(compTokens);
        var winOffsets = ComputeTokenOffsets(winTokens);

        var targetCharStart = anchor.Prefix.Length;
        var targetCharEnd = anchor.Prefix.Length + target.Length;

        var targetStartToken = FindTokenAtOrAfter(compOffsets, compTokens, targetCharStart);
        var targetEndTokenExclusive = FindTokenEndAtOrBefore(compOffsets, compTokens, targetCharEnd);

        if (targetEndTokenExclusive <= targetStartToken)
        {
            return;
        }

        var diff = Differ.Instance.CreateDiffs(
            composite,
            windowText,
            ignoreWhiteSpace: false,
            ignoreCase: false,
            WordDiffEngine.Tokenizer);

        // Map unchanged tokens in [targetStartToken, targetEndTokenExclusive) from composite -> windowText
        var aIdx = 0;
        var bIdx = 0;
        var firstMatchedWinToken = -1;
        var lastMatchedWinToken = -1;
        var matchedPrefixEndWinToken = -1;
        var matchedSuffixStartWinToken = -1;

        foreach (var block in diff.DiffBlocks)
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

        while (aIdx < compTokens.Count && bIdx < winTokens.Count)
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
            var startChar = winOffsets[firstMatchedWinToken];
            var endChar = winOffsets[lastMatchedWinToken] + winTokens[lastMatchedWinToken].Length;
            candidates.Add((windowStart + startChar, windowStart + endChar));
        }

        if (matchedPrefixEndWinToken >= 0 && matchedSuffixStartWinToken > matchedPrefixEndWinToken + 1)
        {
            var bracketStart = winOffsets[matchedPrefixEndWinToken + 1];
            var bracketEnd = winOffsets[matchedSuffixStartWinToken];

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

    private static void CollectStructuralSpanCandidates(string windowText, int windowStart, MarkdownTextAnchor anchor, List<(int Start, int End)> candidates)
    {
        var targetLineCount = Math.Max(1, anchor.Exact.Count(ch => ch == '\n') + 1);

        // Collect line start/end offsets within windowText
        var lineBounds = new List<(int Start, int End)>();
        var lineStart = 0;

        for (var i = 0; i < windowText.Length; i++)
        {
            if(windowText[i] != '\n')
            {
                continue;
            }

            lineBounds.Add((lineStart, i));
            lineStart = i + 1;
        }

        if (lineStart <= windowText.Length)
        {
            lineBounds.Add((lineStart, windowText.Length));
        }

        for (var i = 0; i < lineBounds.Count; i++)
        {
            var endLineIdx = Math.Min(lineBounds.Count - 1, i + targetLineCount - 1);
            var spanStart = lineBounds[i].Start;
            var spanEnd = lineBounds[endLineIdx].End;
            var len = spanEnd - spanStart;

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

    private static double ComputeFuzzyCandidateScore(string doc, int candStart, int candEnd, string candidateSlice, MarkdownTextAnchor anchor)
    {
        var charSimExact = ComputeCharacterSimilarity(anchor.Exact, candidateSlice);
        var wordSimExact = ComputeWordSimilarity(anchor.Exact, candidateSlice);
        var textSim = Math.Max(charSimExact, (charSimExact * 0.65) + (wordSimExact * 0.35));

        if (!string.Equals(anchor.CurrentText, anchor.Exact, StringComparison.Ordinal) && anchor.CurrentText.Length > 0)
        {
            var charSimCurr = ComputeCharacterSimilarity(anchor.CurrentText, candidateSlice);
            textSim = Math.Max(textSim, charSimCurr * 0.95);
        }

        // Guard against completely unrelated strings bracketed by similar headings/whitespace
        if (textSim < 0.45)
        {
            return 0.0;
        }

        var hasPrefix = anchor.Prefix.Length > 0;
        var hasSuffix = anchor.Suffix.Length > 0;

        if (!hasPrefix && !hasSuffix)
        {
            return textSim;
        }

        var docPrefixStart = Math.Max(0, candStart - anchor.Prefix.Length);
        var docPrefix = doc.AsSpan(docPrefixStart, candStart - docPrefixStart);
        var docSuffixLen = Math.Min(anchor.Suffix.Length, doc.Length - candEnd);
        var docSuffix = doc.AsSpan(candEnd, docSuffixLen);

        var prefixScore = hasPrefix ? (double)LongestCommonSuffixLength(docPrefix, anchor.Prefix.AsSpan()) / anchor.Prefix.Length : 0.0;
        var suffixScore = hasSuffix ? (double)LongestCommonPrefixLength(docSuffix, anchor.Suffix.AsSpan()) / anchor.Suffix.Length : 0.0;

        var contextScore = hasPrefix && hasSuffix ? (prefixScore + suffixScore) * 0.5 : (hasPrefix ? prefixScore : suffixScore);

        // Combine text similarity and surrounding context bonus (if context matched cleanly, a reworded sentence easily clears 0.72;
        // if context also shifted slightly, high text similarity alone still carries it).
        var blended = (textSim * 0.78) + (contextScore * 0.22);

        return Math.Max(textSim, blended);
    }

    private static double ComputeCharacterSimilarity(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.Ordinal))
        {
            return 1.0;
        }

        if (a.Length == 0 || b.Length == 0)
        {
            return 0.0;
        }

        var diff = Differ.Instance.CreateCharacterDiffs(a, b, ignoreWhitespace: false, ignoreCase: false);
        var deleted = 0;

        foreach (var block in diff.DiffBlocks)
        {
            deleted += block.DeleteCountA;
        }

        var unchanged = a.Length - deleted;

        return (2.0 * unchanged) / (a.Length + b.Length);
    }

    private static double ComputeWordSimilarity(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.Ordinal))
        {
            return 1.0;
        }

        var diff = Differ.Instance.CreateDiffs(
            a,
            b,
            ignoreWhiteSpace: true,
            ignoreCase: false,
            WordChunker.Instance);

        var totalTokens = diff.PiecesOld.Count + diff.PiecesNew.Count;

        if (totalTokens == 0)
        {
            return 0.0;
        }

        var deleted = 0;

        foreach (var block in diff.DiffBlocks)
        {
            deleted += block.DeleteCountA;
        }

        var unchanged = diff.PiecesOld.Count - deleted;

        return (2.0 * unchanged) / totalTokens;
    }

    private static bool IsHorizontalWhitespace(char ch) => ch is ' ' or '\t';

    private static bool HasNonHorizontalWhitespace(ReadOnlySpan<char> text)
    {
        foreach (var ch in text)
        {
            if (!IsHorizontalWhitespace(ch))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Compares two spans while treating any contiguous run of horizontal
    /// whitespace (<c>' '</c> or <c>'\t'</c>) as equivalent, preserving line
    /// breaks and requiring at least one horizontal whitespace char on both sides
    /// whenever whitespace is present.
    /// </summary>
    public static bool HorizontalWhitespaceEquals(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        if (a.SequenceEqual(b))
        {
            return true;
        }

        if (!HasNonHorizontalWhitespace(a) || !HasNonHorizontalWhitespace(b))
        {
            return false;
        }

        var i = 0;
        var j = 0;

        while (i < a.Length && j < b.Length)
        {
            if (IsHorizontalWhitespace(a[i]) && IsHorizontalWhitespace(b[j]))
            {
                while (i < a.Length && IsHorizontalWhitespace(a[i]))
                {
                    i++;
                }

                while (j < b.Length && IsHorizontalWhitespace(b[j]))
                {
                    j++;
                }
            }
            else if (a[i] == b[j])
            {
                i++;
                j++;
            }
            else
            {
                return false;
            }
        }

        return i == a.Length && j == b.Length;
    }

    /// <summary>
    /// Finds all occurrences of <paramref name="needle"/> in <paramref name="haystack"/>
    /// where contiguous runs of horizontal whitespace (<c>' '</c> or <c>'\t'</c>)
    /// match regardless of length, returning exact <c>(Start, End)</c> offsets in
    /// <paramref name="haystack"/>.
    /// </summary>
    public static List<(int Start, int End)> FindAllHorizontalWhitespaceOccurrences(string haystack, string needle)
    {
        var results = new List<(int Start, int End)>();

        if (string.IsNullOrEmpty(needle) || string.IsNullOrEmpty(haystack) || !HasNonHorizontalWhitespace(needle.AsSpan()))
        {
            return results;
        }

        var needleSb = new StringBuilder(needle.Length);
        var inSpace = false;

        foreach (var ch in needle)
        {
            if (IsHorizontalWhitespace(ch))
            {
                if (!inSpace)
                {
                    needleSb.Append(' ');
                    inSpace = true;
                }
            }
            else
            {
                needleSb.Append(ch);
                inSpace = false;
            }
        }

        var collapsedNeedle = needleSb.ToString();
        var haySb = new StringBuilder(haystack.Length);
        var origStart = new List<int>(haystack.Length);
        var origEnd = new List<int>(haystack.Length);

        var k = 0;

        while (k < haystack.Length)
        {
            if (IsHorizontalWhitespace(haystack[k]))
            {
                var runStart = k;
                k++;

                while (k < haystack.Length && IsHorizontalWhitespace(haystack[k]))
                {
                    k++;
                }

                haySb.Append(' ');
                origStart.Add(runStart);
                origEnd.Add(k);
            }
            else
            {
                haySb.Append(haystack[k]);
                origStart.Add(k);
                origEnd.Add(k + 1);
                k++;
            }
        }

        var collapsedHaystack = haySb.ToString();

        if (collapsedHaystack.Length < collapsedNeedle.Length)
        {
            return results;
        }

        var searchFrom = 0;

        while (searchFrom <= collapsedHaystack.Length - collapsedNeedle.Length)
        {
            var idx = collapsedHaystack.IndexOf(collapsedNeedle, searchFrom, StringComparison.Ordinal);

            if (idx < 0)
            {
                break;
            }

            results.Add((origStart[idx], origEnd[idx + collapsedNeedle.Length - 1]));
            searchFrom = idx + 1;
        }

        return results;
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
        var spans = new List<(int Start, int End)>(matchOffsets.Count);

        foreach (var offset in matchOffsets)
        {
            spans.Add((offset, offset + matchLength));
        }

        return SelectBestOccurrence(doc, spans, expectedPrefix, expectedSuffix, expectedStartOffset, expectedStartLine).Start;
    }

    private static (int Start, int End) SelectBestOccurrence(
        string doc,
        List<(int Start, int End)> matchSpans,
        string expectedPrefix,
        string expectedSuffix,
        int expectedStartOffset,
        int? expectedStartLine)
    {
        var bestSpan = matchSpans[0];
        var bestScore = double.NegativeInfinity;
        var docScale = Math.Max(1, doc.Length);

        foreach (var candidate in matchSpans)
        {
            var candidateStart = candidate.Start;
            var candidateEnd = candidate.End;

            var prefixOverlap = 0.0;

            if (expectedPrefix.Length > 0)
            {
                var sliceStart = Math.Max(0, candidateStart - expectedPrefix.Length);
                var actualPrefix = doc.AsSpan(sliceStart, candidateStart - sliceStart);
                var lcs = LongestCommonSuffixLength(actualPrefix, expectedPrefix.AsSpan());
                prefixOverlap = (double)lcs / expectedPrefix.Length;
            }

            var suffixOverlap = 0.0;

            if (expectedSuffix.Length > 0)
            {
                var sliceLen = Math.Min(expectedSuffix.Length, doc.Length - candidateEnd);
                var actualSuffix = doc.AsSpan(candidateEnd, sliceLen);
                var lcp = LongestCommonPrefixLength(actualSuffix, expectedSuffix.AsSpan());
                suffixOverlap = (double)lcp / expectedSuffix.Length;
            }

            var delta = Math.Abs(candidateStart - expectedStartOffset);
            var distanceScore = 1.0 / (1.0 + ((double)delta / Math.Min(docScale, 1024)));

            if (expectedStartLine.HasValue && expectedStartLine.Value > 0)
            {
                var (candLine, _) = ComputeLineSpan(doc, candidateStart, candidateEnd);

                if (candLine == expectedStartLine.Value)
                {
                    distanceScore = Math.Min(1.0, distanceScore + 0.25);
                }
            }

            // Canonical weights from docs/01-storage-and-anchoring.md:
            // prefix LCSuffix (0.45) + suffix LCPrefix (0.45) + inverse distance decay (0.10)
            var score = (0.45 * prefixOverlap) + (0.45 * suffixOverlap) + (0.10 * distanceScore);

            if (score > bestScore
                || (Math.Abs(score - bestScore) < 1e-9 && delta < Math.Abs(bestSpan.Start - expectedStartOffset)))
            {
                bestScore = score;
                bestSpan = candidate;
            }
        }

        return bestSpan;
    }

    private static List<int> FindAllOrdinalOccurrences(string haystack, string needle)
    {
        var results = new List<int>();

        if (needle.Length == 0 || haystack.Length < needle.Length)
        {
            return results;
        }

        var searchFrom = 0;

        while (searchFrom <= haystack.Length - needle.Length)
        {
            var idx = haystack.IndexOf(needle, searchFrom, StringComparison.Ordinal);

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
        var len = Math.Min(a.Length, b.Length);
        var matched = 0;

        while (matched < len && a[a.Length - 1 - matched] == b[b.Length - 1 - matched])
        {
            matched++;
        }

        return matched;
    }

    private static int LongestCommonPrefixLength(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        var len = Math.Min(a.Length, b.Length);
        var matched = 0;

        while (matched < len && a[matched] == b[matched])
        {
            matched++;
        }

        return matched;
    }

    private static string GetTailProbe(string text, int maxLen) => text.Length <= maxLen ? text : text[^maxLen..];

    private static string GetHeadProbe(string text, int maxLen) => text.Length <= maxLen ? text : text[..maxLen];

    private static int FindNaturalEndNear(string text, int start, string referenceExact)
    {
        var maxEnd = Math.Min(text.Length, start + Math.Max(referenceExact.Length * 2, referenceExact.Length + 80));
        var singleLine = !referenceExact.Contains('\n', StringComparison.Ordinal);
        var terminalPunct = referenceExact.Length > 0 ? referenceExact[^1] : '\0';

        for (var i = start; i < maxEnd; i++)
        {
            var ch = text[i];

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
        var minStart = Math.Max(0, end - Math.Max(referenceExact.Length * 2, referenceExact.Length + 80));
        var singleLine = !referenceExact.Contains('\n', StringComparison.Ordinal);

        for (var i = end - 1; i >= minStart; i--)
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
        var leadingWs = referenceExact.Length > 0 && char.IsWhiteSpace(referenceExact[0]);
        var trailingWs = referenceExact.Length > 0 && char.IsWhiteSpace(referenceExact[^1]);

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

    private static int[] ComputeTokenOffsets(IReadOnlyList<string> tokens)
    {
        var offsets = new int[tokens.Count];
        var running = 0;

        for (var i = 0; i < tokens.Count; i++)
        {
            offsets[i] = running;
            running += tokens[i].Length;
        }

        return offsets;
    }

    private static int FindTokenAtOrAfter(int[] offsets, IReadOnlyList<string> tokens, int charPos)
    {
        for (var i = 0; i < tokens.Count; i++)
        {
            if (offsets[i] + tokens[i].Length > charPos)
            {
                return i;
            }
        }

        return tokens.Count;
    }

    private static int FindTokenEndAtOrBefore(int[] offsets, IReadOnlyList<string> tokens, int charEnd)
    {
        for (var i = tokens.Count - 1; i >= 0; i--)
        {
            if (offsets[i] < charEnd)
            {
                return i + 1;
            }
        }

        return 0;
    }
}
