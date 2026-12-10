namespace Airhand.WinUI;

// One short observation window per explicit toggle, never a continuous capture.
internal sealed class CursorPolicyTrace(ulong route, uint stream, long startedMs)
{
    private static long nextId;
    private static readonly int[] SampleAtMs = [250, 1000, 3000, 6000];
    private int nextDeadline;
    private long packets, keys, fenced;
    internal long Id { get; } = Interlocked.Increment(ref nextId);
    internal ulong Route { get; } = route;
    internal uint Stream { get; } = stream;
    internal long StartedMs { get; } = startedMs;
    internal bool Matches(ulong currentRoute, uint currentStream) => currentRoute == Route && currentStream == Stream;

    internal void NotePacket(ulong packetRoute, uint packetStream, bool key, bool blocked)
    {
        if (!Matches(packetRoute, packetStream)) return;
        Interlocked.Increment(ref packets);
        if (key) Interlocked.Increment(ref keys);
        if (blocked) Interlocked.Increment(ref fenced);
    }
    internal void NoteBatch(ulong packetRoute, uint packetStream, uint batchPackets, uint batchKeys, uint batchBlocked)
    {
        if (!Matches(packetRoute, packetStream) || batchPackets == 0) return;
        Interlocked.Add(ref packets, batchPackets);
        if (batchKeys != 0) Interlocked.Add(ref keys, batchKeys);
        if (batchBlocked != 0) Interlocked.Add(ref fenced, batchBlocked);
    }
    internal (long Packets, long Keys, long Fenced) Counts()
    {
        long k = Interlocked.Read(ref keys), f = Interlocked.Read(ref fenced);
        return (Interlocked.Read(ref packets), k, f);
    }
    // A delayed UI dispatcher does not backfill overdue observations.
    internal int? NextDelayMs(long elapsed)
    {
        while (nextDeadline < SampleAtMs.Length && SampleAtMs[nextDeadline] <= elapsed) ++nextDeadline;
        return nextDeadline < SampleAtMs.Length ? (int)(SampleAtMs[nextDeadline++] - elapsed) : null;
    }
}
