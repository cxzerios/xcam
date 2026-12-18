using System.Diagnostics;

namespace XCam.Services;

// A private command thread avoids waiting behind blocking stream readers in
// the CLR pool. At most one command is in flight; new input replaces stale input.
internal sealed class PanTiltController : IDisposable
{
    private readonly object gate = new();
    private readonly Action<string> send;
    private readonly Action<Exception> report;
    private readonly Thread thread;
    private readonly TaskCompletionSource completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? pendingTap, heldDirection;
    private long heldUntil;
    private int generation;
    private bool stopped;
    internal TimeSpan LastDispatchDelay { get; private set; }
    private long requestedAt;

    internal PanTiltController(Action<string> command, Action<Exception> error)
    {
        send = command; report = error;
        thread = new Thread(Run) { IsBackground = true, Name = "XCam pan/tilt" };
        thread.Start();
    }

    internal void Press(string direction, bool hold)
    {
        if (direction is not ("left" or "right" or "up" or "down")) throw new ArgumentException("Unknown pan/tilt direction.");
        lock (gate)
        {
            if (stopped) return;
            if (hold && heldDirection == direction)
            {
                heldUntil = Environment.TickCount64 + 500; // renewed by the pressed button
                Monitor.PulseAll(gate); return;
            }
            generation++; requestedAt = Stopwatch.GetTimestamp();
            heldDirection = hold ? direction : null;
            // Preserve one genuine press even if the pointer is released before
            // the command thread wakes. Hold renewals do not enqueue extra taps.
            pendingTap = direction;
            heldUntil = Environment.TickCount64 + 500;
            Monitor.PulseAll(gate);
        }
    }

    internal void Release(bool cancelPending = false)
    {
        lock (gate)
        {
            heldDirection = null;
            if (cancelPending) pendingTap = null;
            generation++; Monitor.PulseAll(gate);
        }
    }

    private void Run()
    {
        try
        {
            while (true)
            {
                string direction; int issuedGeneration;
                lock (gate)
                {
                    while (!stopped && pendingTap == null && heldDirection == null) Monitor.Wait(gate);
                    if (stopped) return;
                    if (pendingTap == null && Environment.TickCount64 > heldUntil) { heldDirection = null; continue; }
                    direction = pendingTap ?? heldDirection!; pendingTap = null;
                    issuedGeneration = generation;
                    LastDispatchDelay = Stopwatch.GetElapsedTime(requestedAt);
                }
                try { send(direction); }
                catch (Exception ex)
                {
                    Release(cancelPending: true);
                    try { report(ex); } catch { /* Error feedback must not terminate the worker. */ }
                }
                lock (gate)
                {
                    long next = Environment.TickCount64 + 300; // upstream's step cadence
                    while (!stopped && generation == issuedGeneration && heldDirection != null && pendingTap == null)
                    {
                        long now = Environment.TickCount64;
                        if (now > heldUntil) { heldDirection = null; break; }
                        int remaining = (int)Math.Min(next - now, heldUntil - now + 1);
                        if (remaining <= 0) break;
                        Monitor.Wait(gate, remaining);
                    }
                }
            }
        }
        finally { completed.TrySetResult(); }
    }

    internal Task StopAsync()
    {
        lock (gate)
        {
            stopped = true; heldDirection = pendingTap = null; Monitor.PulseAll(gate);
        }
        return completed.Task;
    }
    public void Dispose() { _ = StopAsync(); }
}
