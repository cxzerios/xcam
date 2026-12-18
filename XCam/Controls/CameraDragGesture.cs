using System.Windows;
using System.Windows.Threading;

namespace XCam.Controls;

internal sealed class CameraDragGesture
{
    private readonly Action<string> pan;
    private readonly Action release;
    private readonly DispatcherTimer renewal;
    private Point origin;
    internal bool IsDragging { get; private set; }
    internal string? Direction { get; private set; }

    internal CameraDragGesture(Action<string> pan, Action release)
    {
        this.pan = pan; this.release = release;
        renewal = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        renewal.Tick += (_, _) => { if (IsDragging && Direction != null) pan(Direction); };
    }
    internal void Begin(Point point)
    {
        End(); origin = point; IsDragging = true; renewal.Start();
    }
    internal void Move(Point point)
    {
        if (!IsDragging) return;
        Vector delta = point - origin;
        // A small dead zone prevents clicks and hand tremor from moving a motor.
        string? next = Math.Max(Math.Abs(delta.X), Math.Abs(delta.Y)) < 14 ? null :
            Math.Abs(delta.X) >= Math.Abs(delta.Y) ? delta.X > 0 ? "right" : "left" : delta.Y > 0 ? "down" : "up";
        // Keep the current axis near a diagonal rather than alternating motor
        // commands when the pointer jitters around a 45-degree boundary.
        if (next != null && Direction is "left" or "right" && Math.Abs(delta.Y) < Math.Abs(delta.X) * 1.25)
            next = delta.X > 0 ? "right" : "left";
        else if (next != null && Direction is "up" or "down" && Math.Abs(delta.X) < Math.Abs(delta.Y) * 1.25)
            next = delta.Y > 0 ? "down" : "up";
        if (next == null) { if (Direction != null) release(); }
        else pan(next);
        Direction = next;
    }
    internal void End()
    {
        renewal.Stop();
        if (IsDragging) release();
        IsDragging = false; Direction = null;
    }
}
