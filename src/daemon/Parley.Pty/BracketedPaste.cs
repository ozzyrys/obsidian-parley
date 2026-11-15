namespace Parley.Pty;

/// <summary>Bracketed-paste helpers shared by the Windows and Unix PTY sessions.</summary>
public static class BracketedPaste
{
    private const string PasteStart = "\u001b[200~";
    private const string PasteEnd = "\u001b[201~";
    private static readonly byte[] EnterKey = [0x0D];

    public static async ValueTask InjectAsync(IPtySession session, string promptText, bool autoSubmit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(promptText);
        var sanitizedText = promptText.Replace(PasteStart, string.Empty).Replace(PasteEnd, string.Empty);
        var wrapped = System.Text.Encoding.UTF8.GetBytes($"{PasteStart}{sanitizedText}{PasteEnd}");

        await session.WriteInputAsync(wrapped, cancellationToken).ConfigureAwait(false);
        await Task.Delay(40, cancellationToken).ConfigureAwait(false);

        if (autoSubmit)
        {
            await session.WriteInputAsync(EnterKey, cancellationToken).ConfigureAwait(false);
        }
    }
}
