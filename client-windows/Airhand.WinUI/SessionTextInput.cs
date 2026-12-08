using System.Text;

namespace Airhand.WinUI;

internal static class SessionTextInput
{
    // Matches Tauri sendText: CRLF -> LF -> CR; chunks contain Unicode scalar
    // values, never half a UTF-16 surrogate pair.
    internal static IEnumerable<string> Chunks(string value)
    {
        string text = value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\n', '\r');
        var chunk = new StringBuilder(); int count = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            chunk.Append(rune.ToString());
            if (++count != 512) continue;
            yield return chunk.ToString(); chunk.Clear(); count = 0;
        }
        if (chunk.Length > 0) yield return chunk.ToString();
    }
    internal static object[] Combo(params string[] keys) =>
        new object[] { new { type = "releaseAll" } }
            .Concat(keys.Select(key => (object)new { type = "key", code = key, down = true }))
            .Concat(keys.Reverse().Select(key => (object)new { type = "key", code = key, down = false }))
            .Append(new { type = "releaseAll" }).ToArray();
}
