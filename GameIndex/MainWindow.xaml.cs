using System.Runtime.InteropServices.WindowsRuntime;
using GameIndex.Core;
using GameIndex.Core.Integrations;
using GameIndex.Core.Models;
using GameIndex.Core.Services;
using GameIndex.Services;
using GameIndex.ViewModels;
using GameIndex.Views;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace GameIndex;

public sealed partial class MainWindow : Window
{
    private const double SlotWidth = 136, CarouselMargin = 28;
    public MainViewModel ViewModel { get; }

    private readonly AppHost _h;
    // The Settings page (large XAML + 14 icon previews + database reads) is only built when it is first opened.
    private SettingsViewModel? _settingsVmBacking;
    private SettingsViewModel SettingsVm => _settingsVmBacking ??= CreateSettingsVm();
    private bool _detailsReady;
    private readonly TrayIcon _tray;
    private readonly GamepadNavigator _pad;
    private bool _exiting, _syncing, _sidebarExpanded;
    private ImageSource? _currentBg;
    private Storyboard? _bgSb;
    private string _lang = "";
    private List<GameViewModel> _quickAll = new();
    private string _typeBuf = "";
    private DateTime _typeAt = DateTime.MinValue;
    private FloatingIcon? _floating;
    private GlobalHotkey _hotkey = null!;
    private string? _hotkeyRegistered, _hotkeyWarning;
    private int _hotkeyAttempts;
    private long _lastToggleTick;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _hotkeyRetry;
    private Windows.Graphics.RectInt32 _normal;
    private bool _animating, _startHidden;
    private string _lastDefaultView = "", _lastArtFit = "";
    private readonly Dictionary<string, Windows.UI.Color> _tints = new();
    private Brush? _defaultFallback;
    private double _heroAspect, _logoAspect;                        // height / width of the hero and of the logo image
    private LogoPosition _logoPos = LogoPosition.Default;
    private readonly SolidColorBrush _solidBase = new(Windows.UI.Color.FromArgb(255, 0x0B, 0x0D, 0x12));

    private string? _pendingCommand;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _jlTimer;

