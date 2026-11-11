using System.Globalization;
using Parley.Core.Models;

namespace Parley.Cli;

internal static class CliTextFormatter
{
    public static void WriteBatch(ReviewBatchManifest manifest, TextWriter writer)
    {
        int total = manifest.Items.Count;
        string itemNoun = total == 1 ? "item" : "items";
        writer.WriteLine($"BATCH {manifest.BatchId} ({total} {itemNoun}, vault: {manifest.VaultRoot})");

        for (int i = 0; i < total; i++)
        {
            writer.WriteLine();
            ReviewBatchItem item = manifest.Items[i];
            CommentThread thread = item.Thread;
            writer.WriteLine($"=== [{i + 1}/{total}] Thread {thread.Id} ===");
            WriteThreadDetails(
                writer,
                item.FilePath,
                thread,
                item.SurroundingContext,
                item.ContextStartLine,
                item.ContextEndLine,
                item.AnnotatedImagePath,
                item.CroppedImagePath);
        }
    }

    public static void WriteThreadList(IReadOnlyList<ThreadSummaryDto> items, TextWriter writer)
    {
        if (items.Count == 0)
        {
            writer.WriteLine("No threads found.");
            return;
        }

        for (int i = 0; i < items.Count; i++)
        {
            ThreadSummaryDto dto = items[i];
            CommentThread thread = dto.Thread;
            string lineInfo = thread.Anchor is MarkdownTextAnchor md ? $":{md.StartLine}" : string.Empty;
            string status = FormatThreadStatus(thread.Status);
            string pending = FormatPendingState(thread.PendingState);
            string anchorSummary = FormatAnchorShort(thread.Anchor);
            string preview = thread.Messages.Count > 0
                ? TruncateOneLine(thread.Messages[^1].Body, 80)
                : string.Empty;

            writer.WriteLine($"{thread.Id}  {dto.FilePath}{lineInfo}  [{status}/{pending}]  {anchorSummary}  \"{preview}\"");
        }
    }

    public static void WriteThreadSummary(ThreadSummaryDto summary, TextWriter writer)
    {
        writer.WriteLine($"=== Thread {summary.Thread.Id} ===");
        WriteThreadDetails(
            writer,
            summary.FilePath,
            summary.Thread,
            surroundingContext: summary.SurroundingContext,
            contextStartLine: summary.ContextStartLine,
            contextEndLine: summary.ContextEndLine,
            annotatedImagePath: null,
            croppedImagePath: null);
    }

