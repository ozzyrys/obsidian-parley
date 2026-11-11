using System.Text;
using DiffPlex;
using DiffPlex.Model;
using Parley.Core.Models;

namespace Parley.Core.Diffing;

public static class WordDiffEngine
{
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
            return [new DiffSpan { Kind = DiffSpanKind.Equal, Text = oldText }];
        }

        if (oldText.Length == 0)
        {
            return [new DiffSpan { Kind = DiffSpanKind.Insert, Text = replacementText }];
        }

        if (replacementText.Length == 0)
        {
            return [new DiffSpan { Kind = DiffSpanKind.Delete, Text = oldText }];
        }

        DiffResult diff = Differ.Instance.CreateDiffs(
            oldText,
            replacementText,
            ignoreWhiteSpace: false,
            ignoreCase: false,
            Tokenizer);

        string[] oldPieces = diff.PiecesOld;
        string[] newPieces = diff.PiecesNew;
        IList<DiffBlock> blocks = diff.DiffBlocks;

        var spans = new List<DiffSpan>(blocks.Count * 3 + 1);
        var buffer = new StringBuilder();
        DiffSpanKind? currentKind = null;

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
                spans.Add(new DiffSpan { Kind = currentKind.Value, Text = buffer.ToString() });
                buffer.Clear();
            }

            currentKind = kind;
            buffer.Append(token);
        }

        int oldIndex = 0;

        for (int b = 0; b < blocks.Count; b++)
        {
            DiffBlock block = blocks[b];

            while (oldIndex < block.DeleteStartA)
            {
                AppendToken(DiffSpanKind.Equal, oldPieces[oldIndex]);
                oldIndex++;
            }

            for (int d = 0; d < block.DeleteCountA; d++)
            {
                AppendToken(DiffSpanKind.Delete, oldPieces[block.DeleteStartA + d]);
            }

            oldIndex = block.DeleteStartA + block.DeleteCountA;

            for (int ins = 0; ins < block.InsertCountB; ins++)
            {
                AppendToken(DiffSpanKind.Insert, newPieces[block.InsertStartB + ins]);
            }
        }

        while (oldIndex < oldPieces.Length)
        {
            AppendToken(DiffSpanKind.Equal, oldPieces[oldIndex]);
            oldIndex++;
        }

        if (currentKind.HasValue && buffer.Length > 0)
        {
            spans.Add(new DiffSpan { Kind = currentKind.Value, Text = buffer.ToString() });
        }

        return spans;
    }

    private sealed class WordWhitespacePunctuationChunker : IChunker
    {
        public string[] Chunk(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return [];
            }

            var tokens = new List<string>(Math.Max(4, text.Length / 4));
            int i = 0;
            int len = text.Length;

            while (i < len)
            {
                char ch = text[i];

                if (IsWordChar(ch))
                {
                    int start = i;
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
                        int start = i;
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

            return tokens.ToArray();
        }

        private static bool IsWordChar(char ch) => char.IsLetterOrDigit(ch) || ch == '_';
    }
}
