namespace Airhand.WinUI;

// Mirrors client/src/lib/codec.ts. HEVC is a display/legacy alias; h265 is
// the existing Rust/protocol identifier, never hevc or a new wire format.
internal static class CodecPolicy
{
    internal static readonly string[] Priority = ["av1", "h265", "h264"];
    internal static string Canonical(string? codec) => codec?.Trim().ToLowerInvariant() switch { "hevc" => "h265", null or "" => "h264", var value => value };
    internal static string Label(string codec) => Canonical(codec) switch { "h264" => "H.264", "h265" => "H.265 / HEVC", "av1" => "AV1", var value => value };
    internal static bool Known(string codec) => Priority.Contains(Canonical(codec));
    internal static bool Usable(string codec, IEnumerable<string> local, IEnumerable<string>? peer = null)
    {
        codec = Canonical(codec);
        return codec == "h264" || Known(codec) && local.Select(Canonical).Contains(codec) && (peer is null || peer.Select(Canonical).Contains(codec));
    }
    internal static string Best(IEnumerable<string> local, IEnumerable<string>? peer = null) => Priority.FirstOrDefault(c => Usable(c, local, peer)) ?? "h264";
    internal static string Fit(string requested, IEnumerable<string> local, IEnumerable<string> peer) => Usable(requested, local, peer) ? Canonical(requested) : Best(local, peer);
    internal static ConnectionQuality ForConnection(ConnectionQuality? quality, IEnumerable<string> local, bool preserveCodec)
    {
        bool saved = quality is not null; quality ??= ConnectionQuality.Presets[1];
        return quality with { Codec = preserveCodec && saved && Usable(quality.Codec, local) ? Canonical(quality.Codec) : Best(local) };
    }
}
