using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using XCam.Models;
using XCam.Services;

namespace XCam.Controls;

public partial class LensWall : UserControl
{
    internal const int PageSize = 9;
    private CameraDevice[] allCameras = [], cameras = [];
    private readonly List<LensTile> pageTiles = [];
    private bool preview, changingPage, controlsEnabled = true, compact, shuttingDown;
    private string layout = "auto";
    private int page;
    private int[] pageStarts = [0];
    private LensTile? selected, focused;
    private bool arrangeQueued;
    internal IReadOnlyList<LensTile> VisibleTiles => pageTiles.ToArray();
    internal LensTile? SelectedTile => selected;
    internal bool AnyActive => VisibleTiles.Any(tile => tile.IsActive);
    internal int LiveCount => VisibleTiles.Count(tile => tile.IsLive);
    internal int ActiveCount => VisibleTiles.Count(tile => tile.IsActive);
    internal bool IsSingleView => focused != null;
    internal int TotalCount => cameras.Length;
    internal bool IsChangingPage => changingPage;
    internal bool IsSelectionView { get; private set; }
    internal void BeginShutdown() { shuttingDown = true; CancelGestures(); }
    internal bool CancelGestures()
    {
        bool active = false;
        foreach (var tile in pageTiles) active |= tile.CancelGestures(disarm: true);
        return active;
    }
    internal event Action<CameraDevice?>? SelectionChanged;
    internal event Action? StateChanged;
    internal event Action<LensTile>? ToggleRequested;
    internal event Action<LensTile>? ControlsRequested;
    internal event Action<LensTile>? SettingsRequested;
    internal event Action<Exception>? Error;
    public LensWall() => InitializeComponent();

    internal void SetCameras(IEnumerable<CameraDevice> devices, bool isPreview)
    {
        if (AnyActive) throw new InvalidOperationException("Stop the visible lenses before refreshing the camera list.");
        allCameras = devices.DistinctBy(device => device.LensKey).GroupBy(device => device.Id).SelectMany(group => group).ToArray();
        cameras = allCameras;
        pageStarts = GetPageStarts(cameras);
        IsSelectionView = false;
        TilesGrid.Children.Clear(); pageTiles.Clear();
        preview = isPreview; page = 0; selected = focused = null;
        BuildPage();
    }

    private static int[] GetPageStarts(CameraDevice[] items)
    {
        var starts = new List<int> { 0 };
        int offset = 0, inPage = 0;
        foreach (var group in items.GroupBy(camera => camera.Id))
        {
            // Keep a physical camera's lens pair on the same page.
            int length = group.Count();
            if (inPage > 0 && inPage + length > PageSize) { starts.Add(offset); inPage = 0; }
            offset += length; inPage += length;
        }
        return starts.ToArray();
    }

    internal async Task ApplySelectionAsync(IEnumerable<string>? lensKeys)
    {
        if (changingPage || shuttingDown) return;
        var keys = lensKeys?.ToHashSet(StringComparer.Ordinal);
        var next = keys == null ? allCameras : allCameras.Where(camera => keys.Contains(camera.LensKey)).ToArray();
        int[] starts = GetPageStarts(next);
        var firstPage = next.Take(starts.Length > 1 ? starts[1] : next.Length).Select(camera => camera.LensKey).ToHashSet(StringComparer.Ordinal);
        changingPage = true; SetControlsEnabled(false); StateChanged?.Invoke();
        try
        {
            // Stop removed views before detaching their native windows. Tiles
            // retained in the new wall stay attached with the same GPU surface.
            await Task.WhenAll(VisibleTiles.Where(tile => !firstPage.Contains(tile.Camera.LensKey)).Select(tile => tile.StopAsync()));
            if (shuttingDown) return;
            cameras = next; pageStarts = starts; page = 0;
            IsSelectionView = keys != null; focused = null;
            BuildPage();
        }
        finally { changingPage = false; SetControlsEnabled(true); StateChanged?.Invoke(); }
    }

