using System.ComponentModel;
using GameIndex.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;

namespace GameIndex.Views;

public sealed partial class GameCard : UserControl
{
    public static readonly DependencyProperty GameProperty = DependencyProperty.Register(nameof(Game), typeof(GameViewModel), typeof(GameCard),
        new PropertyMetadata(null, (d, e) => ((GameCard)d).OnGameChanged((GameViewModel?)e.OldValue, (GameViewModel?)e.NewValue)));

    public GameViewModel? Game { get => (GameViewModel?)GetValue(GameProperty); set => SetValue(GameProperty, value); }

    /// <summary>Carousel cards slide down when selected; grid cards only get the highlight ring.</summary>
    public static readonly DependencyProperty AnimateDownProperty = DependencyProperty.Register(nameof(AnimateDown), typeof(bool), typeof(GameCard), new PropertyMetadata(true));
    public bool AnimateDown { get => (bool)GetValue(AnimateDownProperty); set => SetValue(AnimateDownProperty, value); }

    /// <summary>Raised on a right click: the game of this card, the card itself and the pointer position inside it.</summary>
    public static event Action<GameViewModel, FrameworkElement, Windows.Foundation.Point>? ContextMenuRequested;

    private const double SelectedOffsetY = 38, SelectedScale = 1.12;
    private Storyboard? _sb;
    private readonly PropertyChangedEventHandler _handler;

    public GameCard()
    {
        InitializeComponent();
        _handler = OnGameProperty;
        PointerEntered += (_, _) => { if (Game?.IsSelected != true) Ring.Opacity = 0.35; };     // hover highlight only, cards never move
        PointerExited += (_, _) => { if (Game?.IsSelected != true) Ring.Opacity = 0; };
        Tapped += (_, _) => Game?.RequestSelect();
        DoubleTapped += (_, _) => Game?.RequestLaunch();
        RightTapped += (_, e) => { if (Game is { } g) { ContextMenuRequested?.Invoke(g, this, e.GetPosition(this)); e.Handled = true; } };
        Loaded += (_, _) => { if (Game is not null) { Game.PropertyChanged -= _handler; Game.PropertyChanged += _handler; Refresh(); Apply(false); } };
        Unloaded += (_, _) => { if (Game is not null) Game.PropertyChanged -= _handler; _sb?.Stop(); };
    }

    private void OnGameChanged(GameViewModel? old, GameViewModel? nw)
    {
        if (old is not null) old.PropertyChanged -= _handler;
        if (nw is not null) nw.PropertyChanged += _handler;
        Refresh();
        Apply(false);   // recycled/new cards snap to their state; only real selection changes animate
    }

