namespace Parley.Pty;

/// <summary>Bracketed-paste helpers shared by the Windows and Unix PTY sessions.</summary>
public static class BracketedPaste
{
    public const string PasteStart = "\u001b[200~";
    public const string PasteEnd = "\u001b[201~";
    private static readonly byte[] EnterKey = [0x0D];

    /// <summary>Strips literal bracketed-paste markers from untrusted text to prevent paste breakout.</summary>
    public static string Sanitize(string text) =>
        text.Replace(PasteStart, string.Empty).Replace(PasteEnd, string.Empty);

    public static byte[] Wrap(string sanitizedText) =>
        System.Text.Encoding.UTF8.GetBytes($"{PasteStart}{sanitizedText}{PasteEnd}");

    public static async ValueTask InjectAsync(IPtySession session, string promptText, bool autoSubmit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(promptText);
        await session.WriteInputAsync(Wrap(Sanitize(promptText)), cancellationToken).ConfigureAwait(false);
        await Task.Delay(40, cancellationToken).ConfigureAwait(false);
        if (autoSubmit)
        {
            await session.WriteInputAsync(EnterKey, cancellationToken).ConfigureAwait(false);
        }
    }
}