    private void BuildPage()
    {
        int start = pageStarts[page];
        int end = page + 1 < pageStarts.Length ? pageStarts[page + 1] : cameras.Length;
        var targets = cameras.Skip(start).Take(end - start).ToArray();
        var previous = pageTiles.ToDictionary(tile => tile.Camera.LensKey, StringComparer.Ordinal);
        var targetKeys = targets.Select(camera => camera.LensKey).ToHashSet(StringComparer.Ordinal);
        foreach (var tile in pageTiles.Where(tile => !targetKeys.Contains(tile.Camera.LensKey)))
        {
            if (tile.IsActive) throw new InvalidOperationException("A lens must finish stopping before leaving the wall.");
            TilesGrid.Children.Remove(tile);
        }
        pageTiles.Clear();
        foreach (var camera in targets)
        {
            if (!previous.TryGetValue(camera.LensKey, out var tile))
            {
                tile = new LensTile();
                tile.Configure(camera, preview, start + pageTiles.Count);
                tile.SetCompact(compact);
                tile.Selected += ChooseTile;
                tile.FocusRequested += FocusTile;
                tile.ToggleRequested += item => ToggleRequested?.Invoke(item);
                tile.StateChanged += _ => StateChanged?.Invoke();
                tile.ControlsRequested += item => ControlsRequested?.Invoke(item);
                tile.SettingsRequested += item => SettingsRequested?.Invoke(item);
                tile.MinimumHeightChanged += QueueArrange;
                TilesGrid.Children.Add(tile);
            }
            pageTiles.Add(tile);
        }
        EmptyWall.Visibility = cameras.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Pager.Visibility = pageStarts.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        PageLabel.Text = $"{start + 1:N0}–{end:N0} of {cameras.Length:N0} lenses · changing pages ends these views";
        PreviousPageButton.IsEnabled = controlsEnabled && page > 0;
        NextPageButton.IsEnabled = controlsEnabled && page + 1 < pageStarts.Length;
        ChooseTile(pageTiles.FirstOrDefault(tile => tile == selected) ?? pageTiles.FirstOrDefault());
        ArrangeTiles(); WallScroll.ScrollToTop(); StateChanged?.Invoke();
    }

    private void ChooseTile(LensTile? tile)
    {
        selected = tile;
        foreach (var item in VisibleTiles) item.SetSelected(item == tile);
        SelectionChanged?.Invoke(tile?.Camera);
        StateChanged?.Invoke();
    }

    internal async Task SelectAsync(CameraDevice camera)
    {
        if (shuttingDown) return;
        int index = Array.FindIndex(cameras, value => value.LensKey == camera.LensKey);
        if (index < 0 && !changingPage && allCameras.Any(value => value.LensKey == camera.LensKey))
        {
            await ApplySelectionAsync(null);
            index = Array.FindIndex(cameras, value => value.LensKey == camera.LensKey);
        }
        if (index < 0 || changingPage) return;
        int destination = Array.FindLastIndex(pageStarts, start => start <= index);
        if (destination != page) await ChangePageAsync(destination);
        var tile = VisibleTiles.FirstOrDefault(item => item.Camera.LensKey == camera.LensKey);
        if (tile == null) return;
        ChooseTile(tile);
        if (focused != null) { focused = tile; ArrangeTiles(); }
    }

    internal void ShowAll()
    {
        focused = null; ArrangeTiles(); StateChanged?.Invoke();
    }

    internal void ShowSelected()
    {
        if (selected != null) FocusTile(selected);
    }

    private void FocusTile(LensTile tile)
    {
        ChooseTile(tile); focused = tile; ArrangeTiles(); StateChanged?.Invoke();
    }

