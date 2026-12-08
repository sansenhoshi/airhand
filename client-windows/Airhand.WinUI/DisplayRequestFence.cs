namespace Airhand.WinUI;

// The existing protocol has no request nonce. Keep only one display command
// awaiting acknowledgement; newer UI selections wait/cancel their preparation.
// Cancelling a local waiter must not abandon the already sent remote command.
internal sealed class DisplayRequestFence
{
    internal sealed class Ticket(int display)
    {
        internal int Display { get; } = display;
        internal readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private Ticket? pending;
    internal bool CanReuseCurrent { get; private set; } = true;
    internal Task WaitAsync(CancellationToken token) => pending?.Done.Task.WaitAsync(token) ?? Task.CompletedTask;
    internal Ticket Begin(int display)
    {
        if (pending is not null) throw new InvalidOperationException("A display command is still awaiting confirmation.");
        return pending = new(display);
    }
    internal void Observe(int? display)
    {
        if (display.HasValue) CanReuseCurrent = true;
        if (pending is not { } active || active.Display != display) return;
        pending = null; active.Done.TrySetResult();
    }
    internal void Fail(Ticket ticket)
    {
        if (!ReferenceEquals(pending, ticket)) return;
        pending = null;
        CanReuseCurrent = false;
        ticket.Done.TrySetException(new TimeoutException("Previous display command was not confirmed; input remains paused."));
        _ = ticket.Done.Task.Exception;
    }
    internal void Reset() { var old = pending; pending = null; CanReuseCurrent = false; old?.Done.TrySetCanceled(); }
}
