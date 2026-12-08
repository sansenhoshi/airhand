namespace Airhand.WinUI;

internal static class TerminalPastePolicy
{
    internal static bool QuickPasteOnContext(bool optedIn, bool hasSelection) => optedIn && !hasSelection;

    // Waiting for the user's answer may outlive the terminal that requested the paste.
    internal static async Task<bool> CanSendAsync(string text, Func<Task<bool>> confirmMultiline, Func<bool> sameTarget)
    {
        if (!sameTarget() || text.Length == 0) return false;
        if (text.IndexOfAny(['\r', '\n', '\u0085', '\u2028', '\u2029']) >= 0 && !await confirmMultiline()) return false;
        return sameTarget();
    }
}
