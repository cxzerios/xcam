using System.Collections.Concurrent;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using XCam.Controls;
using XCam.Services;

namespace XCam.UI;

internal static class PanTiltDiagnostics
{
    internal static async Task<List<DiagnosticResult>> RunAsync(MainWindow window)
    {
        var results = new List<DiagnosticResult>();
        async Task Check(string name, Func<Task<string>> action)
        {
            try { results.Add(new(name, true, await action())); }
            catch (Exception ex) { results.Add(new(name, false, ex.Message)); }
        }
        static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
        await Check("PTZ input dispatches on a dedicated thread without an intentional delay", async () => {
            using var sent = new ManualResetEventSlim();
            int uiThread = Environment.CurrentManagedThreadId, commandThread = 0;
            bool pooled = true;
            var clock = Stopwatch.StartNew();
            using var controller = new PanTiltController(_ => { commandThread = Environment.CurrentManagedThreadId; pooled = Thread.CurrentThread.IsThreadPoolThread; sent.Set(); }, _ => { });
            controller.Press("left", false);
            Require(sent.Wait(1000), "The first pan request was not dispatched promptly.");
            double milliseconds = clock.Elapsed.TotalMilliseconds;
            Require(commandThread != uiThread && !pooled && controller.LastDispatchDelay.TotalMilliseconds < 150, "Pan/tilt ran on the UI/pool or retained a command dispatch delay.");
            await controller.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
            return $"Mock command dispatched in {milliseconds:F1} ms; dedicated thread, no network or camera movement.";
        });
        await Check("PTZ direction changes replace stale input while a command is in flight", async () => {
            using var first = new ManualResetEventSlim(); using var release = new ManualResetEventSlim(); using var next = new ManualResetEventSlim();
            var commands = new ConcurrentQueue<string>();
            using var controller = new PanTiltController(direction => {
                commands.Enqueue(direction);
                if (commands.Count == 1) { first.Set(); release.Wait(2000); } else next.Set();
            }, _ => { });
            try
            {
                controller.Press("left", true); Require(first.Wait(1000), "Initial command did not run.");
                controller.Press("right", true); controller.Press("up", true);
                release.Set(); Require(next.Wait(1000), "The latest direction was dropped while the first command was busy.");
                controller.Release();
                await controller.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
                Require(commands.SequenceEqual(["left", "up"]), "A stale direction was queued or the latest input was discarded.");
            }
            finally { release.Set(); }
            return "Slow mock reply: left → latest up; stale right discarded; no overlapping commands.";
        });
        await Check("PTZ release stops repetition and an unrenewed hold expires", async () => {
            using var first = new ManualResetEventSlim(); int commands = 0;
            using (var controller = new PanTiltController(_ => { Interlocked.Increment(ref commands); first.Set(); }, _ => { }))
            {
                controller.Press("left", true); Require(first.Wait(1000), "Initial hold did not run.");
                controller.Release(); await Task.Delay(380);
                Require(commands == 1, "Pan/tilt kept repeating after release.");
                await controller.StopAsync();
            }
            commands = 0;
            using (var controller = new PanTiltController(_ => Interlocked.Increment(ref commands), _ => { }))
            {
                controller.Press("right", true); await Task.Delay(720);
                int afterTimeout = Volatile.Read(ref commands); await Task.Delay(340);
                Require(afterTimeout >= 1 && afterTimeout <= 2 && commands == afterTimeout, "An abandoned hold continued moving after its safety timeout.");
                await controller.StopAsync();
            }
            return "Release cancels repeats; a hold without button renewals expires after 500 ms.";
        });
        await Check("Short PTZ taps survive release while changing camera cancels pending movement", async () => {
            foreach (bool cancel in new[] { false, true })
            {
                using var first = new ManualResetEventSlim(); using var release = new ManualResetEventSlim(); using var second = new ManualResetEventSlim();
                var commands = new ConcurrentQueue<string>();
                using var controller = new PanTiltController(direction => {
                    commands.Enqueue(direction);
                    if (commands.Count == 1) { first.Set(); release.Wait(2000); } else second.Set();
                }, _ => { });
                try
                {
                    controller.Press("left", false); Require(first.Wait(1000), "Initial command did not run.");
                    controller.Press("right", true); controller.Release(cancelPending: cancel);
                    release.Set();
                    if (!cancel) Require(second.Wait(1000), "A genuine short tap was lost on pointer release.");
                    else await Task.Delay(100);
                    await controller.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
                    Require(commands.SequenceEqual(cancel ? ["left"] : ["left", "right"]), "Tap release or focus-change cancellation produced the wrong movement.");
                }
                finally { release.Set(); }
            }
            return "Release preserves one genuine tap; switching camera/focus discards unsent movement.";
        });
        await Check("PTZ shutdown waits for in-flight work and cancels pending movement", async () => {
            using var first = new ManualResetEventSlim(); using var release = new ManualResetEventSlim(); int commands = 0;
            using var controller = new PanTiltController(_ => { Interlocked.Increment(ref commands); first.Set(); release.Wait(2000); }, _ => { });
            try
            {
                controller.Press("left", true); Require(first.Wait(1000), "Initial command did not run.");
                controller.Press("right", true); Task stopped = controller.StopAsync();
                Require(!stopped.IsCompleted, "The control worker claimed to stop while a native command was still in flight.");
                release.Set(); await stopped.WaitAsync(TimeSpan.FromSeconds(2));
                controller.Press("up", true); Require(commands == 1, "Queued movement survived shutdown.");
            }
            finally { release.Set(); }
            return "Only the in-flight command completes; queued/new movement is cancelled.";
        });
        await Check("Pan/tilt buttons send on press and stationary overlays do not reposition", async () => {
            window.EnterPreview("Two lenses"); window.Activate(); window.UpdateLayout();
            await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            var arrows = window.QuickPtzPanel.Children.OfType<PtzButton>().ToArray();
            Require(arrows.Length == 4 && arrows.All(button => button.ClickMode == ClickMode.Press && button.Style != null), "Pan controls lost press-to-send behavior or their existing style.");
            int positions = window.QuickPositionUpdates;
            for (int i = 0; i < 100; i++) window.LensBoard.SelectedTile!.SelectButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            Require(window.QuickPositionUpdates == positions, "Unchanged control updates still move or remeasure the popup position.");
            return "All four buttons use press input; 100 unchanged refreshes produced zero popup reposition operations.";
        });
        return results;
    }
}