    private static void WriteThreadDetails(
        TextWriter writer,
        string filePath,
        CommentThread thread,
        string? surroundingContext,
        int? contextStartLine,
        int? contextEndLine,
        string? annotatedImagePath,
        string? croppedImagePath)
    {
        string status = FormatThreadStatus(thread.Status);
        switch (thread.Anchor)
        {
            case MarkdownTextAnchor md:
            {
                string anchorStatus = FormatAnchorStatus(md.Status);
                writer.WriteLine($"File: {filePath} (line {md.StartLine}, status: {status}, anchor: markdown_text [{anchorStatus}])");
                writer.WriteLine("Anchored Quote:");
                writer.WriteLine($"  \"{md.CurrentText}\"");

                if (!string.IsNullOrEmpty(surroundingContext))
                {
                    int startLine = contextStartLine ?? Math.Max(1, md.StartLine);
                    string[] rawLines = surroundingContext.Replace("\r\n", "\n").Split('\n');
                    int endLine = contextEndLine ?? (startLine + rawLines.Length - 1);
                    writer.WriteLine($"Surrounding Context (lines {startLine}-{endLine}):");

                    bool alreadyFormatted = rawLines.Length > 0 &&
                        (rawLines[0].Contains(" | ", StringComparison.Ordinal) || rawLines[0].StartsWith(">>", StringComparison.Ordinal));

                    for (int idx = 0; idx < rawLines.Length; idx++)
                    {
                        if (alreadyFormatted)
                        {
                            writer.WriteLine(rawLines[idx]);
                        }
                        else
                        {
                            int lineNo = startLine + idx;
                            string marker = (lineNo >= md.StartLine && lineNo <= md.EndLine) ? ">>" : "  ";
                            writer.WriteLine($"{marker} {lineNo,3} | {rawLines[idx]}");
                        }
                    }
                }

                break;
            }

            case ImageRegionAnchor img:
            {
                string coords = string.Create(
                    CultureInfo.InvariantCulture,
                    $"x={img.X:F3}, y={img.Y:F3}, w={img.W:F3}, h={img.H:F3}");
                writer.WriteLine($"File: {filePath} (status: {status}, anchor: image_region [{coords}])");

                if (!string.IsNullOrWhiteSpace(annotatedImagePath) || !string.IsNullOrWhiteSpace(croppedImagePath))
                {
                    writer.WriteLine("Vision Preview Files (read-only temp):");
                    if (!string.IsNullOrWhiteSpace(annotatedImagePath))
                    {
                        writer.WriteLine($"  Annotated Full: {annotatedImagePath}");
                    }

                    if (!string.IsNullOrWhiteSpace(croppedImagePath))
                    {
                        writer.WriteLine($"  2x Region Crop: {croppedImagePath}");
                    }
                }

                break;
            }

            case ExcalidrawElementsAnchor ex:
            {
                string anchorStatus = FormatAnchorStatus(ex.Status);
                string joinedIds = string.Join(", ", ex.ElementIds);
                writer.WriteLine($"File: {filePath} (status: {status}, anchor: excalidraw_elements [{anchorStatus}: {joinedIds}])");
                if (!string.IsNullOrWhiteSpace(ex.TextPreview))
                {
                    writer.WriteLine($"Element Text: \"{ex.TextPreview}\"");
                }

                break;
            }

            default:
            {
                string anchorStatus = FormatAnchorStatus(thread.Anchor.Status);
                writer.WriteLine($"File: {filePath} (status: {status}, anchor: file [{anchorStatus}])");
                break;
            }
        }

        if (thread.Suggestion is { } sug)
        {
            string sugStatus = sug.Status switch
            {
                SuggestionStatus.Pending => "pending",
                SuggestionStatus.Accepted => "accepted",
                SuggestionStatus.Rejected => "rejected",
                _ => "unknown"
            };
            writer.WriteLine($"Suggestion {sug.Id} [{sugStatus}]:");
            writer.WriteLine($"  - \"{sug.OldText}\"");
            writer.WriteLine($"  + \"{sug.ReplacementText}\"");
        }

        writer.WriteLine("Messages:");
        for (int m = 0; m < thread.Messages.Count; m++)
        {
            ThreadMessage msg = thread.Messages[m];
            string roleLabel = string.IsNullOrWhiteSpace(msg.AuthorName)
                ? (msg.Role == AuthorRole.Agent ? "agent" : "user")
                : msg.AuthorName;
            string timeStr = msg.CreatedAt.UtcDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            writer.WriteLine($"  [{roleLabel} @ {timeStr}]: {msg.Body}");
        }
    }

    private static string FormatThreadStatus(ThreadStatus status) => status switch
    {
        ThreadStatus.Open => "open",
        ThreadStatus.Resolved => "resolved",
        _ => "open"
    };

    private static string FormatPendingState(PendingState state) => state switch
    {
        PendingState.Draft => "draft",
        PendingState.PendingAgent => "pending_agent",
        PendingState.Idle => "idle",
        _ => "idle"
    };

    private static string FormatAnchorStatus(AnchorStatus status) => status switch
    {
        AnchorStatus.Attached => "attached",
        AnchorStatus.Drifted => "drifted",
        AnchorStatus.Orphaned => "orphaned",
        _ => "attached"
    };

    private static string FormatAnchorShort(ThreadAnchor anchor) => anchor switch
    {
        MarkdownTextAnchor md => $"markdown_text[{FormatAnchorStatus(md.Status)}]",
        ExcalidrawElementsAnchor ex => $"excalidraw_elements[{FormatAnchorStatus(ex.Status)}]",
        ImageRegionAnchor img => $"image_region[{FormatAnchorStatus(img.Status)}]",
        _ => $"file[{FormatAnchorStatus(anchor.Status)}]"
    };

    private static string TruncateOneLine(string text, int maxLen)
    {
        string single = text.Replace("\r\n", " ").Replace('\n', ' ').Trim();
        return single.Length <= maxLen ? single : string.Concat(single.AsSpan(0, maxLen - 3), "...");
    }
}