    private void Wall_SizeChanged(object sender, SizeChangedEventArgs e) => ArrangeTiles();
    private void Wall_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange != 0) CancelGestures();
        // The viewport can change without the ScrollViewer changing size (for
        // example when paging or returning from fullscreen). Its measured
        // viewport, rather than the previous mode's height, sizes the wall.
        if (e.ViewportHeightChange == 0 && e.ViewportWidthChange == 0) return;
        QueueArrange();
    }
    private void QueueArrange()
    {
        if (arrangeQueued || shuttingDown) return;
        arrangeQueued = true;
        Dispatcher.InvokeAsync(() => { arrangeQueued = false; ArrangeTiles(); }, DispatcherPriority.Loaded);
    }
    internal void SetLayout(string value) { layout = value; ArrangeTiles(); }
    internal void SetCompact(bool value)
    {
        compact = value;
        foreach (var tile in VisibleTiles) tile.SetCompact(value);
        ArrangeTiles();
    }
    private void ArrangeTiles()
    {
        var tiles = VisibleTiles;
        if (tiles.Count == 0) return;
        int columns = focused != null ? 1 : Math.Min(tiles.Count, layout switch {
            "two" => 2, "three" => 3,
            _ => tiles.Count == 2 && WallScroll.ActualWidth < WallScroll.ViewportHeight * 1.1 ? 1 :
                tiles.Count <= 4 ? 2 : WallScroll.ActualWidth >= 710 ? 3 : 2
        });
        int rows = focused != null ? 1 : (int)Math.Ceiling(tiles.Count / (double)columns);
        double rowMinimum = focused != null ? 240 : 192;
        double[] minimums = Enumerable.Range(0, rows).Select(row => Math.Max(rowMinimum,
            tiles.Where((tile, index) => focused != null ? tile == focused : index / columns == row).Max(tile => tile.MinimumWallHeight))).ToArray();
        TilesGrid.Height = Math.Max(minimums.Sum(), Math.Max(1, WallScroll.ViewportHeight));
        if (TilesGrid.ColumnDefinitions.Count != columns)
        {
            TilesGrid.ColumnDefinitions.Clear();
            for (int i = 0; i < columns; i++) TilesGrid.ColumnDefinitions.Add(new ColumnDefinition());
        }
        if (TilesGrid.RowDefinitions.Count != rows)
        {
            TilesGrid.RowDefinitions.Clear();
            for (int i = 0; i < rows; i++) TilesGrid.RowDefinitions.Add(new RowDefinition());
        }
        for (int i = 0; i < rows; i++) TilesGrid.RowDefinitions[i].MinHeight = minimums[i];
        for (int i = 0; i < tiles.Count; i++)
        {
            var tile = tiles[i];
            tile.SetGestureContext(tile == selected, focused != null);
            // Visibility does not remove the control from the tree: each active
            // native HWND and GPU renderer survives switching to/from one lens.
            tile.Visibility = focused == null || focused == tile ? Visibility.Visible : Visibility.Hidden;
            Grid.SetColumn(tile, focused != null ? 0 : i % columns);
            Grid.SetRow(tile, focused != null ? 0 : i / columns);
            tile.Margin = new Thickness(focused != null ? 0 : compact ? 3 : 5);
        }
    }

    internal void StartVisible(AccountSession account, string quality)
    {
        if (preview || changingPage || shuttingDown) return;
        foreach (var tile in VisibleTiles)
        {
            if (tile.IsActive) continue;
            try { tile.Start(account, quality); }
            catch (Exception ex) { Error?.Invoke(ex); }
        }
        StateChanged?.Invoke();
    }

    internal async Task StopAllAsync()
    {
        await Task.WhenAll(VisibleTiles.Select(tile => tile.StopAsync()));
        StateChanged?.Invoke();
    }

    internal void SetControlsEnabled(bool enabled)
    {
        controlsEnabled = enabled;
        foreach (var tile in VisibleTiles) tile.SetControlsEnabled(enabled && !changingPage);
        PreviousPageButton.IsEnabled = enabled && !changingPage && page > 0;
        NextPageButton.IsEnabled = enabled && !changingPage && page + 1 < pageStarts.Length;
    }

    private async Task ChangePageAsync(int destination)
    {
        if (changingPage || shuttingDown || destination < 0 || destination >= pageStarts.Length) return;
        changingPage = true; SetControlsEnabled(false); StateChanged?.Invoke();
        try
        {
            await StopAllAsync();
            if (shuttingDown) return;
            page = destination; focused = null; selected = null; BuildPage();
        }
        finally { changingPage = false; SetControlsEnabled(true); StateChanged?.Invoke(); }
    }

    private async void Previous_Click(object sender, RoutedEventArgs e)
    {
        try { await ChangePageAsync(page - 1); } catch (Exception ex) { Error?.Invoke(ex); }
    }
    private async void Next_Click(object sender, RoutedEventArgs e)
    {
        try { await ChangePageAsync(page + 1); } catch (Exception ex) { Error?.Invoke(ex); }
    }

    internal IntPtr PrepareDiagnostic()
    {
        if (cameras.Length == 0) SetCameras([new CameraDevice("diagnostic", "Diagnostic lens", "isa.camera.hlc8a", "", "")], false);
        ShowSelected(); UpdateLayout();
        return selected!.PrepareDiagnostic();
    }
}
