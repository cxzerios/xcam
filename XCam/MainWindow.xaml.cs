using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using XCam.Controls;
using XCam.Models;
using XCam.Services;
using XCam.UI;

namespace XCam;

public partial class MainWindow : Window
{
    private readonly XiaomiBridge bridge = new();
    private readonly SessionStore sessions = new();
    private readonly ObservableCollection<CameraDevice> devices = [];
    private readonly bool diagnostics, designPreview;
    private readonly string initialDataset;
    private ICollectionView? deviceView;
    private AccountSession? account;
    private bool busy, engineReady, closing, closeReady, preview, focusMode, synchronizingSelection;
    private string challenge = "", loginRegion = "";

    public MainWindow() : this(false) { }

    internal MainWindow(bool diagnostics, bool designPreview = false, string dataset = "Demo data")
    {
        this.diagnostics = diagnostics;
        this.designPreview = designPreview;
        initialDataset = dataset;
        InitializeComponent();
        Width = Math.Max(MinWidth, Math.Min(Width, SystemParameters.WorkArea.Width - 48));
        Height = Math.Max(MinHeight, Math.Min(Height, SystemParameters.WorkArea.Height - 48));
        RegionInput.ItemsSource = new[] {
            new RegionOption("sg", "Singapore"), new RegionOption("", "China"),
            new RegionOption("de", "Europe"), new RegionOption("us", "United States"),
            new RegionOption("ru", "Russia"), new RegionOption("i2", "India")
        };
        RegionInput.SelectedIndex = 0;
        QualityInput.ItemsSource = new[] {
            new QualityOption("hd", "High definition"), new QualityOption("sd", "Low bandwidth"),
            new QualityOption("auto", "Automatic"), new QualityOption("0", "Advanced · profile 0"),
            new QualityOption("1", "Advanced · profile 1"), new QualityOption("2", "Advanced · profile 2"),
            new QualityOption("3", "Advanced · profile 3"), new QualityOption("4", "Advanced · profile 4"),
            new QualityOption("5", "Advanced · profile 5")
        };
        QualityInput.SelectedIndex = 0;
        deviceView = CollectionViewSource.GetDefaultView(devices);
        deviceView.Filter = item => item is CameraDevice camera && (
            camera.Name.Contains(CameraSearchInput.Text.Trim(), StringComparison.OrdinalIgnoreCase) ||
            camera.Model.Contains(CameraSearchInput.Text.Trim(), StringComparison.OrdinalIgnoreCase));
        DeviceList.ItemsSource = deviceView;
        DatasetInput.ItemsSource = new[] { "Demo data", "Two lenses", "Worst case", "Empty", "One camera", "1,000 cameras" };
        DatasetInput.SelectedIndex = 0;
        LensBoard.SelectionChanged += Board_SelectionChanged;
        LensBoard.StateChanged += () => { UpdateBoardHeader(); UpdateControls(); };
        LensBoard.ToggleRequested += ToggleTile;
        LensBoard.Error += error => SetStatus(error.Message, true);
        InitializeViewingPreferences();
        RefreshThemePresentation();
        InitializeCameraControls();
        ThemeManager.Changed += RefreshThemePresentation;
        Closed += (_, _) => ThemeManager.Changed -= RefreshThemePresentation;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            BridgeVersionText.Text = "CAMERA ENGINE READY";
            BridgeVersionText.ToolTip = $"Xiaomi bridge {bridge.Version} · Windows x64";
            engineReady = true;
        }
        catch (Exception ex) { SetStatus($"Camera engine unavailable: {ex.Message}", true); UpdateControls(); return; }
        UpdateControls();
        if (designPreview) { EnterPreview(initialDataset); return; }
        if (diagnostics) return;
        Motion.Reveal(WelcomeStory);
        if (!preferences.AutoSignIn) return;
        await WithBusyAsync(async () => {
            JsonElement result;
            try
            {
                AccountSession? saved = sessions.Load();
                if (saved == null) return;
                SetStatus("Welcome back. Restoring your account…");
                result = await bridge.CallAsync("login.token", new { user_id = saved.UserId, region = saved.Region, token = saved.Token });
            }
            catch
            {
                SetStatus("Automatic sign-in couldn't restore your session. Check your connection, or sign in below.", true);
                return;
            }
            await CompleteLoginAsync(result);
        });
    }

    private string Password => PasswordRevealInput.Visibility == Visibility.Visible ? PasswordRevealInput.Text : PasswordInput.Password;

    private void Credentials_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || LoginErrorText == null) return;
        if (!busy) LoginErrorText.Visibility = Visibility.Collapsed;
        UpdateControls();
    }

    private void RevealPassword_Click(object sender, RoutedEventArgs e)
    {
        bool reveal = PasswordRevealInput.Visibility != Visibility.Visible;
        if (reveal) PasswordRevealInput.Text = PasswordInput.Password;
        else { PasswordInput.Password = PasswordRevealInput.Text; PasswordRevealInput.Clear(); }
        PasswordRevealInput.Visibility = reveal ? Visibility.Visible : Visibility.Collapsed;
        PasswordInput.Visibility = reveal ? Visibility.Collapsed : Visibility.Visible;
        RevealPasswordButton.ToolTip = reveal ? "Hide password" : "Show password";
        System.Windows.Automation.AutomationProperties.SetName(RevealPasswordButton, reveal ? "Hide password" : "Show password");
    }

    private void ClearPassword()
    {
        PasswordInput.Clear(); PasswordRevealInput.Clear();
        PasswordInput.Visibility = Visibility.Visible; PasswordRevealInput.Visibility = Visibility.Collapsed;
        RevealPasswordButton.ToolTip = "Show password";
    }

    private async void Login_Click(object sender, RoutedEventArgs e)
    {
        string username = UsernameInput.Text.Trim(), password = Password;
        if (username.Length == 0 || password.Length == 0) { SetStatus("Enter your Mi account and password.", true); return; }
        loginRegion = ((RegionOption)RegionInput.SelectedItem).Code;
        await WithBusyAsync(async () => {
            SetStatus("Connecting to your Xiaomi account…");
            var result = await bridge.CallAsync("login.begin", new { username, password, region = loginRegion });
            ClearPassword();
            await CompleteLoginAsync(result);
        });
        ClearPassword();
    }

    private async void Verify_Click(object sender, RoutedEventArgs e)
    {
        string code = ChallengeInput.Text.Trim();
        if (code.Length == 0) { SetStatus("Enter the verification code.", true); ChallengeInput.Focus(); return; }
        await WithBusyAsync(async () => {
            SetStatus("Checking your verification code…");
            var result = challenge == "captcha"
                ? await bridge.CallAsync("login.captcha", new { code })
                : await bridge.CallAsync("login.verify", new { ticket = code });
            await CompleteLoginAsync(result);
        });
    }

    private async Task CompleteLoginAsync(JsonElement result)
    {
        if (closing) return;
        string state = Text(result, "status");
        if (state is "captcha" or "verify")
        {
            challenge = state;
            CredentialsPane.Visibility = Visibility.Collapsed; ChallengePane.Visibility = Visibility.Visible;
            ChallengeInput.Clear();
            CaptchaImage.Visibility = state == "captcha" ? Visibility.Visible : Visibility.Collapsed;
            if (state == "captcha")
            {
                byte[] png = Convert.FromBase64String(Text(result, "captcha_png"));
                using var input = new MemoryStream(png);
                var bitmap = new BitmapImage();
                bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = input; bitmap.EndInit(); bitmap.Freeze();
                CaptchaImage.Source = bitmap;
                ChallengeDescription.Text = "One quick check. Enter the characters shown below.";
            }
            else
            {
                string target = Text(result, "verify_phone");
                if (target.Length == 0) target = Text(result, "verify_email");
                ChallengeDescription.Text = target.Length == 0 ? "Enter the code Xiaomi sent you." : $"Enter the code sent to {target}.";
            }
            Motion.Reveal(ChallengePane); ChallengeInput.Focus();
            SetStatus("Xiaomi needs an additional verification step.");
            return;
        }
        if (state != "success" || !result.TryGetProperty("account", out var details))
            throw new BridgeException("Xiaomi returned an unexpected sign-in response.");
        var signedIn = new AccountSession(Text(details, "user_id"), Text(details, "region"), Text(details, "token"));
        if (string.IsNullOrEmpty(signedIn.UserId) || string.IsNullOrEmpty(signedIn.Token))
            throw new BridgeException("Xiaomi returned an incomplete account session.");
        account = signedIn; preview = false;
        string? saveWarning = null;
        try { if (RememberInput.IsChecked == true) sessions.Save(account); else sessions.Delete(); }
        catch (Exception ex) { saveWarning = $"Connected, but the session could not be saved: {ex.Message}"; }
        WelcomePage.Visibility = Visibility.Collapsed; StudioPage.Visibility = Visibility.Visible;
        FocusButton.Visibility = Visibility.Visible; PreviewBadge.Visibility = PreviewTools.Visibility = Visibility.Collapsed;
        string tail = account.UserId.Length > 4 ? account.UserId[^4..] : account.UserId;
        AccountText.Text = "Account · " + tail;
        AccountText.ToolTip = $"Mi account {account.UserId}";

        SignOutButton.Content = "Sign out";
        focusMode = preferences.MonitorMode; ApplyFocusMode();
        UpdateControls();
        await RefreshDevicesAsync();
        if (!closing) await RestoreSavedSelectionAsync();
        if (saveWarning != null) SetStatus(saveWarning, true);
    }

    private async Task RefreshDevicesAsync()
    {
        if (preview) { EnterPreview((string?)DatasetInput.SelectedItem ?? "Demo data"); return; }
        if (account == null) return;
        SetStatus("Finding your cameras…");
        var result = await bridge.CallAsync("device.list", new { user_id = account.UserId });
        if (closing) return;
        devices.Clear();
        foreach (var item in result.GetProperty("devices").EnumerateArray())
        {
            string model = Text(item, "model"), id = Text(item, "did");
            if (id.Length == 0 || (!model.Contains("camera", StringComparison.OrdinalIgnoreCase) && !model.Contains("cateye", StringComparison.OrdinalIgnoreCase))) continue;
            string name = Text(item, "name");
            if (string.IsNullOrWhiteSpace(name)) name = model.Length > 0 ? model : "Camera";
            var camera = new CameraDevice(id, name, model, Text(item, "ip"), Text(item, "mac"));
            devices.Add(camera);
            if (model.Contains("500dh") || model.Contains("cw500") || model.Contains(".hlmax"))
                devices.Add(camera with { Name = name + " · lens 2", Channel = "1" });
        }
        LensBoard.SetCameras(devices, preview);
        InitializeLensChoices();
        RefreshSearch();
        if (!deviceView!.IsEmpty) DeviceList.SelectedIndex = 0;
        SetStatus(devices.Count == 0 ? "No cameras found. Check the server region used in Xiaomi Home." : "Your lenses are ready. Start them together, or open one lens at a time.");
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await WithBusyAsync(async () => {
        await RefreshDevicesAsync();
        if (!preview) await RestoreSavedSelectionAsync(startAutomatically: false);
    });

    private async void SignOut_Click(object sender, RoutedEventArgs e)
    {
        if (preview) { ExitPreview(); return; }
        await WithBusyAsync(async () => {
            await StopStreamAsync();
            if (account != null) await bridge.CallAsync("account.forget", new { user_id = account.UserId });
            sessions.Delete(); account = null; ShowWelcome();
            SetStatus("Signed out. Your saved session has been removed.");
        });
    }

    private void ShowWelcome()
    {
        QuickControlsPopup.IsOpen = false; cameraSettings.Clear();
        if (fullScreen) ToggleFullScreen();
        preview = false; focusMode = false; ApplyFocusMode();
        SettingsPanel.Visibility = Visibility.Collapsed;
        LensBoard.SetCameras([], false);
        devices.Clear(); CameraSearchInput.Clear();
        InitializeLensChoices();
        WelcomePage.Visibility = Visibility.Visible; StudioPage.Visibility = Visibility.Collapsed;
        FocusButton.Visibility = PreviewBadge.Visibility = PreviewTools.Visibility = Visibility.Collapsed;
        CredentialsPane.Visibility = Visibility.Visible; ChallengePane.Visibility = Visibility.Collapsed;
        CaptchaImage.Source = null; ChallengeInput.Clear(); challenge = ""; ClearPassword();
        UpdateBoardHeader(); UpdateControls();
    }

    private void StartOver_Click(object sender, RoutedEventArgs e)
    {
        challenge = ""; ChallengeInput.Clear(); CaptchaImage.Source = null;
        ChallengePane.Visibility = Visibility.Collapsed; CredentialsPane.Visibility = Visibility.Visible;
        LoginErrorText.Visibility = Visibility.Collapsed;
        SetStatus("Ready when you are. Connect your Mi account.");
        UsernameInput.Focus();
    }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        if (deviceView != null) RefreshSearch();
    }

    private void RefreshSearch()
    {
        deviceView!.Refresh();
        bool empty = deviceView.IsEmpty;
        NoDevicesText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        NoDevicesDescription.Text = CameraSearchInput.Text.Length > 0 ? "No cameras match this search. Try another name." : preview ? "No sample cameras in this dataset. Choose another set in the design lab." : "Try refreshing, or check your server region.";
        DeviceCountText.Text = $"{devices.Count:N0} camera {(devices.Count == 1 ? "view" : "views")}";
        LibrarySubtitle.Text = CameraSearchInput.Text.Length > 0 ? "Showing matching spaces." : "Check lenses for your wall.";
        if (empty) DeviceList.SelectedItem = null;
        UpdateControls();
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e) { CameraSearchInput.Clear(); CameraSearchInput.Focus(); }

    private async void DeviceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (synchronizingSelection || DeviceList.SelectedItem is not CameraDevice camera) { UpdateControls(); return; }
        try
        {
            await LensBoard.SelectAsync(camera);
            if (!preview) { preferences.SelectionOnly = LensBoard.IsSelectionView; SaveViewingPreferences(); }
        }
        catch (Exception ex) { SetStatus(ex.Message, true); }
        UpdateControls();
    }

    private void Board_SelectionChanged(CameraDevice? camera)
    {
        if (activePanStream != LensBoard.SelectedTile?.Stream) ReleasePanInput();
        quickControlsRequested = true;
        synchronizingSelection = true;
        try { DeviceList.SelectedItem = camera; }
        finally { synchronizingSelection = false; }
        SelectedLensText.Text = camera == null ? "Choose a lens" : camera.Name + " · " + camera.LensLabel;
        SelectedModelText.Text = camera?.Model ?? "No camera selected";
        SelectedIpText.Text = preview ? "Illustrated preview" : camera == null ? "—" :
            string.IsNullOrWhiteSpace(camera.Ip) || camera.Ip == "0.0.0.0" ? "Discovered on connection" : camera.Ip;
        UpdateBoardHeader(); UpdateControls();
        if (camera != null && (account != null || preview)) _ = ReadQuickControlsAsync(camera);
    }

    private void UpdateBoardHeader()
    {
        if (!IsInitialized || LensBoard == null) return;
        bool single = LensBoard.IsSingleView;
        CameraNameText.Text = single ? LensBoard.SelectedTile?.Camera.Name ?? "Selected lens" : LensBoard.IsSelectionView ? "Your selected lenses." : "All your lenses.";
        CameraDetailText.Text = preview ? "Sample spaces · illustrated preview" :
            $"{devices.Count:N0} lens {(devices.Count == 1 ? "view" : "views")} · {devices.Select(camera => camera.Id).Distinct().Count():N0} cameras · {RegionName(account?.Region ?? "")}";
        int live = LensBoard.LiveCount, active = LensBoard.ActiveCount;
        SetLiveBadge(preview ? "PREVIEW" : active > 0 ? $"{live}/{active} LIVE" : "STANDBY", live > 0);
        WallSummaryText.Text = single ? "One lens" : $"{LensBoard.VisibleTiles.Count:N0} lenses on this page";
        MonitorCountText.Text = preview ? "SAMPLE VIEWS" : active > 0 ? $"{live} of {active} live" : $"{LensBoard.VisibleTiles.Count} lenses";
        bool all = !single && !LensBoard.IsSelectionView;
        AllLensesButton.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, all ? "AccentWash" : "Panel");
        AllLensesButton.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, all ? "Accent" : "Muted");
        SingleLensButton.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, single ? "AccentWash" : "Panel");
        SingleLensButton.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, single ? "Accent" : "Muted");
        MonitorAllButton.Background = AllLensesButton.Background;
        MonitorAllButton.Foreground = AllLensesButton.Foreground;
        UpdateSelectionControls();
    }

    private async void AllLenses_Click(object sender, RoutedEventArgs e) => await WithBusyAsync(async () => {
        await LensBoard.ApplySelectionAsync(null);
        LensBoard.ShowAll();
        if (!preview) { preferences.SelectionOnly = false; SaveViewingPreferences(); }
    });
    private void SingleLens_Click(object sender, RoutedEventArgs e) => LensBoard.ShowSelected();

    private async void Play_Click(object sender, RoutedEventArgs e)
    {
        if (preview) { ExitPreview(); return; }
        if (account == null) return;
        await WithBusyAsync(() => {
            string quality = ((QualityOption)QualityInput.SelectedItem).Code;
            if (LensBoard.IsSingleView) LensBoard.SelectedTile?.Start(account, quality);
            else LensBoard.StartVisible(account, quality);
            SetStatus("Opening your camera lenses. Each tile will show its connection state.");
            return Task.CompletedTask;
        });
    }

    private async void ToggleTile(LensTile tile)
    {
        await WithBusyAsync(async () => {
            if (tile.IsActive) await tile.StopAsync();
            else if (account != null && !preview) tile.Start(account, ((QualityOption)QualityInput.SelectedItem).Code);
        });
    }

    private async Task StopStreamAsync()
    {
        await LensBoard.StopAllAsync();
        UpdateBoardHeader(); UpdateControls();
    }

    private void SetLiveBadge(string text, bool live = false)
    {
        LiveBadge.Text = text;
        LiveBadge.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, live ? "Accent" : "Muted");
        LiveDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, live ? "Accent" : "Muted");
    }

    private async void Stop_Click(object sender, RoutedEventArgs e) => await WithBusyAsync(async () => {
        SetStatus("Closing your camera connections…");
        await StopStreamAsync();
        SetStatus("All views ended. Your lenses are ready for another look.");
    });

    private LiveStream? activePanStream;
    private void Ptz_Click(object sender, RoutedEventArgs e)
    {
        if (preview || busy || closing || LensBoard.SelectedTile is not { IsLive: true, Camera.SupportsPtz: true, Stream: { } selectedStream } ||
            sender is not FrameworkElement { Tag: string direction }) return;
        if (activePanStream != selectedStream) ReleasePanInput();
        activePanStream = selectedStream;
        selectedStream.Pan(direction, sender is ButtonBase { IsPressed: true });
    }
    private void Ptz_Released(object sender, RoutedEventArgs e) => ReleasePanInput(cancelPending: false);
    private void ReleasePanInput(bool cancelPending = true)
    {
        activePanStream?.ReleasePan(cancelPending);
        if (cancelPending) activePanStream = null;
    }

    private async Task WithBusyAsync(Func<Task> action)
    {
        if (busy || closing) return;
        busy = true; LoginErrorText.Visibility = Visibility.Collapsed; UpdateControls();
        try { await action(); }
        catch (Exception ex) { SetStatus(ex.Message, true); }
        finally { busy = false; UpdateControls(); }
    }

    private void UpdateControls()
    {
        if (!IsInitialized || QualityInput == null || LoginButton == null || LensBoard == null) return;
        bool idle = !busy && !closing && !LensBoard.IsChangingPage;
        bool active = LensBoard.AnyActive;
        CredentialsPane.IsEnabled = ChallengePane.IsEnabled = idle && engineReady;
        LoginButton.IsEnabled = idle && engineReady && UsernameInput.Text.Trim().Length > 0 && Password.Length > 0;
        LoginButton.Content = busy ? "Connecting…" : "Connect my account  →";
        RefreshButton.IsEnabled = idle && (account != null || preview) && !active;
        SignOutButton.IsEnabled = idle && (account != null || preview);
        DeviceList.IsEnabled = CameraSearchInput.IsEnabled = idle;
        LensTile[] startTargets = LensBoard.IsSingleView
            ? LensBoard.SelectedTile == null ? [] : [LensBoard.SelectedTile]
            : LensBoard.VisibleTiles.ToArray();
        PlayButton.IsEnabled = idle && engineReady && (preview || account != null && startTargets.Any(tile => !tile.IsActive));
        PlayButton.Content = preview ? "Connect my cameras  →" : LensBoard.IsSingleView ? "Start this lens  ↗" :
            LensBoard.TotalCount > LensWall.PageSize ? "Start this page  ↗" : LensBoard.IsSelectionView ? "Start selected  ↗" : "Start all lenses  ↗";
        MonitorPlayButton.IsEnabled = PlayButton.IsEnabled;
        MonitorPlayButton.Content = preview ? "Connect" : LensBoard.IsSingleView ? "Start lens" : "Start all";
        StopButton.Visibility = preview ? Visibility.Collapsed : Visibility.Visible;
        StopButton.IsEnabled = idle && active;
        MonitorStopButton.Visibility = StopButton.Visibility;
        MonitorStopButton.IsEnabled = StopButton.IsEnabled;
        LayoutInput.IsEnabled = idle;
        AutoSignInInput.IsEnabled = ReopenViewsInput.IsEnabled = RememberInput.IsEnabled = idle;
        ReopenViewsInput.IsEnabled = idle && preferences.AutoSignIn;
        QualityInput.IsEnabled = idle && !active;
        LensBoard.SetControlsEnabled(idle);
        SingleLensButton.IsEnabled = LensBoard.SelectedTile != null;
        UpdateSelectionControls();
        var selected = LensBoard.SelectedTile;
        PtzPanel.IsEnabled = idle && !preview && selected is { IsLive: true, Camera.SupportsPtz: true };
        PtzHintText.Text = preview ? "Preview mode. Camera commands stay off." :
            selected == null ? "Select a lens to see its controls." :
            !selected.Camera.SupportsPtz ? "This lens has no supported pan/tilt control." :
            selected.IsLive ? "Controls move the selected lens only." : "Start the selected lens to enable pan/tilt.";
        PlaybackHintText.Text = preview ? "Your lenses. All in one place." : active ? "Select any tile for controls." : "";
        UpdateQuickControls();
    }

    private void SetStatus(string message, bool error = false)
    {
        StatusText.Text = message;
        StatusText.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, error ? "Danger" : "Muted");
        StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, error ? "Danger" : "Accent");
        if (error && WelcomePage.Visibility == Visibility.Visible)
        {
            LoginErrorText.Text = message; LoginErrorText.Visibility = Visibility.Visible;
        }
    }

    private void Help_Click(object sender, RoutedEventArgs e)
    {
        SettingsPanel.Visibility = Visibility.Collapsed;
        HelpPanel.Visibility = HelpPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Focus_Click(object sender, RoutedEventArgs e) => ToggleFocusView();
    internal void ToggleFocusView()
    {
        if (StudioPage.Visibility != Visibility.Visible) return;
        if (fullScreen) { BackToStudio_Click(this, new RoutedEventArgs()); return; }
        focusMode = !focusMode; ApplyFocusMode();
        preferences.MonitorMode = focusMode; SaveViewingPreferences();
    }
    private void ApplyFocusMode()
    {
        HelpPanel.Visibility = SettingsPanel.Visibility = Visibility.Collapsed;
        ApplyViewingMode();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && LensBoard.CancelGestures()) { e.Handled = true; return; }
        if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control && StudioPage.Visibility == Visibility.Visible)
        { if (fullScreen) ToggleFullScreen(); if (focusMode) BackToStudio_Click(this, new RoutedEventArgs()); CameraSearchInput.Focus(); e.Handled = true; return; }
        if (e.Key == Key.Escape && SettingsPanel.Visibility == Visibility.Visible) { SettingsPanel.Visibility = Visibility.Collapsed; e.Handled = true; return; }
        if (e.Key == Key.Escape && fullScreen) { ToggleFullScreen(); e.Handled = true; return; }
        if (e.Key == Key.F11 && Keyboard.Modifiers == ModifierKeys.None) { ToggleFullScreen(); e.Handled = true; return; }
        if (Keyboard.FocusedElement is TextBoxBase or PasswordBox or ComboBox || Keyboard.Modifiers != ModifierKeys.None) return;
        if (e.Key == Key.F) { ToggleFocusView(); e.Handled = true; }
        else if (e.Key == Key.Escape && focusMode) { ToggleFocusView(); e.Handled = true; }
        else if (e.Key == Key.Escape && LensBoard.IsSingleView) { LensBoard.ShowAll(); e.Handled = true; }
        else if (e.Key == Key.Space && StudioPage.Visibility == Visibility.Visible)
        {
            if (Keyboard.FocusedElement is ButtonBase) return;
            if (LensBoard.AnyActive && StopButton.IsEnabled) Stop_Click(StopButton, new RoutedEventArgs());
            else if (PlayButton.IsEnabled) Play_Click(PlayButton, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void Maximize_Click(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this); else SystemCommands.MaximizeWindow(this);
    }
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (closeReady) return;
        e.Cancel = true;
        if (closing) return;
        closing = true; UpdateControls(); SetStatus("Closing the camera connection…");
        ReleasePanInput();
        LensBoard.BeginShutdown();
        QuickControlsPopup.IsOpen = false;
        RememberViewingState();
        await StopStreamAsync();
        closeReady = true; Close();
    }

    private void Explore_Click(object sender, RoutedEventArgs e) => EnterPreview("Demo data");
    internal void EnterPreview(string dataset)
    {
        // This path never restores an account, contacts Xiaomi, opens a stream
        // or sends a motor command. All data is visibly labelled as a preview.
        if (LensBoard.AnyActive || account != null) return;
        QuickControlsPopup.IsOpen = false; cameraSettings.Clear();
        preview = true; CameraSearchInput.Clear();
        devices.Clear();
        foreach (var camera in PreviewData.Create(dataset)) devices.Add(camera);
        WelcomePage.Visibility = Visibility.Collapsed; StudioPage.Visibility = Visibility.Visible;
        FocusButton.Visibility = PreviewBadge.Visibility = Visibility.Visible;
        PreviewTools.Visibility = designPreview ? Visibility.Visible : Visibility.Collapsed;
        DatasetInput.SelectedItem = dataset;
        AccountText.Text = "Preview account"; AccountText.ToolTip = "Sample data only";
        SignOutButton.Content = "Exit preview";
        LensBoard.SetCameras(devices, true);
        InitializeLensChoices();
        ApplyViewingMode();
        RefreshSearch();
        if (!deviceView!.IsEmpty) DeviceList.SelectedIndex = 0;
        UpdateBoardHeader(); UpdateControls();
        SetStatus("You're exploring sample spaces. Connect your account whenever you're ready.");
    }
    private void ExitPreview() { ShowWelcome(); SetStatus("Your own spaces are next. Connect your Mi account."); UsernameInput.Focus(); }
    private void Dataset_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (preview && DatasetInput.SelectedItem is string dataset) EnterPreview(dataset);
    }

    internal static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static string RegionName(string code) => code switch { "sg" => "Singapore", "de" => "Europe", "us" => "United States", "ru" => "Russia", "i2" => "India", _ => "China" };

    internal VideoSurface VideoHost => LensBoard.SelectedTile!.Surface;
    internal IntPtr PrepareDiagnosticVideo()
    {
        WelcomePage.Visibility = Visibility.Collapsed; StudioPage.Visibility = Visibility.Visible;
        return LensBoard.PrepareDiagnostic();
    }
}



