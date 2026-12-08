namespace Airhand.WinUI;

internal static class SessionInputGeneration
{
    // Odd epochs are the existing route-update lock. Invalidating a batch for a
    // display/decoder change must preserve parity and never leave polling locked.
    internal static void Invalidate(ref int epoch) => Interlocked.Add(ref epoch, 2);
}
