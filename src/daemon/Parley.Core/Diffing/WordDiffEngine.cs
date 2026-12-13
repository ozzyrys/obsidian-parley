using System.Text;
using DiffPlex;
using DiffPlex.Model;
using Parley.Core.Models;

namespace Parley.Core.Diffing;

public static class WordDiffEngine
{
    private sealed class WordWhitespacePunctuationChunker : IChunker
    {
        public IReadOnlyList<string> Chunk(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return [];
            }

            var tokens = new List<string>(Math.Max(4, text.Length / 4));
            var i = 0;
            var len = text.Length;

            while (i < len)
            {
                var ch = text[i];

                if (IsWordChar(ch))
                {
                    var start = i;
                    i++;

                    while (i < len && IsWordChar(text[i]))
                    {
                        i++;
                    }

                    tokens.Add(text.Substring(start, i - start));
                }
                else if (char.IsWhiteSpace(ch))
                {
                    if (ch == '\r' || ch == '\n')
                    {
                        if (ch == '\r' && i + 1 < len && text[i + 1] == '\n')
                        {
                            tokens.Add("\r\n");
                            i += 2;
                        }
                        else
                        {
                            tokens.Add(ch == '\r' ? "\r" : "\n");
                            i++;
                        }
                    }
                    else
                    {
                        var start = i;
                        i++;

                        while (i < len && char.IsWhiteSpace(text[i]) && text[i] != '\r' && text[i] != '\n')
                        {
                            i++;
                        }

                        tokens.Add(text.Substring(start, i - start));
                    }
                }
                else
                {
                    // Surrogate pair or single punctuation/symbol character
                    if (char.IsHighSurrogate(ch) && i + 1 < len && char.IsLowSurrogate(text[i + 1]))
                    {
                        tokens.Add(text.Substring(i, 2));
                        i += 2;
                    }
                    else
                    {
                        tokens.Add(text.Substring(i, 1));
                        i++;
                    }
                }
            }

            return tokens;
        }

        private static bool IsWordChar(char ch) => char.IsLetterOrDigit(ch) || ch == '_';
    }

    internal static readonly IChunker Tokenizer = new WordWhitespacePunctuationChunker();

    public static IReadOnlyList<DiffSpan> ComputeDiff(string oldText, string replacementText)
    {
        ArgumentNullException.ThrowIfNull(oldText);
        ArgumentNullException.ThrowIfNull(replacementText);

        if (oldText.Length == 0 && replacementText.Length == 0)
        {
            return [];
        }

        if (string.Equals(oldText, replacementText, StringComparison.Ordinal))
        {
            return [new() { Kind = DiffSpanKind.Equal, Text = oldText }];
        }

        if (oldText.Length == 0)
        {
            return [new() { Kind = DiffSpanKind.Insert, Text = replacementText }];
        }

        if (replacementText.Length == 0)
        {
            return [new() { Kind = DiffSpanKind.Delete, Text = oldText }];
        }

        var diff = Differ.Instance.CreateDiffs(
            oldText,
            replacementText,
            ignoreWhiteSpace: false,
            ignoreCase: false,
            Tokenizer);

        IReadOnlyList<string> oldPieces = diff.PiecesOld;
        IReadOnlyList<string> newPieces = diff.PiecesNew;
        IList<DiffBlock> blocks = diff.DiffBlocks;

        var spans = new List<DiffSpan>(blocks.Count * 3 + 1);
        var buffer = new StringBuilder();
        DiffSpanKind? currentKind = null;

        var oldIndex = 0;

        foreach(var block in blocks)
        {
            while (oldIndex < block.DeleteStartA)
            {
                AppendToken(DiffSpanKind.Equal, oldPieces[oldIndex]);
                oldIndex++;
            }

            for (var d = 0; d < block.DeleteCountA; d++)
            {
                AppendToken(DiffSpanKind.Delete, oldPieces[block.DeleteStartA + d]);
            }

            oldIndex = block.DeleteStartA + block.DeleteCountA;

            for (var ins = 0; ins < block.InsertCountB; ins++)
            {
                AppendToken(DiffSpanKind.Insert, newPieces[block.InsertStartB + ins]);
            }
        }

        while (oldIndex < oldPieces.Count)
        {
            AppendToken(DiffSpanKind.Equal, oldPieces[oldIndex]);
            oldIndex++;
        }

        if (currentKind.HasValue && buffer.Length > 0)
        {
            spans.Add(new() { Kind = currentKind.Value, Text = buffer.ToString() });
        }

        return spans;

        void AppendToken(DiffSpanKind kind, string token)
        {
            if (token.Length == 0)
            {
                return;
            }

            if (currentKind == kind)
            {
                buffer.Append(token);

                return;
            }

            if (currentKind.HasValue && buffer.Length > 0)
            {
                spans.Add(new() { Kind = currentKind.Value, Text = buffer.ToString() });
                buffer.Clear();
            }

            currentKind = kind;
            buffer.Append(token);
        }
    }
}
