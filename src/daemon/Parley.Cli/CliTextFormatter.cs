using System.Globalization;
using Parley.Core.Models;

namespace Parley.Cli;

internal static class CliTextFormatter
{
    public static void WriteBatch(ReviewBatchManifest manifest, TextWriter writer)
    {
        var total = manifest.Items.Count;
        var itemNoun = total == 1 ? "item" : "items";
        writer.WriteLine($"BATCH {manifest.BatchId} ({total} {itemNoun}, vault: {manifest.VaultRoot})");

        for (var i = 0; i < total; i++)
        {
            writer.WriteLine();
            var item = manifest.Items[i];
            var thread = item.Thread;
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

        for (var i = 0; i < items.Count; i++)
        {
            var dto = items[i];
            var thread = dto.Thread;
            var lineInfo = thread.Anchor is MarkdownTextAnchor md ? $":{md.StartLine}" : string.Empty;
            var status = FormatThreadStatus(thread.Status);
            var pending = FormatPendingState(thread.PendingState);
            var anchorSummary = FormatAnchorShort(thread.Anchor);
            var preview = thread.Messages.Count > 0 ? TruncateOneLine(thread.Messages[^1].Body, 80) : string.Empty;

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

    private static void WriteThreadDetails(TextWriter writer, string filePath, CommentThread thread, string? surroundingContext, int? contextStartLine, int? contextEndLine, string? annotatedImagePath, string? croppedImagePath)
    {
        var status = FormatThreadStatus(thread.Status);

        switch (thread.Anchor)
        {
            case MarkdownTextAnchor md:
            {
                var anchorStatus = FormatAnchorStatus(md.Status);
                writer.WriteLine($"File: {filePath} (line {md.StartLine}, status: {status}, anchor: markdown_text [{anchorStatus}])");
                writer.WriteLine("Anchored Quote:");
                writer.WriteLine($"  \"{md.CurrentText}\"");

                if (!string.IsNullOrEmpty(surroundingContext))
                {
                    var startLine = contextStartLine ?? Math.Max(1, md.StartLine);
                    var rawLines = surroundingContext.Replace("\r\n", "\n").Split('\n');
                    var endLine = contextEndLine ?? (startLine + rawLines.Length - 1);
                    writer.WriteLine($"Surrounding Context (lines {startLine}-{endLine}):");

                    var alreadyFormatted = rawLines.Length > 0 &&
                                           (rawLines[0].Contains(" | ", StringComparison.Ordinal) || rawLines[0].StartsWith(">>", StringComparison.Ordinal));

                    for (var idx = 0; idx < rawLines.Length; idx++)
                    {
                        if (alreadyFormatted)
                        {
                            writer.WriteLine(rawLines[idx]);
                        }
                        else
                        {
                            var lineNo = startLine + idx;
                            var marker = (lineNo >= md.StartLine && lineNo <= md.EndLine) ? ">>" : "  ";
                            writer.WriteLine($"{marker} {lineNo,3} | {rawLines[idx]}");
                        }
                    }
                }

                break;
            }

            case ImageRegionAnchor img:
            {
                var coords = string.Create(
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
                var anchorStatus = FormatAnchorStatus(ex.Status);
                var joinedIds = string.Join(", ", ex.ElementIds);
                writer.WriteLine($"File: {filePath} (status: {status}, anchor: excalidraw_elements [{anchorStatus}: {joinedIds}])");
                if (!string.IsNullOrWhiteSpace(ex.TextPreview))
                {
                    writer.WriteLine($"Element Text: \"{ex.TextPreview}\"");
                }

                break;
            }

            default:
            {
                var anchorStatus = FormatAnchorStatus(thread.Anchor.Status);
                writer.WriteLine($"File: {filePath} (status: {status}, anchor: file [{anchorStatus}])");
                break;
            }
        }

        if (thread.Suggestion is { } sug)
        {
            var sugStatus = sug.Status switch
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

        for (var m = 0; m < thread.Messages.Count; m++)
        {
            var msg = thread.Messages[m];
            var roleLabel = string.IsNullOrWhiteSpace(msg.AuthorName) ? (msg.Role == AuthorRole.Agent ? "agent" : "user") : msg.AuthorName;
            var timeStr = msg.CreatedAt.UtcDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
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
        var single = text.Replace("\r\n", " ").Replace('\n', ' ').Trim();

        return single.Length <= maxLen ? single : string.Concat(single.AsSpan(0, maxLen - 3), "...");
    }
}