    public MainWindow(AppHost host, bool startHidden, string? initialCommand = null)
    {
        _h = host;
        _pendingCommand = initialCommand;
        ViewModel = new MainViewModel(host, Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());   // must exist before InitializeComponent (x:Bind)
        // The last view the user picked is the one the window opens with: set BEFORE the XAML is built, so Carousel is never shown first and switched afterwards.
        // (Before, this setting was only applied when it CHANGED, which never happens at startup - so every start began in Carousel.)
        ViewModel.ViewMode = Enum.TryParse<ViewMode>(host.Settings.Current.DefaultLibraryView, out var savedView) && Enum.IsDefined(savedView) ? savedView : ViewMode.Carousel;
        InitializeComponent();

        StartupTrace.Mark("MainWindow XAML loaded");
        try { GameViewModel.HeroDecodeWidth = Math.Clamp(Microsoft.UI.Windowing.DisplayArea.Primary.OuterBounds.Width, 1920, 3840); } catch { }

        ExtendsContentIntoTitleBar = true;
        Platform.RoundWindow(this, host.Settings.Current.WindowRoundness);
        _lastDefaultView = host.Settings.Current.DefaultLibraryView; _lastArtFit = host.Settings.Current.ArtFit;
        SetTitleBar(TitleDrag);
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1560, 940));
        AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        var ico = Path.Combine(AppContext.BaseDirectory, "Assets", "GameIndex.ico");
        if (File.Exists(ico)) AppWindow.SetIcon(ico);

        _tray = new TrayIcon(Platform.Hwnd(this));
        _tray.OpenRequested += ShowFromTray;
        _tray.ToggleRequested += () => DispatcherQueue.TryEnqueue(ToggleMain);
        _tray.ToggleIconRequested += () => DispatcherQueue.TryEnqueue(() => { _h.Settings.Current.FloatingIconEnabled = !_h.Settings.Current.FloatingIconEnabled; _h.Settings.Save(); _settingsVmBacking?.Load(); ApplyShell(); });
        _hotkey = new GlobalHotkey(Platform.Hwnd(this));
        _hotkey.Pressed += () => DispatcherQueue.TryEnqueue(() =>
        {
            var now = Environment.TickCount64;
            if (now - _lastToggleTick < 350) return;                      // a bounce or a second event of the same press must not show and hide the window again
            _lastToggleTick = now;
            ToggleMain();
        });
        _defaultFallback = FallbackGradient.Fill;
        GameCard.ContextMenuRequested += ShowGameMenu;                                // carousel and grid cards
        LibraryList.RightTapped += OnListRightTapped;                                 // list rows
        LibraryBanner.RightTapped += OnListRightTapped;                               // banner tiles
        SearchBox.GotFocus += (_, _) => SearchIcon.Foreground = (Brush)Application.Current.Resources["AccentBrush"];
        SearchBox.LostFocus += (_, _) => SearchIcon.Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"];
        _hero = new HeroImages(host.Paths.CacheDir);
        BackgroundHost.SizeChanged += (_, e) =>
        {
            BackgroundHost.Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };      // the hero is drawn larger than the window and cut here
            RelayoutHero();
            LayoutHero();
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, LayoutHero);
            if (_heroShown is null) QueueBackgroundRefresh();               // first layout / nothing shown yet
        };   // re-fit on resize (and once more after the layout pass)
        Sidebar.SizeChanged += (_, _) => LayoutHero();
        InfoPanel.SizeChanged += (_, _) => LayoutHero();
        CarouselScroller.SizeChanged += (_, _) => LayoutHero();
        try
        {
            var logo = Path.Combine(AppContext.BaseDirectory, "Assets", "Brand", "logo.png");
            if (File.Exists(logo)) { var bi = new BitmapImage(new Uri(logo)) { DecodePixelWidth = 256 }; IntroLogo.Source = bi; TitleLogo.Source = bi; }
        }
        catch (Exception ex) { Log.Warn("Brand logo could not be loaded: " + ex.Message); }
        ViewModel.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.DetailsVisibility)) { EnsureDetails(); UpdateOverlayState(); } else if (e.PropertyName is nameof(MainViewModel.ViewMode) or nameof(MainViewModel.InfoVisibility)) LayoutHero(); };
        _tray.ScanRequested += () => DispatcherQueue.TryEnqueue(() => _ = ViewModel.ScanNowAsync());
        _tray.ExitRequested += () => DispatcherQueue.TryEnqueue(() => { _exiting = true; Close(); });

        _pad = new GamepadNavigator(DispatcherQueue);
        _pad.Action += OnPad;

        AppWindow.Closing += (_, e) =>
        {
            if (!_exiting && _h.Settings.Current.KeepRunningInBackground) { e.Cancel = true; HideMain(true); }   // only the window closes; tray, desktop icon and tracking keep running
        };
        AppWindow.Changed += (_, a) =>
        {
            if ((a.DidSizeChange || a.DidPositionChange) && !_animating) RememberNormal();
        };
        Closed += (_, _) => { _floating?.Close(); _hotkey.Dispose(); _pad.Dispose(); _tray.Dispose(); _h.Dispose(); };

        ViewModel.SelectionChanged += OnSelectionChanged;
        ViewModel.Reloaded += SyncControls;
        ViewModel.Reloaded += ScheduleJumpList;
        ViewModel.SelectedUpdated += () => { UpdateBackground(); UpdateArt(); };

        var clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        clock.Tick += (_, _) => ClockText.Text = DateTime.Now.ToString("t", System.Globalization.CultureInfo.CurrentCulture);
        clock.Start();
        ClockText.Text = DateTime.Now.ToString("t", System.Globalization.CultureInfo.CurrentCulture);

        Root.Loaded += async (_, _) =>
        {
            StartupTrace.Mark("Root.Loaded (first frame is being shown)");
            ApplyAppearance();
            StartupTrace.Mark("appearance applied");
            if (_startHidden) { AppWindow.Hide(); AppWindow.MoveAndResize(DefaultRect()); _startHidden = false; }
            else { PlayIntro(); SoundService.PlayStartup(_h.Settings.Current.StartupSound, _h.Settings.Current.SoundsEnabled); }
            ApplyShell();
            if (_h.Paths.Warning is not null) ViewModel.StatusText = _h.Paths.Warning;
            ViewBar.SelectedItem = ViewBar.Items[(int)ViewModel.ViewMode];
            await ViewModel.ReloadAsync();
            StartupTrace.Mark("library from the local database is on screen");
            RequestIntroFade();
            if (_pendingCommand is not null) { var c = _pendingCommand; _pendingCommand = null; RunCommand(c); }
            _h.Artwork.ExeIconProvider = Platform.ExtractExeIconAsync;
            _h.Tracker.Start();                                      // cheap, and session tracking must not miss a launch
            CarouselScroller.Focus(FocusState.Programmatic);
            StartupTrace.Flush();
            _ = StartBackgroundWorkAsync();
        };

        // Started hidden (e.g. with Windows): the window must still be activated once so XAML loads; park it off-screen until Loaded hides it.
        _startHidden = startHidden;
        if (startHidden) AppWindow.Move(new Windows.Graphics.PointInt32(-32000, -32000));
    }

    // ---------- taskbar / single-instance commands ----------
    /// <summary>Called from the pipe server thread (jump-list clicks, second launches).</summary>
    public void HandleCommand(string msg) => DispatcherQueue.TryEnqueue(() => RunCommand(msg));

    private void RunCommand(string msg)
    {
        if (msg == "scan") { _ = ViewModel.ScanNowAsync(); return; }
        if (msg.StartsWith("launch:") && long.TryParse(msg[7..], out var id))
        {
            var v = ViewModel.AllGames.FirstOrDefault(g => g.Id == id);
            if (v is not null) { ViewModel.JumpTo(v); ViewModel.Launch(v); }
            return;
        }
        ShowFromTray();                                     // "show"
    }

    private void ScheduleJumpList()
    {
        if (_jlTimer is null)
        {
            _jlTimer = DispatcherQueue.CreateTimer();
            _jlTimer.Interval = TimeSpan.FromSeconds(3);
            _jlTimer.IsRepeating = false;
            _jlTimer.Tick += (_, _) => UpdateJumpList();
        }
        _jlTimer.Stop(); _jlTimer.Start();                   // debounce: library reloads can come in bursts
    }

    private void UpdateJumpList()
    {
        if (!_h.Settings.Current.TaskbarJumpList) { Taskbar.Clear(); return; }
        var all = ViewModel.AllGames.Where(v => v.Model.IsInstalled).ToList();
        var recent = all.Where(v => v.Model.LastPlayedUtc is not null).Take(6).ToList();
        var favs = all.Where(v => v.IsFavorite && !recent.Contains(v)).Take(6).ToList();
        JumpItem Map(GameViewModel v) => new(v.Title, $"--launch {v.Id}", v.Model.ExePath);
        Taskbar.Update(recent.Select(Map), favs.Select(Map));
    }

    // ---------- appearance ----------
    private string _brandKey = "";

    /// <summary>Tray icon, window/taskbar icon and in-app logo: the built-in design or the user's imported icon.</summary>
    private void ApplyBrandIcon()
    {
        var name = _h.Settings.Current.CustomAppIcon;
        var dir = _h.Paths.CustomIconsDir;
        var custom = !string.IsNullOrEmpty(name) && File.Exists(Path.Combine(dir, name + ".ico"));
        var key = custom ? name : "default";
        if (key == _brandKey) return;
        _brandKey = key;
        var ico = custom ? Path.Combine(dir, name + ".ico") : Path.Combine(AppContext.BaseDirectory, "Assets", "GameIndex.ico");
        var png = custom ? Path.Combine(dir, name + ".png") : Path.Combine(AppContext.BaseDirectory, "Assets", "Brand", "logo.png");
        try
        {
            if (File.Exists(ico)) { AppWindow.SetIcon(ico); _tray.SetIconFromFile(ico); }
            if (File.Exists(png)) { var bi = new BitmapImage(new Uri(png)) { DecodePixelWidth = 256 }; IntroLogo.Source = bi; TitleLogo.Source = bi; }
        }
        catch (Exception ex) { Log.Warn("Could not apply the app icon: " + ex.Message); }
    }

    private void ApplyLanguage()
    {
        var code = _h.Settings.Current.Language;
        if (code == _lang) return;
        _lang = code;
        Loc.SetLanguage(code);
        Loc.Apply(Root);
        if (MoreButton.Flyout is MenuFlyout mf) foreach (var it in mf.Items) if (it is MenuFlyoutItem m) Loc.FixText(m);
        _ = ViewModel.ReloadAsync();           // rebuilds nav labels, status texts, dates and empty-state message
        _settingsVmBacking?.RefreshIntegrations();
        UpdateSidebar();
    }

    private void ApplyAppearance()
    {
        ApplyLanguage();
        ScheduleJumpList();
        var s = _h.Settings.Current;
        if (s.DefaultLibraryView != _lastDefaultView)            // "Default library view" applies immediately
        {
            _lastDefaultView = s.DefaultLibraryView;
            if (Enum.TryParse<ViewMode>(s.DefaultLibraryView, out var vmode)) { ViewModel.ViewMode = vmode; ViewBar.SelectedItem = ViewBar.Items[(int)vmode]; }
        }
        if (s.ArtFit != _lastArtFit) { _lastArtFit = s.ArtFit; _ = ViewModel.ReloadAsync(); }   // cards re-render with the new scaling
        Platform.RoundWindow(this, s.WindowRoundness);
        BackgroundHost.Opacity = s.TransparencyEnabled && s.Backdrop != "None" ? 1 - Math.Clamp(s.MaterialVisibility, 0, 80) / 100.0 : 1.0;
        ThemeService.Apply(s, this, Root);
        DimOverlay.Opacity = Math.Clamp(s.BackgroundDimPercent / 100.0, 0, 0.9);
        UpdateSidebar();
        _tray.Show();                                  // the tray icon is always present (left click = show/hide)
        ApplyBrandIcon();
        ApplyShell();
        _currentBg = null; UpdateBackground(false);
    }

    private void MenuButton_Click(object sender, RoutedEventArgs e)
    {
        _sidebarExpanded = !(_sidebarExpanded || !_h.Settings.Current.SidebarCompact);
        UpdateSidebar();
    }

    private bool SidebarOpen => _sidebarExpanded || !_h.Settings.Current.SidebarCompact;

    /// <summary>Compact sidebar = icons only (no clipped texts), every item explains itself in a tooltip; the ☰ button expands it.</summary>
    private void UpdateSidebar()
    {
        var open = SidebarOpen;
        Sidebar.Width = open ? 236 : 72;
        ViewModel.SidebarExpanded = open;                      // nav items hide labels / turn headers into dividers
        foreach (var (btn, text, tip) in new[] { (AddButton, AddText, "Add Game"), (ScanButton, ScanText, "Scan for games"), (SettingsButton, SettingsText, "Settings") })
        {
            text.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            btn.HorizontalContentAlignment = open ? HorizontalAlignment.Left : HorizontalAlignment.Center;
            btn.Padding = open ? new Thickness(14, 0, 14, 0) : new Thickness(0);
            ToolTipService.SetToolTip(btn, Loc.T(tip));
        }
        ToolTipService.SetToolTip(MenuButton, Loc.T(open ? "Collapse menu" : "Expand menu"));
    }

    private void ShowFromTray() => DispatcherQueue.TryEnqueue(() => ShowMain(true));

    // ---------- show / hide with animation, hotkey, floating icon ----------
    // ---------- right-click menu on a game (all four views) ----------
    private void OnListRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        for (var el = e.OriginalSource as DependencyObject; el is not null; el = VisualTreeHelper.GetParent(el))
            if (el is FrameworkElement { DataContext: GameViewModel game } fe) { ShowGameMenu(game, fe, e.GetPosition(fe)); e.Handled = true; return; }
    }

    /// <summary>The same actions as the buttons and the three-dot menu, on the game that was right-clicked (it is selected first, so every handler acts on exactly this game).</summary>
    private void ShowGameMenu(GameViewModel game, FrameworkElement anchor, Windows.Foundation.Point position)
    {
        game.RequestSelect();
        var m = new MenuFlyout { MenuFlyoutPresenterStyle = (Style)Application.Current.Resources["GlassMenuStyle"] };
        MenuFlyoutItem Item(string text, string glyph, RoutedEventHandler click, bool enabled = true)
        {
            var i = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph }, IsEnabled = enabled };
            i.Click += click;
            return i;
        }
        var folder = game.Model.InstallDir;
        m.Items.Add(Item(Loc.T("Play"), "\uE768", Play_Click));
        m.Items.Add(Item(Loc.T("Game Details"), "\uE946", Details_Click));
        m.Items.Add(Item(Loc.T("Achievements"), "\uE734", Achievements_Click));
        m.Items.Add(Item(Loc.T("Installed DLCs"), "\uE7B8", Dlc_Click));
        m.Items.Add(new MenuFlyoutSeparator());
        m.Items.Add(Item(Loc.T("Open Installation Folder"), "\uE838", OpenFolder_Click, !string.IsNullOrEmpty(folder) && Directory.Exists(folder)));
        m.Items.Add(Item(game.FavoriteLabel, game.IsFavorite ? "\uEB52" : "\uEB51", Favorite_Click));
        m.Items.Add(Item(Loc.T("Refresh Information"), "\uE72C", Refresh_Click, !game.IsManual));
        m.Items.Add(Item(Loc.T("Edit Game"), "\uE70F", Edit_Click));
        m.Items.Add(new MenuFlyoutSeparator());
        m.Items.Add(Item(Loc.T("Remove from Library"), "\uE74D", Remove_Click));
        m.ShowAt(anchor, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = position });
    }

    private void ApplyHotkey(GameIndex.Core.Settings.AppSettings s)
    {
        var wanted = s.HotkeyEnabled ? s.Hotkey : null;
        if (wanted is null) { _hotkey.Unregister(); _hotkeyRegistered = null; StopHotkeyRetry(); ClearHotkeyWarning(); return; }
        if (wanted == _hotkeyRegistered) return;
        TryRegisterHotkey(wanted, fresh: true);
    }

    private void TryRegisterHotkey(string wanted, bool fresh)
    {
        if (fresh) { _hotkeyAttempts = 0; ClearHotkeyWarning(); }
        _hotkey.Unregister(); _hotkeyRegistered = null;
        if (_hotkey.Register(wanted)) { _hotkeyRegistered = wanted; StopHotkeyRetry(); ClearHotkeyWarning(); return; }
        _hotkeyAttempts++;
        // The first failure is very often just the previous GameIndex that is still closing. Say nothing yet and try again; report it only when it persists.
        if (_hotkeyAttempts >= 2 && _hotkeyWarning is null)
        {
            _hotkeyWarning = _hotkey.LastError == 1409
                ? Loc.F("Hotkey {0} is already used by another program.", wanted)
                : Loc.F("Hotkey {0} could not be registered (Windows error {1}).", wanted, _hotkey.LastError);
            ViewModel.StatusText = _hotkeyWarning;
        }
        _hotkeyRetry ??= CreateHotkeyRetryTimer();
        _hotkeyRetry.Stop();
        _hotkeyRetry.Interval = _hotkeyAttempts < 2 ? TimeSpan.FromMilliseconds(1200) : TimeSpan.FromSeconds(30);   // a real conflict is re-checked every 30 s, so the warning disappears when it is resolved
        _hotkeyRetry.Start();
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer CreateHotkeyRetryTimer()
    {
        var t = DispatcherQueue.CreateTimer();
        t.IsRepeating = false;
        t.Tick += (_, _) =>
        {
            var s = _h.Settings.Current;
            if (s.HotkeyEnabled && !string.IsNullOrEmpty(s.Hotkey) && s.Hotkey != _hotkeyRegistered) TryRegisterHotkey(s.Hotkey, fresh: false);
        };
        return t;
    }

    private void StopHotkeyRetry() => _hotkeyRetry?.Stop();

    /// <summary>The warning is removed the moment it is no longer true (conflict gone, shortcut changed or switched off) - and only if it is still what the status line shows.</summary>
    private void ClearHotkeyWarning()
    {
        if (_hotkeyWarning is null) return;
        if (ViewModel.StatusText == _hotkeyWarning) ViewModel.StatusText = "";
        _hotkeyWarning = null;
    }

    private void ApplyShell()
    {
        var s = _h.Settings.Current;

        ApplyHotkey(s);

        if (s.FloatingIconEnabled)
        {
            if (_floating is null)
            {
                try
                {
                    _floating = new FloatingIcon(s, (x, y) => { s.FloatingX = x; s.FloatingY = y; _h.Settings.Save(); });
                    _floating.Clicked += () => DispatcherQueue.TryEnqueue(() => { if (AppWindow.IsVisible && Platform.IsForeground(this)) HideMain(true); else ShowMain(true); });
                    _floating.ScanRequested += () => DispatcherQueue.TryEnqueue(() => _ = ViewModel.ScanNowAsync());
                    _floating.HideIconRequested += () => DispatcherQueue.TryEnqueue(() => { s.FloatingIconEnabled = false; _h.Settings.Save(); _settingsVmBacking?.Load(); ApplyShell(); });
                    _floating.ExitRequested += () => DispatcherQueue.TryEnqueue(() => { _exiting = true; Close(); });
                }
                catch (Exception ex)
                {
                    Log.Error("Could not create the floating desktop icon", ex);
                    ViewModel.StatusText = Loc.T("The floating desktop icon could not be created (see Logs).");
                    _floating = null;
                }
            }
            if (_floating is not null)
            {
                _floating.ApplySettings();
                if (AppWindow.IsVisible && s.FloatingHideWhenOpen) _floating.HideIcon();
                else if (!_floating.IsShown) _floating.ShowIcon();      // never activates, so it cannot steal focus from a game or stream
            }
        }
        else if (_floating is not null) { var f = _floating; _floating = null; f.Close(); }
        _tray.IconVisible = _floating?.IsShown == true;
    }

    private Windows.Graphics.RectInt32 DefaultRect()
    {
        var wa = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Primary).WorkArea;
        int w = Math.Min(1560, (int)(wa.Width * 0.92)), h = Math.Min(940, (int)(wa.Height * 0.92));
        return new(wa.X + (wa.Width - w) / 2, wa.Y + (wa.Height - h) / 2, w, h);
    }

    private void RememberNormal()
    {
        if (AppWindow.IsVisible && AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored } && AppWindow.Position.X > -30000)
            _normal = new(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height);
    }

    private Windows.Graphics.RectInt32 TargetRect()
    {
        if (_normal.Width > 300 && _normal.Height > 200 &&
            Microsoft.UI.Windowing.DisplayArea.GetFromPoint(new Windows.Graphics.PointInt32(_normal.X + _normal.Width / 2, _normal.Y + _normal.Height / 2), Microsoft.UI.Windowing.DisplayAreaFallback.None) is not null)
            return _normal;
        return DefaultRect();
    }

    private void ToggleMain()
    {
        if (_animating) return;
        if (AppWindow.IsVisible && Platform.IsForeground(this)) HideMain(true); else ShowMain(true);
    }

    private void ShowMain(bool animate)
    {
        if (_animating) return;
        var presenter = AppWindow.Presenter as OverlappedPresenter;
        if (presenter?.State == OverlappedPresenterState.Minimized) presenter.Restore();
        if (AppWindow.IsVisible) { Activate(); Platform.Foreground(this); return; }       // already open: just bring it to the front

        var s = _h.Settings.Current;
        SoundService.Play("open", s.SoundsEnabled);
        var maximized = presenter?.State == OverlappedPresenterState.Maximized;
        if (!maximized) AppWindow.MoveAndResize(TargetRect());                              // size/position are restored while the window is still hidden
        if (animate && s.AnimationsEnabled)
        {
            // The window never changes size while animating (that caused the lag and a stray small frame): it appears at full size, fully transparent,
            // then fades in while the content eases in from slightly smaller / lower.
            Root.Opacity = 0; RootXf.ScaleX = RootXf.ScaleY = 0.97; RootXf.TranslateY = 16;
            AppWindow.Show(); Activate(); Platform.Foreground(this);
            AnimateWindow(opening: true, done: null);
        }
        else { AppWindow.Show(); Activate(); Platform.Foreground(this); }
        if (s.FloatingHideWhenOpen) _floating?.HideIcon();
        _tray.IconVisible = _floating?.IsShown == true;
    }

    private void HideMain(bool animate)
    {
        if (_animating || !AppWindow.IsVisible) return;
        var s = _h.Settings.Current;
        RememberNormal();
        SoundService.Play("close", s.SoundsEnabled);
        if (s.FloatingIconEnabled) _floating?.ShowIcon();
        _tray.IconVisible = _floating?.IsShown == true;

        var maximized = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };
        if (!maximized && animate && s.AnimationsEnabled)
            AnimateWindow(opening: false, done: () => AppWindow.Hide());
        else AppWindow.Hide();
    }

    /// <summary>
    /// Open/close as a Storyboard (opacity + scale + slide): these run on the compositor thread, so they stay smooth even while the UI thread is busy,
    /// and the whole tree is cached as one bitmap during the animation so a heavy page (Settings) is not re-rendered every frame.
    /// </summary>
    private void AnimateWindow(bool opening, Action? done)
    {
        _animating = true;
        var ms = (opening ? 260.0 : 170.0) * 100 / Math.Clamp(_h.Settings.Current.AnimationSpeedPercent, 25, 400);
        var sb = new Storyboard();
        void Add(DependencyObject target, string prop, double from, double to)
        {
            var a = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
            {
                From = from, To = to, Duration = new Duration(TimeSpan.FromMilliseconds(ms)),
                EasingFunction = new CubicEase { EasingMode = opening ? EasingMode.EaseOut : EasingMode.EaseIn }
            };
            Storyboard.SetTarget(a, target); Storyboard.SetTargetProperty(a, prop); sb.Children.Add(a);
        }
        Add(Root, "Opacity", opening ? 0 : 1, opening ? 1 : 0);
        Add(RootXf, "ScaleX", opening ? 0.97 : 1, opening ? 1 : 0.97); Add(RootXf, "ScaleY", opening ? 0.97 : 1, opening ? 1 : 0.97);
        Add(RootXf, "TranslateY", opening ? 16 : 0, opening ? 0 : 12);

        var finished = false;
        void Finish()
        {
            if (finished) return;
            finished = true;
            try { sb.Stop(); } catch { }
            done?.Invoke();                                    // closing: hide the window first ...
            Root.CacheMode = null;                             // ... then reset everything for the next open
            Root.Opacity = 1; RootXf.ScaleX = RootXf.ScaleY = 1; RootXf.TranslateY = 0;
            _animating = false;
            if (opening) RememberNormal();
        }
        Root.CacheMode = new BitmapCache();
        sb.Completed += (_, _) => Finish();
        var guard = DispatcherQueue.CreateTimer();             // safety net: never leave the window half-animated
        guard.Interval = TimeSpan.FromMilliseconds(ms + 800); guard.IsRepeating = false;
        guard.Tick += (_, _) => { guard.Stop(); Finish(); };
        sb.Begin(); guard.Start();
    }

    // ---------- background cross-fade ----------
    // ---------- background: the hero picture, sharp, covering the window ----------
    private HeroImages _hero = null!;
    private string? _heroShown;                              // the hero on screen
    private HeroProfile? _heroProfile;                       // its size and where its detail is
    private int _heroDecodeWidth;                            // pixel width of the bitmap that is on screen
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _resizeTimer, _preloadTimer;

    private double PixelsPerUnit => BackgroundHost.XamlRoot?.RasterizationScale ?? 1.0;

    private static void ApplyHeroLayout(Image img, HeroPlacement p)
    {
        img.Stretch = Stretch.Fill;                                                       // the element already has the picture's own proportions
        img.HorizontalAlignment = HorizontalAlignment.Left; img.VerticalAlignment = VerticalAlignment.Top;
        img.Width = p.Width; img.Height = p.Height;
        img.Margin = new Thickness(-p.OffsetX, -p.OffsetY, 0, 0);                         // BackgroundHost clips to the window
    }

    private static void ResetLayout(Image img)
    {
        img.Stretch = Stretch.UniformToFill; img.HorizontalAlignment = HorizontalAlignment.Stretch; img.VerticalAlignment = VerticalAlignment.Stretch;
        img.Width = double.NaN; img.Height = double.NaN; img.Margin = new Thickness(0);
    }

    private static void CopyLayout(Image from, Image to)
    {
        to.Stretch = from.Stretch; to.HorizontalAlignment = from.HorizontalAlignment; to.VerticalAlignment = from.VerticalAlignment;
        to.Width = from.Width; to.Height = from.Height; to.Margin = from.Margin;
    }

    /// <summary>Completes when the bitmap is decoded (or has failed / after 4 s).</summary>
    private static async Task<bool> OpenedAsync(BitmapImage bitmap)
    {
        if (bitmap.PixelWidth > 0) return true;
        var tcs = new TaskCompletionSource<bool>();
        void Detach() { bitmap.ImageOpened -= Opened; bitmap.ImageFailed -= Failed; }
        void Opened(object s, RoutedEventArgs e) { Detach(); tcs.TrySetResult(true); }
        void Failed(object s, ExceptionRoutedEventArgs e) { Detach(); tcs.TrySetResult(false); }
        bitmap.ImageOpened += Opened; bitmap.ImageFailed += Failed;
        if (bitmap.PixelWidth > 0) { Detach(); return true; }
        if (await Task.WhenAny(tcs.Task, Task.Delay(4000)) != tcs.Task) { Detach(); return false; }
        return tcs.Task.Result;
    }

    /// <summary>The window changed shape: the same bitmap is simply placed again (GPU scaling, no decoding). Only if the window became much larger is it decoded wider.</summary>
    private void RelayoutHero()
    {
        if (_heroProfile is null || _heroShown is null) return;
        double w = BackgroundHost.ActualWidth, h = BackgroundHost.ActualHeight;
        if (w < 64 || h < 64) return;
        var p = HeroBackdrop.Place(_heroProfile, w, h);
        ApplyHeroLayout(BgA, p);
        if (_bgSb is not null) ApplyHeroLayout(BgB, p);
        LayoutHero();
        if (HeroBackdrop.DecodeWidth(_heroProfile, p, PixelsPerUnit) > _heroDecodeWidth * 1.25) QueueBackgroundRefresh(forceReload: true);
    }

    private void QueueBackgroundRefresh(bool forceReload = false)
    {
        if (_resizeTimer is null)
        {
            _resizeTimer = DispatcherQueue.CreateTimer();
            _resizeTimer.IsRepeating = false;
            _resizeTimer.Tick += (_, _) => { _resizeTimer!.Stop(); UpdateBackground(false); };
        }
        if (forceReload) _heroShown = null;                   // next UpdateBackground decodes again at the new size
        _resizeTimer.Stop();
        _resizeTimer.Interval = TimeSpan.FromMilliseconds(forceReload ? 250 : 60);
        _resizeTimer.Start();
    }

    /// <summary>The game next to the selected one is decoded in advance (in the background), so moving the selection shows its background immediately.</summary>
    private void SchedulePreload()
    {
        if (_preloadTimer is null)
        {
            _preloadTimer = DispatcherQueue.CreateTimer();
            _preloadTimer.IsRepeating = false;
            _preloadTimer.Interval = TimeSpan.FromMilliseconds(350);
            _preloadTimer.Tick += (_, _) => { _preloadTimer!.Stop(); PreloadNeighbors(); };
        }
        _preloadTimer.Stop(); _preloadTimer.Start();
    }

    private async void PreloadNeighbors()
    {
        var sel = ViewModel.Selected; var games = ViewModel.Games;
        double w = BackgroundHost.ActualWidth, h = BackgroundHost.ActualHeight;
        if (sel is null || w < 64 || h < 64) return;
        var index = games.IndexOf(sel);
        if (index < 0) return;
        foreach (var j in new[] { index + 1, index - 1 })
        {
            if (j < 0 || j >= games.Count || !games[j].HasHero) continue;
            var neighbour = games[j]; var path = neighbour.Model.BackgroundPath!;
            var profile = await _hero.GetProfileAsync(path);
            if (profile is null || !ReferenceEquals(ViewModel.Selected, sel)) return;                    // the selection moved on: stop preparing for the old one
            _hero.GetImage(path, HeroBackdrop.DecodeWidth(profile, HeroBackdrop.Place(profile, w, h), PixelsPerUnit));
            _ = neighbour.LoadLogoPlacementAsync();
        }
    }

    /// <summary>Selected game or window changed: show the right background. Everything slow happens off the UI thread; a result that arrives after a newer request is dropped.</summary>
    private async void UpdateBackground(bool animate = true)
    {
        var sel = ViewModel.Selected;
        var heroPath = sel is not null && sel.HasHero ? sel.Model.BackgroundPath : null;
        var token = ++_bgToken;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        ImageSource? src; HeroPlacement? placement = null; HeroProfile? profile = null;
        if (heroPath is not null)
        {
            double w = BackgroundHost.ActualWidth, h = BackgroundHost.ActualHeight;
            if (w < 64 || h < 64) return;                                  // layout not ready: the first SizeChanged asks again
            if (heroPath == _heroShown && _heroProfile is not null) { RelayoutHero(); return; }
            profile = await _hero.GetProfileAsync(heroPath);
            if (token != _bgToken) return;
            if (profile is not null)
            {
                placement = HeroBackdrop.Place(profile, w, h);
                var decodeWidth = HeroBackdrop.DecodeWidth(profile, placement.Value, PixelsPerUnit);
                var bitmap = _hero.TryGetReady(heroPath, decodeWidth);
                if (bitmap is null)
                {
                    if (_heroShown is not null) { await Task.Delay(70); if (token != _bgToken) return; }      // browsing quickly: decode only the game the selection settles on
                    bitmap = _hero.GetImage(heroPath, decodeWidth);
                    if (!await OpenedAsync(bitmap)) { _hero.Forget(heroPath); bitmap = null; }
                    if (token != _bgToken) return;
                }
                if (bitmap is not null) { src = bitmap; _heroDecodeWidth = decodeWidth; }
                else { src = sel!.BackgroundImage; placement = null; profile = null; }                        // could not decode wide: the game's own small bitmap, centred
            }
            else { src = sel!.BackgroundImage; }
        }
        else
        {
            src = null;
            var custom = _h.Settings.Current.CustomBackgroundImage;
            if (!string.IsNullOrEmpty(custom) && File.Exists(custom)) src = new BitmapImage(new Uri(custom)) { DecodePixelWidth = 1920 };
        }

        if (ReferenceEquals(src, _currentBg) && placement is null) return;
        _currentBg = src;
        _heroShown = profile is not null ? heroPath : null; _heroProfile = profile; _heroAspect = profile?.Aspect ?? (heroPath is not null ? 1240.0 / 3840.0 : 0);
        if (heroPath is not null && sel is not null) SchedulePreload();
        LayoutHero();
        Log.Info($"Background of '{sel?.Title}' ready {clock.ElapsedMilliseconds} ms after the selection (profile + decode, off the UI thread){(animate ? "" : " [resize]")}");

        void Lay(Image img) { if (placement is { } p) ApplyHeroLayout(img, p); else ResetLayout(img); }
        if (_bgSb is not null) { _bgSb.Stop(); if (BgB.Source is not null) { BgA.Source = BgB.Source; CopyLayout(BgB, BgA); } BgB.Opacity = 0; BgA.Opacity = 1; }
        if (!animate || !_h.Settings.Current.AnimationsEnabled) { Lay(BgA); BgA.Source = src; BgA.Opacity = 1; BgB.Source = null; BgB.Opacity = 0; return; }

        var ms = 380.0 * 100 / Math.Clamp(_h.Settings.Current.AnimationSpeedPercent, 25, 400);
        var sb = new Storyboard();
        var fade = new DoubleAnimation { Duration = new Duration(TimeSpan.FromMilliseconds(ms)), EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseInOut } };
        if (src is null) { fade.To = 0; Storyboard.SetTarget(fade, BgA); }
        else { Lay(BgB); BgB.Source = src; BgB.Opacity = 0; fade.To = 1; Storyboard.SetTarget(fade, BgB); }
        Storyboard.SetTargetProperty(fade, "Opacity");
        sb.Children.Add(fade);
        sb.Completed += (_, _) =>
        {
            sb.Stop();
            Lay(BgA); BgA.Source = src; BgA.Opacity = 1; BgB.Source = null; BgB.Opacity = 0;
            if (ReferenceEquals(_bgSb, sb)) _bgSb = null;
        };
        _bgSb = sb;
        sb.Begin();
    }

    // ---------- startup animation ----------
    private Storyboard? _introSb, _introSpin;

    private void PlayIntro()
    {
        if (!_h.Settings.Current.IntroAnimation) return;
        try { PlayIntroCore(); }
        catch (Exception ex)
        {
            Log.Error("Startup animation failed; skipping it", ex);
            FinishIntro();                                    // an animation problem must never leave the cover on screen
        }
    }

    private void PlayIntroCore()
    {
        IntroOverlay.Visibility = Visibility.Visible; IntroOverlay.Opacity = 1;
        _introClock = System.Diagnostics.Stopwatch.StartNew();
        // The cover goes as soon as the library is on screen (RequestIntroFade) - never later than needed. Watchdog: whatever happens, it is gone after 15 seconds.
        var guard = DispatcherQueue.CreateTimer();
        guard.Interval = TimeSpan.FromSeconds(15); guard.IsRepeating = false;
        guard.Tick += (_, _) => { guard.Stop(); if (IntroOverlay.Visibility == Visibility.Visible) FinishIntro(); };
        guard.Start();
        var main = new Storyboard(); var spin = new Storyboard();
        void Add(Storyboard sb, DependencyObject t, string prop, double from, double to, double begin, double seconds, EasingFunctionBase? ease = null, bool dependent = false, bool forever = false)
        {
            var a = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
            {
                From = from, To = to, BeginTime = TimeSpan.FromSeconds(begin), Duration = new Duration(TimeSpan.FromSeconds(seconds)),
                EasingFunction = ease, EnableDependentAnimation = dependent
            };
            if (forever) a.RepeatBehavior = RepeatBehavior.Forever;
            Storyboard.SetTarget(a, t); Storyboard.SetTargetProperty(a, prop); sb.Children.Add(a);
        }
        var outCubic = new CubicEase { EasingMode = EasingMode.EaseOut };
        var back = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 };
        Add(main, IntroOrb, "Opacity", 0, 1, 0.05, 0.6, outCubic);
        Add(main, IntroOrbXf, "ScaleX", 0.5, 1, 0.05, 0.9, back); Add(main, IntroOrbXf, "ScaleY", 0.5, 1, 0.05, 0.9, back);
        Add(main, IntroTitle, "Opacity", 0, 1, 0.55, 0.7, outCubic);
        Add(main, IntroTitleXf, "TranslateY", 14, 0, 0.55, 0.7, outCubic);
        Add(main, IntroTitleXf, "ScaleX", 1.15, 1, 0.55, 1.2, outCubic); Add(main, IntroTitleXf, "ScaleY", 1.15, 1, 0.55, 1.2, outCubic);
        Add(main, IntroSub, "Opacity", 0, 0.85, 1.1, 0.6, outCubic);
        Add(main, IntroBar, "Width", 0, 260, 0.3, 1.35, new CubicEase { EasingMode = EasingMode.EaseInOut }, dependent: true);
        Add(spin, IntroRing1Xf, "Angle", 0, 360, 0, 7, null, false, true);
        Add(spin, IntroRing2Xf, "Angle", 360, 0, 0, 11, null, false, true);
        _introSb = main; _introSpin = spin;
        spin.Begin(); main.Begin();
    }

    /// <summary>
    /// Everything that is not needed to show the library: scanning platforms, refreshing playtime/artwork over the network, the daily backup.
    /// It starts after the first frame, lets the UI settle for a moment, and runs with low disk priority so it never competes with the window.
    /// </summary>
    private async Task StartBackgroundWorkAsync()
    {
        try
        {
            await Task.Delay(1500);
            _ = Task.Run(async () =>                                                                 // what was loaded, signed or not, from the internet or not -> startup.log; unsigned files are opened early next time
            {
                await Task.Delay(2500);
                var unsigned = StartupTrace.Diagnose(AppContext.BaseDirectory);
                try
                {
                    var file = Path.Combine(_h.Paths.CacheDir, "prewarm.txt");
                    Directory.CreateDirectory(_h.Paths.CacheDir);
                    File.WriteAllLines(file, unsigned);
                }
                catch { }
            });
            await Task.Run(() => { StartupTrace.Measure("daily backup check", () => _h.Db.AutoBackup(_h.Settings.Current.BackupDirectory)); });
            _h.Discovery.StartBackground();
            _ = _h.Info.RefreshStaleAsync(forceStats: true).ContinueWith(_ => StartupTrace.Mark("background refresh pass finished (playtime, sizes, artwork)"), TaskScheduler.Default)
                .ContinueWith(_ => StartupTrace.Flush(), TaskScheduler.Default);
            StartupTrace.Mark("background work started");
        }
        catch (Exception ex) { Log.Warn("Background start failed: " + ex.Message); }
    }

    private System.Diagnostics.Stopwatch? _introClock;
    private bool _introFading;

    /// <summary>
    /// Called when the library is on screen. The cover stays for a short moment of branding (0.9 s since it appeared) and not a millisecond longer:
    /// on a fast start it is gone at once, on a slow one it simply stays until the app is really ready - it never adds a fixed wait.
    /// </summary>
    private void RequestIntroFade()
    {
        if (_introFading || IntroOverlay.Visibility != Visibility.Visible) return;
        _introFading = true;
        var wait = Math.Max(0.0, 0.9 - (_introClock?.Elapsed.TotalSeconds ?? 1.0));
        var t = DispatcherQueue.CreateTimer();
        t.Interval = TimeSpan.FromSeconds(Math.Max(0.01, wait)); t.IsRepeating = false;
        t.Tick += (_, _) =>
        {
            t.Stop();
            var fade = new Storyboard();
            var a = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation { To = 0, Duration = new Duration(TimeSpan.FromSeconds(0.35)), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
            Storyboard.SetTarget(a, IntroOverlay); Storyboard.SetTargetProperty(a, "Opacity"); fade.Children.Add(a);
            fade.Completed += (_, _) => { StartupTrace.Mark("startup cover gone"); FinishIntro(); };
            fade.Begin();
        };
        t.Start();
    }

    private SettingsViewModel CreateSettingsVm()
    {
        var vm = StartupTrace.Measure("Settings view model + page built (first open)", () =>
        {
            var created = new SettingsViewModel(_h, ApplyAppearance);
            created.ResetIconRequested += () => { _floating?.ResetPosition(); _h.Settings.Save(); };
            SettingsHost.Initialize(created, this, ViewModel, () => HideSettings());
            return created;
        });
        return vm;
    }

    private void EnsureDetails()
    {
        if (_detailsReady || ViewModel.DetailsVisibility != Visibility.Visible) return;
        _detailsReady = true;
        StartupTrace.Measure("Details page built (first open)", () => DetailsHost.Initialize(ViewModel));
    }

    private void FinishIntro()
    {
        try { _introSb?.Stop(); _introSpin?.Stop(); } catch { }
        _introSb = _introSpin = null;
        IntroOverlay.Opacity = 1;
        IntroOverlay.Visibility = Visibility.Collapsed;
    }

    private void Intro_Tapped(object sender, TappedRoutedEventArgs e) => FinishIntro();           // click to skip

    // ---------- hero + logo: one continuous picture, never cropped ----------
    private int _bgToken;                                   // bumped whenever the background changes: late results (decoded images, edge colours) of an earlier game are dropped

    private async Task RefreshLogoPlacementAsync(GameViewModel sel)
    {
        await sel.LoadLogoPlacementAsync();
        if (ReferenceEquals(ViewModel.Selected, sel)) { _logoPos = sel.CachedLogoPlacement; LayoutHero(); }
    }

    private void UpdateLogo(GameViewModel? sel)
    {
        var logo = sel is not null && sel.HasHero ? sel.LogoImage : null;     // the logo belongs on its hero
        BgLogo.Source = logo;
        _logoPos = sel?.CachedLogoPlacement ?? LogoPosition.Default;          // never blocks: Steam's logo position is read from disk in the background the first time
        _logoAspect = 0;
        if (logo is BitmapImage lb)
        {
            if (lb.PixelWidth > 0) _logoAspect = (double)lb.PixelHeight / lb.PixelWidth;
            else
            {
                void Opened(object s, RoutedEventArgs e)
                {
                    lb.ImageOpened -= Opened;
                    if (!ReferenceEquals(BgLogo.Source, lb)) return;      // another game was selected meanwhile
                    _logoAspect = (double)lb.PixelHeight / lb.PixelWidth; LayoutHero();
                }
                lb.ImageOpened += Opened;
            }
        }
        LayoutHero();
        if (sel is not null && sel.HasHero && !sel.LogoPlacementKnown) _ = RefreshLogoPlacementAsync(sel);
    }

    /// <summary>The background itself needs no layout work (it is one bitmap of the window's size); only the logo is placed.</summary>
    private void LayoutHero()
    {
        double w = BackgroundHost.ActualWidth, hostH = BackgroundHost.ActualHeight;
        if (_heroAspect <= 0 || w <= 0 || hostH <= 0) { BgLogo.Visibility = Visibility.Collapsed; return; }
        LayoutLogo(w, hostH, w);
    }

    /// <summary>
    /// The logo is sized and placed from the real layout: right of the navigation, below the carousel (including the lifted selected card), above the title.
    /// Steam's pinned position decides left/centre and top/middle/bottom inside that area; its width becomes an upper bound, never a fixed size.
    /// </summary>
    private void LayoutLogo(double w, double hostH, double heroW)
    {
        if (BgLogo.Source is null || _logoAspect <= 0 || ViewModel.ViewMode != ViewMode.Carousel || InfoPanel.Visibility != Visibility.Visible) { BgLogo.Visibility = Visibility.Collapsed; return; }
        try
        {
            var info = InfoPanel.TransformToVisual(BackgroundHost).TransformPoint(new Windows.Foundation.Point(0, 0));
            var scroller = CarouselScroller.TransformToVisual(BackgroundHost).TransformPoint(new Windows.Foundation.Point(0, CarouselScroller.ActualHeight));
            var sidebarRight = Sidebar.TransformToVisual(BackgroundHost).TransformPoint(new Windows.Foundation.Point(Sidebar.ActualWidth, 0)).X;
            double areaL = Math.Max(info.X, sidebarRight + 16), areaR = w - 40, areaT = scroller.Y + 12, areaB = info.Y - 16;
            double areaW = areaR - areaL, areaH = areaB - areaT;
            if (areaW < 160 || areaH < 70) { BgLogo.Visibility = Visibility.Collapsed; return; }

            double maxW = Math.Min(areaW * 0.5, 560), maxH = Math.Min(areaH, Math.Min(hostH * 0.26, 260));
            double dw = Math.Min(maxW, heroW * Math.Clamp(_logoPos.WidthPct, 10, 100) / 100), dh = dw * _logoAspect;
            if (dh > maxH) { dh = maxH; dw = dh / _logoAspect; }          // the logo keeps its own proportions

            var pin = (_logoPos.Pinned ?? "BottomLeft").ToLowerInvariant();
            var x = areaL + (pin.EndsWith("left") ? 0 : (areaW - dw) / 2);
            var y = pin.StartsWith("upper") ? areaT : pin.StartsWith("center") ? areaT + (areaH - dh) / 2 : areaB - dh;
            BgLogo.Width = dw; BgLogo.Height = dh; BgLogo.Margin = new Thickness(x, y, 0, 0);
            BgLogo.Visibility = Visibility.Visible;
        }
        catch { BgLogo.Visibility = Visibility.Collapsed; }              // layout not ready yet: the next SizeChanged places it
    }

    private void UpdateArt()
    {
        var sel = ViewModel.Selected;
        var art = sel is not null && !sel.HasHero ? sel.ArtworkImage : null;
        UpdateLogo(sel);
        if (sel is null || art is null)
        {
            BgArtHost.Visibility = Visibility.Collapsed; BgArt.Source = null;
            if (sel is not null) FallbackGradient.Fill = _solidBase;      // a wide hero is shown: plain dark base, so the hero's fade ends in exactly this colour
            else ResetTint();
            return;
        }
        BgArt.Source = art;
        if (art is Microsoft.UI.Xaml.Media.Imaging.BitmapImage bi)
        {
            if (bi.PixelWidth > 0) FitArt(bi);
            else { void Opened(object s, RoutedEventArgs e) { bi.ImageOpened -= Opened; FitArt(bi); } bi.ImageOpened += Opened; }
        }
        BgArtHost.Visibility = Visibility.Visible;
        _ = ApplyTintAsync(sel);
    }

    /// <summary>Shows the image at (at most) its own resolution: small icons stay crisp instead of being blown up and blurry.</summary>
    private void FitArt(Microsoft.UI.Xaml.Media.Imaging.BitmapImage bi)
    {
        var scale = Root.XamlRoot?.RasterizationScale ?? 1.0;
        double w = bi.PixelWidth / scale, h = bi.PixelHeight / scale;
        var longest = Math.Max(w, h);
        var target = Math.Clamp(longest, 96, 256);                  // never enlarged beyond its native size (a 256 px icon stays sharp); big covers are reduced
        var k = target / longest;
        BgArt.Width = Math.Max(48, w * k); BgArt.Height = Math.Max(48, h * k);
    }

    private static Windows.UI.Color Mix(Windows.UI.Color a, Windows.UI.Color b, double t) =>
        Windows.UI.Color.FromArgb(255, (byte)(a.R * t + b.R * (1 - t)), (byte)(a.G * t + b.G * (1 - t)), (byte)(a.B * t + b.B * (1 - t)));

    /// <summary>Tints the window background with the artwork's dominant colour so icon/cover art sits in a matching scene.</summary>
    private async Task ApplyTintAsync(GameViewModel sel)
    {
        var path = sel.Model.BackgroundPath ?? sel.Model.CoverPath ?? sel.Model.IconPath;
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) { ResetTint(); return; }
        if (!_tints.TryGetValue(path, out var c))
        {
            var r = await Platform.AverageColorAsync(path);
            if (r is null) { ResetTint(); return; }
            c = r.Value; _tints[path] = c;
        }
        if (!ReferenceEquals(ViewModel.Selected, sel)) return;   // selection changed while decoding
        var bg = Windows.UI.Color.FromArgb(255, 0x0B, 0x0D, 0x12);
        var grad = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0.1, 0), EndPoint = new Windows.Foundation.Point(0.9, 1) };
        grad.GradientStops.Add(new GradientStop { Color = Mix(c, bg, 0.50), Offset = 0 });
        grad.GradientStops.Add(new GradientStop { Color = Mix(c, bg, 0.22), Offset = 0.55 });
        grad.GradientStops.Add(new GradientStop { Color = bg, Offset = 1 });
        FallbackGradient.Fill = grad;
        BgArtHost.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0x40, c.R, c.G, c.B));
    }

    private void ResetTint()
    {
        if (_defaultFallback is not null) FallbackGradient.Fill = _defaultFallback;
        BgArtHost.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0x22, 255, 255, 255));
    }

    private long _lastInfoId = -1;
    private Storyboard? _infoSb;

    private void AnimateInfo()
    {
        if (!_h.Settings.Current.AnimationsEnabled) return;
        _infoSb?.Stop();
        InfoPanel.Opacity = 0; InfoXf.TranslateY = 16;
        var sb = new Storyboard();
        void Add(DependencyObject t, string prop, double to)
        {
            var a = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation { To = to, Duration = new Duration(TimeSpan.FromMilliseconds(280)), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            Storyboard.SetTarget(a, t); Storyboard.SetTargetProperty(a, prop); sb.Children.Add(a);
        }
        Add(InfoPanel, "Opacity", 1); Add(InfoXf, "TranslateY", 0);
        sb.Completed += (_, _) => { InfoPanel.Opacity = 1; InfoXf.TranslateY = 0; sb.Stop(); };
        _infoSb = sb; sb.Begin();
    }

    private void OnSelectionChanged()
    {
        if (ViewModel.Selected is { } cur && cur.Id != _lastInfoId) { _lastInfoId = cur.Id; AnimateInfo(); }
        UpdateBackground();
        UpdateArt();
        CenterSelected();
        _syncing = true;
        LibraryGrid.SelectedItem = ViewModel.Selected;
        LibraryList.SelectedItem = ViewModel.Selected;
        LibraryBanner.SelectedItem = ViewModel.Selected;
        _syncing = false;
        if (ViewModel.Selected is not null && LibraryList.Visibility == Visibility.Visible) LibraryList.ScrollIntoView(ViewModel.Selected);
        if (ViewModel.Selected is not null && LibraryGrid.Visibility == Visibility.Visible) LibraryGrid.ScrollIntoView(ViewModel.Selected);
        if (ViewModel.Selected is not null && LibraryBanner.Visibility == Visibility.Visible) LibraryBanner.ScrollIntoView(ViewModel.Selected);
    }

    /// <summary>Slots have a fixed width, so the target scroll offset is computed directly (no layout dependency).</summary>
    private void CenterSelected()
    {
        var i = ViewModel.SelectedIndex;
        if (i < 0 || CarouselScroller.ViewportWidth <= 0) return;
        var target = CarouselMargin + i * SlotWidth + SlotWidth / 2 - CarouselScroller.ViewportWidth / 2;
        CarouselScroller.ChangeView(Math.Max(0, target), null, null, !_h.Settings.Current.AnimationsEnabled);
    }

    private void SyncControls()
    {
        _syncing = true;
        if (!ViewModel.PlatformOptions.Contains(ViewModel.PlatformFilter)) ViewModel.PlatformFilter = ViewModel.PlatformOptions[0];
        if (!ViewModel.CategoryOptions.Contains(ViewModel.CategoryFilter)) ViewModel.CategoryFilter = ViewModel.CategoryOptions[0];
        PlatformCombo.SelectedItem = ViewModel.PlatformFilter;
        CategoryCombo.SelectedItem = ViewModel.CategoryFilter;
        NavList.SelectedItem = ViewModel.NavItems.FirstOrDefault(n => n.Key == ViewModel.Section);
        _syncing = false;
        _settingsVmBacking?.RefreshIntegrations();
    }

    // ---------- toolbar / nav ----------
    private void NavList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || NavList.SelectedItem is not NavItem n) return;
        HideSettings();
        ViewModel.Section = n.Key;
    }
    private void PlatformCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (!_syncing && PlatformCombo.SelectedItem is string s) ViewModel.PlatformFilter = s; }
    private void CategoryCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (!_syncing && CategoryCombo.SelectedItem is string s) ViewModel.CategoryFilter = s; }
    private void ViewBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var i = sender.Items.IndexOf(sender.SelectedItem);
        if (i < 0) return;
        ViewModel.ViewMode = (ViewMode)i;
        var name = ViewModel.ViewMode.ToString();                    // remembered for the next start (same setting as "Default library view")
        var settings = _h.Settings.Current;
        if (settings.DefaultLibraryView != name) { settings.DefaultLibraryView = name; _lastDefaultView = name; _h.Settings.Save(); }
        DispatcherQueue.TryEnqueue(CenterSelected);
    }
    private void LibraryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;
        if (e.AddedItems.FirstOrDefault() is GameViewModel v) ViewModel.Select(v);
    }
    private void Library_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e) { if (ReferenceEquals(sender, LibraryList) || ReferenceEquals(sender, LibraryBanner)) ViewModel.Launch(); }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.CloseDetails(); CloseQuick();
        var vm = SettingsVm;                                  // built on first use
        SettingsHost.Visibility = Visibility.Visible; vm.Load();
        UpdateOverlayState();
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => Loc.Apply(SettingsHost));
    }

    private void HideSettings() { SettingsHost.Visibility = Visibility.Collapsed; UpdateOverlayState(); }

    /// <summary>While Settings or Game Details cover the window, the library views underneath are switched off completely (no hidden rendering = no fps drops).</summary>
    private void UpdateOverlayState()
    {
        var covered = SettingsHost.Visibility == Visibility.Visible || ViewModel.DetailsVisibility == Visibility.Visible;
        var wanted = covered ? Visibility.Collapsed : Visibility.Visible;
        if (LibraryHost.Visibility == wanted) return;
        LibraryHost.Visibility = wanted;
        if (!covered) DispatcherQueue.TryEnqueue(CenterSelected);
    }

    private void ScanButton_Click(object sender, RoutedEventArgs e) => _ = ViewModel.ScanNowAsync();
    private async void AddButton_Click(object sender, RoutedEventArgs e) => await ShowEditDialogAsync(null, null);

    // ---------- carousel interaction ----------
    private void Carousel_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var delta = e.GetCurrentPoint(CarouselScroller).Properties.MouseWheelDelta;
        if (delta == 0) return;
        ViewModel.Move(delta > 0 ? -1 : 1);
        e.Handled = true;
    }

    private bool OverlayOpen => ViewModel.DetailsVisibility == Visibility.Visible || SettingsHost.Visibility == Visibility.Visible || QuickHost.Visibility == Visibility.Visible;

    private void Root_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var focus = FocusManager.GetFocusedElement(Root.XamlRoot);
        var typing = focus is TextBox or PasswordBox or NumberBox or ComboBox or ColorPicker;
        var onButton = focus is Button or ToggleSwitch or CheckBox;

        var ctrl = CtrlDown();
        if (e.Key == VirtualKey.Escape) { GoBack(); e.Handled = true; return; }
        if (ctrl && e.Key == VirtualKey.K) { if (QuickHost.Visibility == Visibility.Visible) CloseQuick(); else OpenQuick(); e.Handled = true; return; }
        if (typing || OverlayOpen) return;

        switch (e.Key)
        {
            case VirtualKey.Left when !FocusInInfo(focus):  ViewModel.Move(-1); e.Handled = true; break;
            case VirtualKey.Right when !FocusInInfo(focus): ViewModel.Move(1); e.Handled = true; break;
            case VirtualKey.Down when ViewModel.ViewMode == ViewMode.Carousel && !FocusInInfo(focus): PlayButton.Focus(FocusState.Keyboard); e.Handled = true; break;
            case VirtualKey.Up when FocusInInfo(focus): CarouselScroller.Focus(FocusState.Keyboard); e.Handled = true; break;
            case VirtualKey.Enter when !onButton: ViewModel.Launch(); e.Handled = true; break;
            case VirtualKey.PageUp: ViewModel.Move(-10); e.Handled = true; break;
            case VirtualKey.PageDown: ViewModel.Move(10); e.Handled = true; break;
            case VirtualKey.Home when !FocusInInfo(focus): ViewModel.MoveToEdge(false); e.Handled = true; break;
            case VirtualKey.End when !FocusInInfo(focus): ViewModel.MoveToEdge(true); e.Handled = true; break;
            case VirtualKey.F when Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down):
                SearchBox.Focus(FocusState.Keyboard); e.Handled = true; break;
            default:
                // type-ahead: press letters/digits to jump to a game by its first characters
                var k = (int)e.Key;
                if (!ctrl && (k is >= 65 and <= 90 || k is >= 48 and <= 57)) { TypeAhead((char)k); e.Handled = true; }
                break;
        }
    }

    private static bool CtrlDown() =>
        Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private void TypeAhead(char c)
    {
        var now = DateTime.UtcNow;
        if ((now - _typeAt).TotalMilliseconds > 900) _typeBuf = "";
        _typeAt = now;
        _typeBuf += c;
        if (!ViewModel.JumpToPrefix(_typeBuf) && _typeBuf.Length > 1) { _typeBuf = c.ToString(); ViewModel.JumpToPrefix(_typeBuf); }
        // (the typed letters are not shown anywhere: the status line is for messages, not for echoing the keyboard)
    }

    // ---------- quick switcher ----------
    private void QuickButton_Click(object sender, RoutedEventArgs e) => OpenQuick();

    private void OpenQuick()
    {
        HideSettings(); ViewModel.CloseDetails();
        _quickAll = ViewModel.AllGames.ToList();
        QuickHost.Visibility = Visibility.Visible;
        QuickBox.Text = "";
        FilterQuick("");
        DispatcherQueue.TryEnqueue(() => { Loc.Apply(QuickHost); QuickBox.Focus(FocusState.Programmatic); });
    }

    private void CloseQuick()
    {
        QuickHost.Visibility = Visibility.Collapsed;
        CarouselScroller.Focus(FocusState.Programmatic);
    }

    private static int QuickRank(string title, string q)
    {
        if (q.Length == 0) return 3;
        if (title.StartsWith(q, StringComparison.CurrentCultureIgnoreCase)) return 0;
        if (title.Contains(q, StringComparison.CurrentCultureIgnoreCase)) return 1;
        var i = 0;                                                  // subsequence match: "gtv" finds "Grand Theft Auto V"
        foreach (var ch in title) if (i < q.Length && char.ToLowerInvariant(ch) == char.ToLowerInvariant(q[i])) i++;
        return i == q.Length ? 2 : -1;
    }

    private void FilterQuick(string text)
    {
        var q = text.Trim();
        var list = _quickAll.Select(g => (g, r: QuickRank(g.Title, q))).Where(x => x.r >= 0).OrderBy(x => x.r).Select(x => x.g).Take(60).ToList();
        QuickList.ItemsSource = list;
        if (list.Count > 0) QuickList.SelectedIndex = 0;
    }

    private void QuickBox_TextChanged(object sender, TextChangedEventArgs e) => FilterQuick(QuickBox.Text);

    private void QuickBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var count = (QuickList.ItemsSource as List<GameViewModel>)?.Count ?? 0;
        switch (e.Key)
        {
            case VirtualKey.Down: if (count > 0) QuickList.SelectedIndex = Math.Min(count - 1, QuickList.SelectedIndex + 1); QuickList.ScrollIntoView(QuickList.SelectedItem); e.Handled = true; break;
            case VirtualKey.Up: if (count > 0) QuickList.SelectedIndex = Math.Max(0, QuickList.SelectedIndex - 1); QuickList.ScrollIntoView(QuickList.SelectedItem); e.Handled = true; break;
            case VirtualKey.Enter: QuickChoose(QuickList.SelectedItem as GameViewModel, CtrlDown()); e.Handled = true; break;
        }
    }

    private void QuickList_ItemClick(object sender, ItemClickEventArgs e) => QuickChoose(e.ClickedItem as GameViewModel, false);
    private void QuickHost_Tapped(object sender, TappedRoutedEventArgs e) => CloseQuick();
    private void QuickPanel_Tapped(object sender, TappedRoutedEventArgs e) => e.Handled = true;

    private void QuickChoose(GameViewModel? v, bool play)
    {
        if (v is null) return;
        CloseQuick();
        ViewModel.JumpTo(v);
        if (play) ViewModel.Launch(v);
    }

    private bool FocusInInfo(object? focus) => focus is DependencyObject d && VisualTreeHelperContains(InfoPanel, d);
    private static bool VisualTreeHelperContains(DependencyObject root, DependencyObject node)
    {
        for (var n = node; n is not null; n = VisualTreeHelper.GetParent(n)) if (ReferenceEquals(n, root)) return true;
        return false;
    }

    private void GoBack()
    {
        if (QuickHost.Visibility == Visibility.Visible) CloseQuick();
        else if (SettingsHost.Visibility == Visibility.Visible) HideSettings();
        else if (ViewModel.DetailsVisibility == Visibility.Visible) ViewModel.CloseDetails();
        else if (!string.IsNullOrEmpty(ViewModel.SearchText)) ViewModel.SearchText = "";
        else if (ViewModel.Section != "home") ViewModel.Section = "home";
        SyncControls();
    }

    private void OnPad(PadAction a)
    {
        if (!IsActive()) return;
        switch (a)
        {
            case PadAction.Left when !OverlayOpen: ViewModel.Move(-1); break;
            case PadAction.Right when !OverlayOpen: ViewModel.Move(1); break;
            case PadAction.PageLeft when !OverlayOpen: ViewModel.Move(-10); break;
            case PadAction.PageRight when !OverlayOpen: ViewModel.Move(10); break;
            case PadAction.Down when !OverlayOpen: PlayButton.Focus(FocusState.Keyboard); break;
            case PadAction.Up when !OverlayOpen: CarouselScroller.Focus(FocusState.Keyboard); break;
            case PadAction.Accept when !OverlayOpen: ViewModel.Launch(); break;
            case PadAction.Favorite when !OverlayOpen: _ = ViewModel.ToggleFavoriteAsync(); break;
            case PadAction.Back: GoBack(); break;
        }
    }
    private bool IsActive() => Root.XamlRoot is not null && Visible;

    // ---------- info panel actions ----------
    private void Play_Click(object sender, RoutedEventArgs e) => ViewModel.Launch();
    private async void Details_Click(object sender, RoutedEventArgs e) { await ViewModel.OpenDetailsAsync(); DetailsHost.SelectTab(0); DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => Loc.Apply(DetailsHost)); }
    private async void Achievements_Click(object sender, RoutedEventArgs e) { await ViewModel.OpenDetailsAsync(); DetailsHost.SelectTab(1); DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => Loc.Apply(DetailsHost)); }
    private async void Dlc_Click(object sender, RoutedEventArgs e) { await ViewModel.OpenDetailsAsync(); DetailsHost.SelectTab(2); DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => Loc.Apply(DetailsHost)); }
    private void OpenFolder_Click(object sender, RoutedEventArgs e) => ViewModel.OpenFolder();
    private async void Favorite_Click(object sender, RoutedEventArgs e) => await ViewModel.ToggleFavoriteAsync();
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await ViewModel.RefreshAsync();
    private async void Edit_Click(object sender, RoutedEventArgs e) { if (ViewModel.Selected is { } v) await ShowEditDialogAsync(v.Model, null); }
    private async void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Selected is not { } v) return;
        var dlg = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, Title = Loc.F("Remove {0}?", v.Title),
            Content = Loc.T(v.IsManual ? "The game is removed from GameIndex (its files are not touched). Playtime history for it is deleted."
                                       : "The game is removed from GameIndex (its files are not touched). It will come back on the next scan while it is still installed."),
            PrimaryButtonText = Loc.T("Remove"), CloseButtonText = Loc.T("Cancel"), DefaultButton = ContentDialogButton.Close
        };
        if (await dlg.ShowAsync() == ContentDialogResult.Primary) await ViewModel.RemoveAsync(v);
    }

    // ---------- add / edit / drag & drop ----------
    public async Task ShowEditDialogAsync(Game? existing, string? prefillExe)
    {
        var dlg = new GameEditDialog(this, existing, prefillExe, _h.Db.GetCategories()) { XamlRoot = Root.XamlRoot };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary || dlg.Result is not { } g) return;
        if (existing is null) { var id = await ViewModel.AddManualAsync(g, dlg.CoverFile, dlg.BackgroundFile); ViewModel.Select(ViewModel.Games.FirstOrDefault(v => v.Id == id)); }
        else await ViewModel.SaveEditAsync(g, dlg.CoverFile, dlg.BackgroundFile);
    }

    private void Root_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems)) { e.AcceptedOperation = DataPackageOperation.Copy; e.DragUIOverride.Caption = "Add game"; }
    }

    private async void Root_Drop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var items = await e.DataView.GetStorageItemsAsync();
        foreach (var f in items.OfType<Windows.Storage.StorageFile>().Where(f => f.FileType.Equals(".exe", StringComparison.OrdinalIgnoreCase)))
            await ShowEditDialogAsync(null, f.Path);
    }
}
