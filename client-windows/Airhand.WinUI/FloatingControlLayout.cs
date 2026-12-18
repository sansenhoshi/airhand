namespace Airhand.WinUI;

internal enum DockEdge { Left, Top, Right, Bottom }
internal readonly record struct BallPosition(double X, double Y)
{
    internal static BallPosition Mix(BallPosition start, BallPosition end, double t) =>
        new(start.X + (end.X - start.X) * t, start.Y + (end.Y - start.Y) * t);
}

// All positions are relative to the video overlay in DIPs, including during pointer capture.
internal sealed class FloatingControlLayout
{
    internal const double Diameter = 44, Tab = 22;
    private double right, bottom;
    private BallPosition press, origin;
    private bool placed;
    internal BallPosition Position { get; private set; }
    internal DockEdge Edge { get; private set; } = DockEdge.Right;
    internal bool Dragging { get; private set; }

    internal void Resize(double width, double height)
    {
        right = Math.Max(0, width - Diameter);
        bottom = Math.Max(0, height - Diameter);
        Position = placed ? Clamp(Position) : Clamp(new(right - 16, 24));
    }

    private BallPosition Clamp(BallPosition p) => new(Math.Clamp(p.X, 0, right), Math.Clamp(p.Y, 0, bottom));

    internal void Begin(BallPosition point)
    {
        press = point;
        origin = Position;
        Dragging = false;
    }

    internal void Move(BallPosition point)
    {
        double dx = point.X - press.X, dy = point.Y - press.Y;
        if (!Dragging && dx * dx + dy * dy < 16) return;
        Dragging = placed = true;
        Position = Clamp(new(origin.X + dx, origin.Y + dy));
        double l = Position.X, t = Position.Y, r = right - l, b = bottom - t;
        Edge = Math.Min(l, r) <= Math.Min(t, b)
            ? l <= r ? DockEdge.Left : DockEdge.Right
            : t <= b ? DockEdge.Top : DockEdge.Bottom;
    }

    // Reveal at the tab itself so a stationary pointer can immediately click the button.
    internal BallPosition AtEdge(bool hidden)
    {
        double offset = hidden ? Diameter - Tab : 0;
        return Edge switch
        {
            DockEdge.Left => new(-offset, Position.Y),
            DockEdge.Right => new(right + offset, Position.Y),
            DockEdge.Top => new(Position.X, -offset),
            _ => new(Position.X, bottom + offset)
        };
    }

    internal void Reveal()
    {
        Position = AtEdge(false);
        placed = true;
    }
}
