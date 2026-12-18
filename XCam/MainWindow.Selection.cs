using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using XCam.Models;

namespace XCam;

public partial class MainWindow
{
    private readonly List<CameraDevice> observedChoices = [];
    private bool restoringChoices;

    private void InitializeLensChoices()
    {
        foreach (var camera in observedChoices) camera.PropertyChanged -= LensChoice_Changed;
        observedChoices.Clear();
        var saved = !preview && account != null
            ? preferences.ResolveSelection(account.UserId, devices).Select(camera => camera.LensKey).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        foreach (var camera in devices)
        {
            camera.IsChosen = saved.Contains(camera.LensKey);
            camera.PropertyChanged += LensChoice_Changed;
            observedChoices.Add(camera);
        }
        UpdateSelectionControls();
    }

    private void LensChoice_Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(CameraDevice.IsChosen) || restoringChoices) return;
        SaveLensSelection();
        UpdateSelectionControls();
    }

    private void SaveLensSelection()
    {
        if (preview || diagnostics || designPreview || account == null) return;
        preferences.SelectionUserId = account.UserId;
        preferences.SelectedLenses = devices.Where(camera => camera.IsChosen).Select(camera => camera.LensKey).ToArray();
        SaveViewingPreferences();
    }

    private void UpdateSelectionControls()
    {
        if (!IsInitialized || ViewSelectionButton == null) return;
        int count = devices.Count(camera => camera.IsChosen);
        bool idle = !busy && !closing && !LensBoard.IsChangingPage;
        SelectionCountText.Text = count == 0 ? "Choose your lenses" : $"{count:N0} {(count == 1 ? "lens" : "lenses")} selected";
        ViewSelectionButton.Content = count == 0 ? "View selected" : $"View selected ({count:N0})";
        ViewSelectionButton.IsEnabled = MonitorSingleButton.IsEnabled = idle && count > 0;
        ClearSelectionButton.IsEnabled = idle && count > 0;
        SelectionAutoLiveInput.IsEnabled = idle && preferences.AutoSignIn;
        bool selectionView = LensBoard.IsSelectionView && !LensBoard.IsSingleView;
        MonitorSingleButton.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, selectionView ? "AccentWash" : "Panel");
        MonitorSingleButton.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, selectionView ? "Accent" : "Muted");
    }

    private async void ViewSelected_Click(object sender, RoutedEventArgs e) => await WithBusyAsync(ShowChosenLensesAsync);

    internal async Task ShowChosenLensesAsync()
    {
        var keys = devices.Where(camera => camera.IsChosen).Select(camera => camera.LensKey).ToArray();
        if (keys.Length == 0) { SetStatus("Check one or more lenses in Your spaces first."); return; }
        await LensBoard.ApplySelectionAsync(keys);
        if (!preview)
        {
            preferences.SelectionOnly = true;
            SaveLensSelection();
        }
        SetStatus(preview ? "Previewing your checked lenses." : $"Showing {keys.Length} selected lenses. Your selection is saved for next time.");
        UpdateBoardHeader(); UpdateControls();
    }

    private async void ClearSelection_Click(object sender, RoutedEventArgs e) => await WithBusyAsync(async () => {
        restoringChoices = true;
        try { foreach (var camera in devices) camera.IsChosen = false; }
        finally { restoringChoices = false; }
        preferences.SelectionOnly = false;
        SaveLensSelection();
        await LensBoard.ApplySelectionAsync(null);
        UpdateBoardHeader(); UpdateControls();
        SetStatus("Selection cleared. Choose lenses to save a new camera wall.");
    });

    private async Task RestoreSavedSelectionAsync(bool startAutomatically = true)
    {
        if (account == null || closing) return;
        var chosen = preferences.ResolveSelection(account.UserId, devices);
        var autoPlay = startAutomatically ? preferences.LensesToReopen(account.UserId, devices) : [];
        if (chosen.Length == 0)
        {
            if (preferences.SelectionUserId == account.UserId && preferences.SelectedLenses.Length > 0)
                SetStatus("Your saved lenses aren't available. Check your server region or choose a new selection.");
            return;
        }
        if (preferences.SelectionOnly || autoPlay.Length > 0)
            await LensBoard.ApplySelectionAsync(chosen.Select(camera => camera.LensKey));
        if (closing || autoPlay.Length == 0) return;
        string quality = ((QualityOption)QualityInput.SelectedItem).Code;
        var keys = autoPlay.Select(camera => camera.LensKey).ToHashSet(StringComparer.Ordinal);
        int started = 0;
        foreach (var tile in LensBoard.VisibleTiles.Where(tile => keys.Contains(tile.Camera.LensKey)))
        {
            try { tile.Start(account, quality); started++; }
            catch (Exception ex) { SetStatus($"A selected lens could not start: {ex.Message}", true); }
        }
        if (started > 0) SetStatus(started < chosen.Length
            ? $"Opening {started} of {chosen.Length} selected lenses on the first page."
            : $"Opening your {started} selected {(started == 1 ? "lens" : "lenses")} automatically.");
    }
}

