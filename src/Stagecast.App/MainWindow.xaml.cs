using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using Stagecast.Core.Configuration;
using Stagecast.Core.Display;
using Stagecast.Core.Output;
using Stagecast.Core.Presets;
using Stagecast.Core.Rendering;
using Stagecast.Core.Tabs;
using Stagecast.Rendering;
using Stagecast.Rendering.Capture;

namespace Stagecast.App;

public partial class MainWindow : Window
{
    private readonly StartupContext _context;
    private readonly ILogger<MainWindow> _logger;
    private AppConfig _config;
    private RenderEngine? _engine;
    private bool _suppressFpsEvent;

    public MainWindow(StartupContext context)
    {
        InitializeComponent();
        InitStrips();
        _context = context;
        _config = context.Config.Config;
        LoadClickerKeys(_config.Clicker);
        _logger = context.LoggerFactory.CreateLogger<MainWindow>();
        _presets = PresetCatalog.FromConfig(_config);
        _tabs = BuildTabList();
        _recentSessions = [.. _config.RecentSessions];
        _outputConfig = _config.Output;
        _ndiConfig = _config.Ndi;
        _omtConfig = _config.Omt;
        _updateConfig = _config.Updates;
        Confirm = text => MessageBox.Show(this, text, "Stagecast", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
        VersionText.Text = $"v{context.Version}";
        WidthBox.Text = _config.Render.Width.ToString();
        HeightBox.Text = _config.Render.Height.ToString();
        _suppressFpsEvent = true;
        (_config.Render.Fps == 30 ? Fps30 : Fps60).IsChecked = true;
        _suppressFpsEvent = false;
        StatusText.Text = context.Config.Status switch
        {
            ConfigLoadStatus.Repaired => $"Sebagian pengaturan tidak valid dan diganti bawaan: {string.Join("; ", context.Config.Notes)}",
            ConfigLoadStatus.RecoveredFromCorrupt => $"Berkas pengaturan rusak, disimpan sebagai salinan: {string.Join("; ", context.Config.Notes)}",
            _ => context.Paths.ConfigFile,
        };
        Loaded += async (_, _) => await StartEngineAsync();
        Loaded += (_, _) => StartUpdateChecks();
        PagePreviewView.ViewChanged += UpdateViewButtons;
        _sleepGuard = new SleepGuard(_logger);
        Closing += OnWindowClosing;
        StateChanged += (_, _) => OnWindowStateChanged();
        Application.Current.SessionEnding += (_, _) => _sessionEnding = true;
        Closed += (_, _) =>
        {
            _sleepGuard.Dispose();
            _clickerHook?.Dispose();
            ShutdownOutput();
            StopNdi(null);
            StopOmt(null);
            ShutdownAudio();
            _detached?.Close();
            _engine?.Dispose();
        };
    }

    private async Task StartEngineAsync()
    {
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle();
            string profile = _context.Paths.ProfilesDirectory;
            var render = _config.Render;
            _engine = await RenderEngine.CreateAsync(
                new RenderEngineOptions(hwnd, profile, new Resolution(render.Width, render.Height), render.Fps), _context.LoggerFactory);
            ApplyAlpha();
            await StartTabsAsync();
            UpdateModeButtons();
            StartAudio();
            // A start never puts a tab on air by itself: until the operator selects or takes one, the outputs show the test pattern.
            if (_context.SelfTest is null) SetNoLive(true);
            PagePreviewView.Attach(_engine);
            _engine.PreviewReady += OnThumbSourcePreview;
            _engine.ProgramThumbReady += OnThumbSourceProgram;
            ShowControls();
            _engine.NavigationStateChanged += UpdateNavigationState;
            _engine.TabProblem += (tab, message) => Dispatcher.BeginInvoke(() => ShowTabProblem(tab, message));
            _engine.TabRecovered += tab => Dispatcher.BeginInvoke(() => ShowTabRecovered(tab));
            UpdateNavigationState();
            UpdateViewButtons();

            var statsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            statsTimer.Tick += (_, _) => UpdateStats();
            statsTimer.Start();

            var headerTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            headerTimer.Tick += (_, _) => RefreshHeader();
            headerTimer.Start();
            RefreshHeader();

            if (_context.SelfTest is not null) await _engine.NavigateAsync(_engine.ActivePage, "about:blank", TimeSpan.FromSeconds(20));

            if (_context.SelfTest is not null) {
                await new SelfTest(_engine, _context.LoggerFactory.CreateLogger<SelfTest>()).RunAsync(_context.SelfTest, this);
                Close();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Starting the render engine failed");
            StatusText.Text = $"Gagal memulai mesin render: {ex.Message}";
        }
    }

    /// <summary>Top bar: on-air state (LIVE / FREEZE / BLACKOUT) and which outputs are running.</summary>
    private void RefreshHeader()
    {
        if (_engine is null) return;
        bool screen = _output is not null, ndi = _ndi is not null, omt = _omt is not null;
        _sleepGuard.Set(screen || ndi || omt);
        string label, fill, foreground;
        if (!(screen || ndi || omt)) (label, fill, foreground) = ("OUTPUT MATI", "Raised", "Muted");
        else if (BlackoutButton.IsChecked == true) (label, fill, foreground) = ("BLACKOUT", "Text", "Bg");
        else if (_noLive) (label, fill, foreground) = ("POLA UJI", "Warn", "WarnFg");
        else if (FreezeButton.IsChecked == true) (label, fill, foreground) = ("FREEZE", "Warn", "WarnFg");
        else (label, fill, foreground) = ("LIVE", "LiveBg", "Text");
        StatusPill.Background = (Brush)FindResource(fill);
        StatusPillText.Text = label;
        StatusPillText.Foreground = (Brush)FindResource(label == "LIVE" ? "Text" : foreground);
        StatusDot.Fill = (Brush)FindResource(label == "LIVE" ? "Text" : foreground);
        SetChip(ChipScreenDot, ChipScreenState, screen, false, _screenPattern || _noLive);
        SetChip(ChipNdiDot, ChipNdiState, ndi, _ndiConfig.Alpha, _ndiPattern || _noLive);
        SetChip(ChipOmtDot, ChipOmtState, omt, _omtConfig.Alpha, _omtPattern || _noLive);
        // Direct mode: the preview is what is on air. Preview + Take: it is the tab being prepared, so green.
        string tally = !_tabs.PreviewMode && (screen || ndi || omt)
            ? (BlackoutButton.IsChecked == true ? "Text" : FreezeButton.IsChecked == true ? "Warn" : "LiveBg")
            : _tabs.PreviewMode ? "Ok" : "Line";
        TallyFrame.BorderBrush = (Brush)FindResource(tally);
        ResText.Text = $"{_engine.Resolution.Width} × {_engine.Resolution.Height} · {_engine.Fps} fps";
    }

    // The state a unit's button shows: mati, nyala, "nyala α" when it sends alpha, "nyala · TEST" while it shows the test pattern.
    private void SetChip(System.Windows.Shapes.Shape dot, TextBlock state, bool on, bool alpha = false, bool pattern = false)
    {
        dot.Fill = (Brush)FindResource(on ? "Ok" : "LineStrong");
        state.Text = !on ? "mati" : pattern ? "nyala · TEST" : alpha ? "nyala α" : "nyala";
        state.Foreground = (Brush)FindResource(on ? "Text" : "Muted");
    }

    private void UpdateStats()
    {
        if (_engine is null) return;
        var s = _engine.Stats();
        StatsText.Text = string.Join('\n',
            $"Render   {_engine.Resolution.Width} × {_engine.Resolution.Height} @ {_engine.Fps}",
            $"Frame    {s.Capture.Width} × {s.Capture.Height}",
            $"Masuk    {s.Capture.ArrivedPerSecond,6:F1} /dtk (compositor)",
            $"Keluar   {s.Hub.DeliveredPerSecond,6:F1} /dtk",
            $"  baru   {s.Hub.Delivered,6}  ulang {s.Hub.Repeated}",
            $"Dibuang  {s.Hub.Dropped,6}",
            $"Umur     {s.Hub.AverageAgeMs,6:F1} ms (maks {s.Hub.MaxAgeMs:F0})",
            $"Detak    p99 {s.Hub.TickP99Ms:F1} ms (maks {s.Hub.TickMaxMs:F0})",
            $"Salin    {s.Capture.ReadbackAverageMs,6:F1} ms (maks {s.Capture.ReadbackMaxMs:F0})");
    }

    private void OnUrlKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _engine is null || _engine.Active is not Rendering.PageTab) return;
        string text = UrlBox.Text.Trim();
        if (text.Length == 0) return;
        string url = text.Contains("://") || text.StartsWith("about:", StringComparison.OrdinalIgnoreCase) ? text : "https://" + text;
        UrlBox.Text = url;
        _ = _engine.NavigateAsync(url, TimeSpan.FromSeconds(20));
    }

    private void OnResolutionKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) ApplyResolution();
    }

    private void OnApplyResolution(object sender, RoutedEventArgs e) => ApplyResolution();

    private void ApplyResolution()
    {
        if (_engine is null) return;
        if (!int.TryParse(WidthBox.Text.Trim(), out int width) || !int.TryParse(HeightBox.Text.Trim(), out int height) || !Resolution.TryCreate(width, height, out var resolution))
        {
            ResolutionError.Text = $"Lebar dan tinggi harus angka {Resolution.MinSide}-{Resolution.MaxSide}.";
            return;
        }
        ResolutionError.Text = string.Empty;
        RequestChange(new RenderChange(resolution, null));
    }

    private void OnFpsChecked(object sender, RoutedEventArgs e)
    {
        if (_suppressFpsEvent || _engine is null) return;
        RequestChange(new RenderChange(null, ReferenceEquals(sender, Fps30) ? 30 : 60));
    }

    /// <summary>Used by the self test, which drives the same code paths as the controls.</summary>
    internal void ApplyFromCode(Resolution resolution, int fps)
    {
        WidthBox.Text = resolution.Width.ToString();
        HeightBox.Text = resolution.Height.ToString();
        RequestChange(new RenderChange(resolution, fps));
    }

    // ---- changing resolution and rate (A2c) ----

    private readonly RenderChangeGate _gate = new();
    private readonly SleepGuard _sleepGuard;
    private bool _noLive;

    /// <summary>True while no tab is live (a start, or every tab closed): the outputs show the test pattern.</summary>
    internal bool NoLive => _noLive;

    internal void SetNoLive(bool noLive)
    {
        if (_noLive == noLive) return;
        _noLive = noLive;
        _engine?.Hub.SetNoLiveFlag(noLive);
        _logger.LogInformation(noLive ? "No tab is live: the outputs show the test pattern" : "A tab is live");
        RefreshHeader();
    }

    // Which units show the test pattern instead of the live picture. Not saved: every start begins on the live picture.
    private volatile bool _screenPattern, _ndiPattern, _omtPattern;

    internal bool ScreenPattern => _screenPattern;

    internal bool NdiPattern => _ndiPattern;

    internal bool OmtPattern => _omtPattern;

    private void OnPatternChanged(object sender, RoutedEventArgs e)
    {
        _screenPattern = ScreenPatternBox.IsChecked == true;
        _ndiPattern = NdiPatternBox.IsChecked == true;
        _omtPattern = OmtPatternBox.IsChecked == true;
    }

    /// <summary>Shows or hides the test pattern on one unit ("screen", "ndi" or "omt").</summary>
    internal void SetPattern(string unit, bool on)
    {
        (unit switch { "screen" => ScreenPatternBox, "ndi" => NdiPatternBox, _ => OmtPatternBox }).IsChecked = on;
    }
    private bool _sessionEnding;

    /// <summary>True while Windows is asked not to sleep (an output is on).</summary>
    internal bool SleepHeldOff => _sleepGuard.Active;

    /// <summary>Which of the outputs are on, as the operator names them.</summary>
    private string LiveOutputNames() => string.Join(", ", new[] { _output is not null ? "Layar" : null, _ndi is not null ? "NDI" : null, _omt is not null ? "OMT" : null }.Where(n => n is not null));

    // Closing with an output on asks first; Windows shutting down, and the automatic tests, are not asked.
    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_sessionEnding || _installingUpdate || _context.SelfTest is not null) return;
        if (!ConfirmCloseSession())
        {
            e.Cancel = true;
            return;
        }
        string names = LiveOutputNames();
        if (names.Length == 0) return;
        var answer = MessageBox.Show(this, $"Output sedang menyala ({names}). Tutup Stagecast dan hentikan semuanya?", "Stagecast",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) e.Cancel = true;
    }

    /// <summary>True when a real output is on, or the test checkbox says so (NDI and OMT will join in A6 and A7).</summary>
    internal bool OutputsLive => LiveSimBox.IsChecked == true || _output is not null || _ndi is not null || _omt is not null;

    internal Func<string, bool> Confirm { get; set; } = _ => false;

    internal bool BannerVisible => Banner.Visibility == Visibility.Visible;

    internal RenderChange? PendingChange => _gate.Pending;

    internal void SetSimulatedLive(bool live) => LiveSimBox.IsChecked = live;

    private void RequestChange(RenderChange change)
    {
        if (_engine is null) return;
        var decision = _gate.Request(change, _engine.Resolution, _engine.Fps, OutputsLive);
        if (decision == ChangeDecision.ApplyNow) Apply(change);
        ShowControls();
    }

    private void Apply(RenderChange change)
    {
        if (change.Resolution is { } resolution)
        {
            _engine!.SetResolution(resolution);
            PagePreviewView.SetResolution(resolution);
            _output?.SetRender(resolution);
            ShowScaleInfo();
        }
        if (change.Fps is { } fps) _engine!.SetFps(fps);
        Persist();
    }

    internal void ConfirmPending()
    {
        if (_gate.Confirm() is { } change) Apply(change);
        ResetBoxes();
        ShowControls();
    }

    internal void CancelPending()
    {
        _gate.Cancel();
        ResetBoxes();
        ShowControls();
    }

    private void OnBannerApply(object sender, RoutedEventArgs e) => ConfirmPending();

    private void OnBannerCancel(object sender, RoutedEventArgs e) => CancelPending();

    private void ResetBoxes()
    {
        if (_engine is null) return;
        WidthBox.Text = _engine.Resolution.Width.ToString();
        HeightBox.Text = _engine.Resolution.Height.ToString();
        ResolutionError.Text = string.Empty;
    }

    /// <summary>Brings the banner, rate choice and preset button in line with what is applied and what waits.</summary>
    private void ShowControls()
    {
        if (_engine is null) return;
        var pending = _gate.Pending;
        var resolution = pending?.Resolution ?? _engine.Resolution;
        int fps = pending?.Fps ?? _engine.Fps;

        _suppressFpsEvent = true;
        (fps == 30 ? Fps30 : Fps60).IsChecked = true;
        _suppressFpsEvent = false;

        PresetButton.Content = "Preset: " + (_presets.Match(resolution)?.Name ?? "Kustom");

        Banner.Visibility = pending is null ? Visibility.Collapsed : Visibility.Visible;
        if (pending is null) return;
        BannerTitle.Text = (pending.Resolution, pending.Fps) switch
        {
            (not null, not null) => "Mengubah resolusi dan FPS saat tayang bisa memutus output beberapa detik",
            (not null, null) => "Mengubah resolusi saat tayang bisa memutus output beberapa detik",
            _ => "Mengubah FPS saat tayang bisa memutus output beberapa detik",
        };
        BannerDetail.Text = $"{resolution.Width} × {resolution.Height} @ {fps}    (sekarang {_engine.Resolution.Width} × {_engine.Resolution.Height} @ {_engine.Fps})";
    }

    // ---- presets (A2d) ----

    private PresetCatalog _presets;

    internal PresetCatalog Presets => _presets;

    private void OnPresetMenu(object sender, RoutedEventArgs e)
    {
        if (_engine is null) return;
        var menu = new ContextMenu { PlacementTarget = PresetButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom, MinWidth = PresetButton.ActualWidth };
        var current = _gate.Pending?.Resolution ?? _engine.Resolution;
        foreach (var preset in _presets.All)
        {
            var item = new MenuItem { Header = $"{preset.Name}    {preset.Resolution.Width} × {preset.Resolution.Height}", IsCheckable = true, IsChecked = preset.Resolution == current };
            item.Click += (_, _) => UsePreset(preset);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    internal void UsePreset(Preset preset)
    {
        WidthBox.Text = preset.Resolution.Width.ToString();
        HeightBox.Text = preset.Resolution.Height.ToString();
        ResolutionError.Text = string.Empty;
        RequestChange(new RenderChange(preset.Resolution, null));
    }

    private void OnSavePreset(object sender, RoutedEventArgs e) => ShowSavePanel();

    private void OnManagePresets(object sender, RoutedEventArgs e) => ShowManagePanel();

    private TextBlock PanelText(string text, bool muted = false, double size = 13) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, FontFamily = (FontFamily)FindResource("FontBody"), FontSize = size,
        Foreground = (Brush)FindResource(muted ? "Muted" : "Text"),
    };

    private void ShowSavePanel()
    {
        if (_engine is null) return;
        var resolution = _engine.Resolution;
        var name = new TextBox { Style = (Style)FindResource("Field"), MaxLength = PresetRules.MaxNameLength + 8, FontFamily = (FontFamily)FindResource("FontBody"), FontSize = 14, Margin = new Thickness(0, 6, 0, 6) };
        var error = PanelText("");
        error.Foreground = (Brush)FindResource("Warn");
        void Save()
        {
            var result = SavePreset(name.Text);
            if (result == PresetError.None) HidePresetPanel();
            else error.Text = PresetErrorText(result, resolution);
        }
        name.KeyDown += (_, e) => { if (e.Key == Key.Enter) Save(); else if (e.Key == Key.Escape) HidePresetPanel(); };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        var save = new Button { Content = "Simpan", Style = (Style)FindResource("ActionButton") };
        save.Click += (_, _) => Save();
        var cancel = new Button { Content = "Batal", Style = (Style)FindResource("ToolButton"), Margin = new Thickness(8, 0, 0, 0) };
        cancel.Click += (_, _) => HidePresetPanel();
        buttons.Children.Add(save);
        buttons.Children.Add(cancel);

        PresetPanelBody.Children.Clear();
        PresetPanelBody.Children.Add(PanelText($"Simpan {resolution.Width} × {resolution.Height} sebagai preset", size: 13));
        PresetPanelBody.Children.Add(name);
        PresetPanelBody.Children.Add(error);
        PresetPanelBody.Children.Add(buttons);
        PresetPanel.Visibility = Visibility.Visible;
        name.Focus();
    }

    private static string PresetErrorText(PresetError error, Resolution resolution) => error switch
    {
        PresetError.NameEmpty => "Nama tidak boleh kosong.",
        PresetError.NameTooLong => $"Nama paling panjang {PresetRules.MaxNameLength} karakter.",
        PresetError.NameInUse => "Nama itu sudah dipakai preset lain.",
        PresetError.ResolutionInUse => $"Resolusi {resolution.Width} × {resolution.Height} sudah ada di preset lain.",
        _ => "",
    };

    /// <summary>Saves the resolution in use as a preset. Returns what was wrong, or None.</summary>
    internal PresetError SavePreset(string? name)
    {
        if (_engine is null) return PresetError.NameEmpty;
        var error = _presets.TryAdd(name, _engine.Resolution, out var catalog);
        if (error != PresetError.None) return error;
        _presets = catalog;
        Persist();
        ShowControls();
        return PresetError.None;
    }

    private void ShowManagePanel()
    {
        PresetPanelBody.Children.Clear();
        PresetPanelBody.Children.Add(PanelText("Preset bawaan tidak bisa dihapus. Menghapus preset tidak mengubah resolusi yang sedang dipakai.", muted: true, size: 12));
        foreach (var preset in _presets.All)
        {
            var row = new DockPanel { Margin = new Thickness(0, 8, 0, 0), LastChildFill = true };
            if (PresetRules.CanDelete(preset))
            {
                var delete = new Button { Content = "Hapus", Style = (Style)FindResource("ToolButton"), Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(8, 3, 8, 3) };
                delete.Click += (_, _) =>
                {
                    if (DeletePreset(preset)) ShowManagePanel();
                };
                DockPanel.SetDock(delete, Dock.Right);
                row.Children.Add(delete);
            }
            else
            {
                var tag = PanelText("bawaan", muted: true, size: 12);
                tag.VerticalAlignment = VerticalAlignment.Center;
                DockPanel.SetDock(tag, Dock.Right);
                row.Children.Add(tag);
            }
            row.Children.Add(PanelText($"{preset.Name}   {preset.Resolution.Width} × {preset.Resolution.Height}"));
            PresetPanelBody.Children.Add(row);
        }
        var done = new Button { Content = "Selesai", Style = (Style)FindResource("ActionButton"), Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        done.Click += (_, _) => HidePresetPanel();
        PresetPanelBody.Children.Add(done);
        PresetPanel.Visibility = Visibility.Visible;
    }

    /// <summary>Asks first, then removes one of the operator's presets. Built-in presets are refused.</summary>
    internal bool DeletePreset(Preset preset)
    {
        if (!PresetRules.CanDelete(preset)) return false;
        if (!Confirm($"Hapus preset \u201C{preset.Name}\u201D? Ini tidak bisa dibatalkan.")) return false;
        if (!_presets.TryRemove(preset, out var catalog)) return false;
        _presets = catalog;
        Persist();
        ShowControls();
        return true;
    }

    private void HidePresetPanel()
    {
        PresetPanel.Visibility = Visibility.Collapsed;
        PresetPanelBody.Children.Clear();
    }

    // ---- page controls ----

    internal PagePreview Preview => PagePreviewView;

    internal string ProfilesDirectory => _context.Paths.ProfilesDirectory;

    internal string LogDirectory => _context.Paths.LogDirectory;

    internal string StatusMessage => StatusText.Text;

    internal RenderEngine? Engine => _engine;

    private void UpdateNavigationState()
    {
        if (_engine is null) return;
        UrlBox.IsEnabled = ReloadButton.IsEnabled = _engine.Active is Rendering.PageTab;
        BackButton.IsEnabled = _engine.CanGoBack;
        ForwardButton.IsEnabled = _engine.CanGoForward;
        if (!UrlBox.IsKeyboardFocusWithin && _engine.CurrentUrl is { Length: > 0 } url) UrlBox.Text = url;
        UpdateDocumentControls();
    }

    private void UpdateViewButtons()
    {
        FitButton.IsChecked = PagePreviewView.View.Mode == ViewMode.Fit;
        ActualButton.IsChecked = PagePreviewView.View.Mode == ViewMode.Actual;
    }

    private void OnBack(object sender, RoutedEventArgs e) => _engine?.GoBack();

    private void OnForward(object sender, RoutedEventArgs e) => _engine?.GoForward();

    private void OnReload(object sender, RoutedEventArgs e) => _engine?.Reload();

    private void OnFit(object sender, RoutedEventArgs e)
    {
        PagePreviewView.ShowFit();
        UpdateViewButtons();
    }

    private void OnActual(object sender, RoutedEventArgs e)
    {
        PagePreviewView.ShowActual();
        UpdateViewButtons();
    }

    private void OnInteract(object sender, RoutedEventArgs e)
    {
        PagePreviewView.Interactive = InteractButton.IsChecked == true;
        if (!PagePreviewView.Interactive) PagePreviewView.ReleaseKeyboard();
    }

    private void OnEnlarge(object sender, RoutedEventArgs e)
    {
        bool enlarged = EnlargeButton.IsChecked == true;
        TabColumn.Width = enlarged ? new GridLength(0) : new GridLength(320);
    }

    // ---- settings windows (the layer over the window that holds Render, Layar, NDI, OMT, Audio and Statistik) ----

    // ---- the window buttons of the top bar (there is no Windows title bar) ----

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximize(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseWindow(object sender, RoutedEventArgs e) => Close();

    // A maximized window with a custom frame is drawn a few pixels beyond the screen edge; pull the content back in.
    private void OnWindowStateChanged()
    {
        bool maximized = WindowState == WindowState.Maximized;
        RootGrid.Margin = maximized ? new Thickness(SystemParameters.WindowResizeBorderThickness.Left + SystemParameters.FixedFrameVerticalBorderWidth) : new Thickness(0);
        MaximizeButton.Content = maximized ? "\uE923" : "\uE922";
        MaximizeButton.ToolTip = maximized ? "Kembalikan" : "Perbesar";
    }

    private UIElement? _modalOpener;

    /// <summary>Saves a picture of the window's controls (not of the page in the preview) to a PNG, for looking at the layout.</summary>
    internal void SaveWindowShot(string path)
    {
        var element = (FrameworkElement)Content;
        int width = (int)element.ActualWidth, height = (int)element.ActualHeight;
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = System.IO.File.Create(path);
        encoder.Save(file);
    }

    /// <summary>Which settings window is open: "render", "screen", "ndi", "omt", "audio", "stats", or null.</summary>
    internal string? OpenModalName { get; private set; }

    internal void OpenModal(string name)
    {
        (UIElement panel, string title) = name switch
        {
            "render" => (RenderPanel, "Render · untuk semua output"),
            "screen" => (ScreenPanel, "Layar penuh"),
            "ndi" => (NdiPanel, "NDI"),
            "omt" => (OmtPanel, "OMT (vMix)"),
            "audio" => (AudioPanel, "Audio"),
            "clicker" => (ClickerPanel, "Tombol clicker"),
            _ => (StatsPanel, "Statistik"),
        };
        CancelClickerRecording();
        _modalOpener ??= Keyboard.FocusedElement as UIElement;
        foreach (var other in new UIElement[] { RenderPanel, ScreenPanel, NdiPanel, OmtPanel, AudioPanel, StatsPanel, ClickerPanel }) other.Visibility = Visibility.Collapsed;
        panel.Visibility = Visibility.Visible;
        ModalTitle.Text = title;
        ModalLayer.Visibility = Visibility.Visible;
        PlaceModalCard(name switch { "screen" => ChipScreenButton, "ndi" => ChipNdiButton, "omt" => ChipOmtButton, _ => null });
        OpenModalName = name == "stats" ? "stats" : name;
        if (name == "stats") UpdateStats();
    }

    /// <summary>The card of Layar, NDI and OMT opens right under the button that was clicked; the others stay at the right edge.</summary>
    private void PlaceModalCard(FrameworkElement? anchor)
    {
        const double edge = 20;
        if (anchor is null)
        {
            ModalCard.HorizontalAlignment = HorizontalAlignment.Right;
            ModalCard.Margin = new Thickness(0, 70, edge, 0);
            return;
        }
        ModalLayer.UpdateLayout();
        var below = anchor.TranslatePoint(new Point(0, anchor.ActualHeight), ModalLayer);
        double left = Math.Clamp(below.X, edge, Math.Max(edge, ModalLayer.ActualWidth - ModalCard.Width - edge));
        ModalCard.HorizontalAlignment = HorizontalAlignment.Left;
        ModalCard.Margin = new Thickness(left, Math.Max(below.Y + 8, 68), 0, 0);
    }

    internal void CloseModal()
    {
        if (OpenModalName is null) return;
        CancelClickerRecording();
        ModalLayer.Visibility = Visibility.Collapsed;
        OpenModalName = null;
        _modalOpener?.Focus();
        _modalOpener = null;
    }

    private void OnOpenRender(object sender, RoutedEventArgs e) => OpenModal("render");

    private void OnOpenScreen(object sender, RoutedEventArgs e) => OpenModal("screen");

    private void OnOpenNdi(object sender, RoutedEventArgs e) => OpenModal("ndi");

    private void OnOpenOmt(object sender, RoutedEventArgs e) => OpenModal("omt");

    private void OnOpenAudio(object sender, RoutedEventArgs e) => OpenModal("audio");

    private void OnOpenStats(object sender, RoutedEventArgs e) => OpenModal("stats");

    private void OnOpenLogFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(LogDirectory);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(LogDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not open the log folder {Path}", LogDirectory);
            MessageBox.Show($"Folder log tidak bisa dibuka:\n{LogDirectory}", "Stagecast", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnModalClose(object sender, RoutedEventArgs e) => CloseModal();

    private void OnModalDim(object sender, MouseButtonEventArgs e) => CloseModal();

    private void OnMore(object sender, RoutedEventArgs e)
    {
        if (_engine is null) return;
        var menu = new ContextMenu { PlacementTarget = MoreButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        menu.Items.Add(new MenuItem { Header = "Zoom halaman (ikut mengubah keluaran)", IsEnabled = false });
        foreach (double zoom in PageZoomLevels)
        {
            var item = new MenuItem { Header = $"{zoom * 100:0}%", IsCheckable = true, IsChecked = Math.Abs(_engine.PageZoom - zoom) < 0.001 };
            item.Click += (_, _) => SetPageZoom(zoom);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private static readonly double[] PageZoomLevels = [0.5, 0.75, 1.0, 1.25, 1.5, 2.0];

    private void ShowZoomLabel()
    {
        double zoom = _engine?.PageZoom ?? 1.0;
        ZoomLabel.Text = Math.Abs(zoom - 1.0) < 0.001 ? "" : $"zoom halaman {zoom * 100:0}%";
    }

    internal void SetPageZoom(double zoom)
    {
        if (_engine is null) return;
        _engine.PageZoom = zoom;
        ShowZoomLabel();
    }

    private PreviewWindow? _detached;

    private void OnDetach(object sender, RoutedEventArgs e)
    {
        if (_detached is not null) { _detached.Activate(); return; }
        PreviewHost.Child = null;
        DetachedNote.Visibility = Visibility.Visible;
        _detached = new PreviewWindow(PagePreviewView);
        _detached.Closed += (_, _) =>
        {
            _detached.Content = null;
            PreviewHost.Child = PagePreviewView;
            DetachedNote.Visibility = Visibility.Collapsed;
            _detached = null;
        };
        _detached.Show();
    }

    /// <summary>Brings the window to the front even when another program has the focus; real keystrokes only reach the active window.</summary>
    internal async Task<bool> BringToFrontAsync()
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        for (int attempt = 0; attempt < 5 && !IsActive; attempt++)
        {
            // Windows only lets the program that has the input focus change the foreground window. A synthetic Alt key press
            // counts as input from this program, which is the usual way around that.
            keybd_event(0x12, 0, 0, UIntPtr.Zero);
            keybd_event(0x12, 0, 2, UIntPtr.Zero);
            Topmost = true;
            SetForegroundWindow(hwnd);
            Activate();
            Topmost = false;
            await Task.Delay(200);
        }
        return IsActive;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

    internal AppConfig ReadConfigFromDisk() => _context.ConfigStore.Load().Config;

    private void Persist()
    {
        var render = _engine is null ? _config.Render : new RenderConfig { Width = _engine.Resolution.Width, Height = _engine.Resolution.Height, Fps = _engine.Fps };
        _config = new AppConfig
        {
            Render = render,
            Output = _outputConfig,
            Audio = _audioConfig,
            Ndi = _ndiConfig,
            Omt = _omtConfig,
            Updates = _updateConfig,
            Clicker = _clickerConfig,
            Presets = _presets.ToEntries(),
            RecentSessions = [.. _recentSessions],
        };
        try
        {
            _context.ConfigStore.Save(_config);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Saving the config failed");
            StatusText.Text = $"Pengaturan tidak bisa disimpan: {ex.Message}";
        }
    }
}