    private void OnGameProperty(object? s, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(GameViewModel.IsSelected)) Apply(true);
        else if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName is nameof(GameViewModel.CoverImage) or nameof(GameViewModel.IsFavorite) or nameof(GameViewModel.IsRunning) or nameof(GameViewModel.StatusText))
        { Refresh(); }
    }

    private void Refresh()
    {
        var g = Game;
        if (g is null) return;
        ToolTipService.SetToolTip(Slot, $"{g.Title}  •  {g.PlatformName}");
        FavIcon.Visibility = g.IsFavorite ? Visibility.Visible : Visibility.Collapsed;
        RunDot.Visibility = g.IsRunning ? Visibility.Visible : Visibility.Collapsed;
        Card.Opacity = g.Model.IsInstalled ? 1 : 0.5;
        // every game gets its own colour so icon-less cards are still distinguishable
        var hue = (g.Title.Aggregate(17, (h, c) => unchecked(h * 31 + c)) & 0x7FFFFFFF) % 360;
        var grad = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(1, 1) };
        grad.GradientStops.Add(new GradientStop { Color = FromHue(hue, 0.55, 0.55), Offset = 0 });
        grad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0xFF, 0x11, 0x15, 0x1D), Offset = 1 });
        CoverBorder.Background = grad;

        if (g.CoverImage is { } src)
        {
            // "fit" (default) always shows the whole image with its aspect ratio; "fill" crops it to the card
            var brush = new ImageBrush { ImageSource = src, Stretch = AppHost.Instance.Settings.Current.ArtFit == "fill" ? Stretch.UniformToFill : Stretch.Uniform };
            CoverArt.Background = brush;
            FallbackTitle.Visibility = Visibility.Collapsed; IconImg.Visibility = Visibility.Collapsed; Monogram.Visibility = Visibility.Collapsed;
        }
        else
        {
            CoverArt.Background = null;
            FallbackTitle.Text = g.Title; FallbackTitle.Visibility = Visibility.Visible;
            _ = TintFromIconAsync(g);
            if (g.IconImage is { } icon) { IconImg.Source = icon; SizeIcon(icon as BitmapImage); IconImg.Visibility = Visibility.Visible; Monogram.Visibility = Visibility.Collapsed; }
            else { IconImg.Visibility = Visibility.Collapsed; Monogram.Text = g.Monogram; Monogram.Visibility = Visibility.Visible; }
        }
    }

    /// <summary>A small icon is shown at its own size (never enlarged beyond its native pixels, minimum 48), a large one fits the 100 px box: blurry, blown-up icons do not happen.</summary>
    private void SizeIcon(BitmapImage? bitmap)
    {
        if (bitmap is null) return;
        void Apply()
        {
            if (bitmap.PixelWidth <= 0) return;
            var scale = XamlRoot?.RasterizationScale ?? 1.0;
            IconImg.Width = IconImg.Height = Math.Clamp(Math.Max(bitmap.PixelWidth, bitmap.PixelHeight) / scale, 48, 100);
        }
        if (bitmap.PixelWidth > 0) Apply();
        else { void Opened(object s, RoutedEventArgs e) { bitmap.ImageOpened -= Opened; Apply(); } bitmap.ImageOpened += Opened; }
    }

    /// <summary>Replaces the title-hash colour by the icon's own dominant colour so icon + card look like one piece.</summary>
    private async Task TintFromIconAsync(GameViewModel g)
    {
        var path = g.Model.IconPath;
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        var c = await GameIndex.Services.Platform.AverageColorAsync(path);
        if (c is null || !ReferenceEquals(Game, g) || g.CoverImage is not null) return;          // recycled for another game meanwhile
        var dark = Color.FromArgb(0xFF, 0x11, 0x15, 0x1D);
        var grad = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(1, 1) };
        grad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0xE0, (byte)(c.Value.R * .75), (byte)(c.Value.G * .75), (byte)(c.Value.B * .75)), Offset = 0 });
        grad.GradientStops.Add(new GradientStop { Color = dark, Offset = 1 });
        CoverBorder.Background = grad;
    }

    private static Color FromHue(int hue, double s, double v)
    {
        var c = v * s; var x = c * (1 - Math.Abs(hue / 60.0 % 2 - 1)); var m = v - c;
        (double r, double g, double b) = hue switch { < 60 => (c, x, 0.0), < 120 => (x, c, 0.0), < 180 => (0.0, c, x), < 240 => (0.0, x, c), < 300 => (x, 0.0, c), _ => (c, 0.0, x) };
        return Color.FromArgb(0xE0, (byte)((r + m) * 255), (byte)((g + m) * 255), (byte)((b + m) * 255));
    }

    private void Apply(bool animate)
    {
        var selected = Game?.IsSelected == true;
        var ty = selected && AnimateDown ? SelectedOffsetY : 0;
        var sc = selected ? (AnimateDown ? SelectedScale : 1.04) : 1.0;
        var s = AppHost.Instance.Settings.Current;

        // capture the in-flight value so an interrupted animation never jumps
        var cy = Xf.TranslateY; var cs = Xf.ScaleX; var co = Ring.Opacity;
        _sb?.Stop();
        Xf.TranslateY = cy; Xf.ScaleX = cs; Xf.ScaleY = cs; Ring.Opacity = co;

        if (!animate || !s.AnimationsEnabled)
        {
            Xf.TranslateY = ty; Xf.ScaleX = sc; Xf.ScaleY = sc; Ring.Opacity = selected ? 1 : 0;
            return;
        }
        var ms = 320.0 * 100 / Math.Clamp(s.AnimationSpeedPercent, 25, 400);
        var sb = new Storyboard();
        void Add(DependencyObject target, string prop, double to)
        {
            var a = new DoubleAnimation { To = to, Duration = new Duration(TimeSpan.FromMilliseconds(ms)), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            Storyboard.SetTarget(a, target); Storyboard.SetTargetProperty(a, prop); sb.Children.Add(a);
        }
        Add(Xf, "TranslateY", ty); Add(Xf, "ScaleX", sc); Add(Xf, "ScaleY", sc); Add(Ring, "Opacity", selected ? 1 : 0);
        sb.Completed += (_, _) => { Xf.TranslateY = ty; Xf.ScaleX = sc; Xf.ScaleY = sc; Ring.Opacity = selected ? 1 : 0; sb.Stop(); };
        _sb = sb;
        sb.Begin();
    }
}
