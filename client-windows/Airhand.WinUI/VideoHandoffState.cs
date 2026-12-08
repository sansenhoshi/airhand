namespace Airhand.WinUI;

// One displayed resource and, at most, one candidate. UI owns transitions;
// compressed-frame callbacks may read Target without touching XAML.
internal sealed class VideoHandoffState<T>(T initial) where T : class
{
    private T displayed = initial, target = initial;
    internal T Displayed => Volatile.Read(ref displayed);
    internal T Target => Volatile.Read(ref target);
    internal bool HasCandidate => !ReferenceEquals(Displayed, Target);
    internal void Prepare(T candidate)
    {
        if (HasCandidate) throw new InvalidOperationException("Retire the superseded candidate before preparing another.");
        if (ReferenceEquals(candidate, Displayed)) throw new InvalidOperationException("A handoff needs an independent container.");
        Volatile.Write(ref target, candidate);
    }
    internal T? Commit(T expected)
    {
        if (!ReferenceEquals(expected, Target) || !HasCandidate) return null;
        T old = Displayed; Volatile.Write(ref displayed, expected); return old;
    }
    internal T? Abort()
    {
        if (!HasCandidate) return null;
        T old = Target; Volatile.Write(ref target, Displayed); return old;
    }
    internal T[] Owned => HasCandidate ? [Displayed, Target] : [Target];
}
