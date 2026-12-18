using System.IO;
using System.Text.Json;
using System.Windows;
using XCam.UI;

namespace XCam;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ThemeManager.Load(e.Args.Any(arg => arg is "--self-test" or "--ui-self-test" or "--design-preview"));
        SystemParameters.StaticPropertyChanged += (_, args) => {
            if (args.PropertyName == nameof(SystemParameters.HighContrast))
                Dispatcher.InvokeAsync(() => AccessibilityTheme.Apply(Resources));
        };
        bool nativeTests = e.Args.Contains("--self-test");
        bool uiTests = e.Args.Contains("--ui-self-test");
        bool preview = e.Args.Contains("--design-preview");
        var window = new MainWindow(nativeTests || uiTests, preview, Argument(e.Args, "--dataset") ?? "Demo data");
        MainWindow = window;
        if (nativeTests || uiTests)
        {
            string report = Argument(e.Args, "--report") ?? Path.Combine(AppContext.BaseDirectory, "self-test.json");
            bool started = false;
            window.ContentRendered += async (_, _) => {
                if (started) return;
                started = true;
                List<DiagnosticResult> results = [];
                try
                {
                    if (uiTests) results.AddRange(await DesignDiagnostics.RunAsync(window, Argument(e.Args, "--captures")));
                    if (uiTests) results.AddRange(await ControlDiagnostics.RunAsync(window, Argument(e.Args, "--captures")));
                    if (uiTests) results.AddRange(await PanTiltDiagnostics.RunAsync(window));
                    if (uiTests) results.AddRange(await ScrollDiagnostics.RunAsync(window));
                    if (uiTests) results.AddRange(await GestureDiagnostics.RunAsync(window, Argument(e.Args, "--captures")));
                    if (uiTests) results.AddRange(await WorkspaceDiagnostics.RunAsync(window, Argument(e.Args, "--captures")));
                    if (nativeTests) results.AddRange(await Diagnostics.RunAsync(window));
                }
                catch (Exception ex) { results.Add(new("Diagnostic runner", false, ex.Message)); }
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(report))!);
                await File.WriteAllTextAsync(report, JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
                Shutdown(results.All(x => x.Passed) ? 0 : 1);
            };
        }
        window.Show();
    }

    private static string? Argument(string[] args, string name)
    {
        int index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}


