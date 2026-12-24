using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using DownKyi.Application.Settings;
using DownKyi.Views.Home;

namespace DownKyi.Views;

internal partial class ViewIndex : UserControl
{
    public static readonly StyledProperty<HomePageTheme> HomePageThemeProperty =
        AvaloniaProperty.Register<ViewIndex, HomePageTheme>(nameof(HomePageTheme));

    public HomePageTheme HomePageTheme
    {
        get => GetValue(HomePageThemeProperty);
        set => SetValue(HomePageThemeProperty, value);
    }

    private AnimatedPoster? Poster => PosterHost.Child as AnimatedPoster;

    public ViewIndex()
    {
        InitializeComponent();
        NameInputUrl.TextChanged += (_, _) =>
        {
            if (NameInputUrl.IsFocused && Poster is EyePoster { IsPlaying: true } eye) eye.LookAtInput();
        };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != HomePageThemeProperty) return;

        PosterHost.Child = HomePageTheme switch
        {
            HomePageTheme.ProjectorEye => new EyePoster(),
            HomePageTheme.Wave => new WavePoster(),
            _ => null
        };
        var animated = Poster is not null;
        Classes.Set("poster", animated);
        IndexLayout.ColumnDefinitions[0].Width = new GridLength(animated ? 0 : 64);
        IndexMain.RowDefinitions[0].Height = new GridLength(animated ? 58 : 56);
        IndexSearch.ColumnDefinitions[1].Width = new GridLength(animated ? 144 : 92);
        IndexAccountButton.VerticalAlignment = animated ? VerticalAlignment.Center : VerticalAlignment.Top;
        UpdateLayoutForSize(Bounds.Size);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (Poster is { } poster) poster.Track(e.GetPosition(poster.Surface));
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        Poster?.Track(null);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (Poster is { } poster && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed &&
            poster.Press(e.GetPosition(poster.Surface)))
        {
            NameInputUrl.Focus(NavigationMethod.Pointer);
        }
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        UpdateLayoutForSize(e.NewSize);
    }

    private void UpdateLayoutForSize(Size size)
    {
        if (Poster is not null)
        {
            var margin = Math.Clamp(size.Width * 0.04, 28, 64);
            var compact = size.Height < 650;
            IndexMain.Margin = new Thickness(margin, compact ? 8 : 18, margin, compact ? 20 : 28);
            IndexMain.RowDefinitions[4].Height = new GridLength(compact ? 70 : 86);
            IndexLayout.ColumnDefinitions[1].Width = GridLength.Star;
            IndexLayout.ColumnDefinitions[2].Width = new GridLength(0);
            IndexLayout.RowDefinitions[1].Height = new GridLength(0);
            return;
        }

        IndexMain.Margin = new Thickness(24, 24, 24, 28);
        IndexMain.RowDefinitions[4].Height = new GridLength(104);
        var portrait = size.Width < size.Height * 1.15;
        Classes.Set("portrait", portrait);
        IndexWordmarkLayout.Width = portrait
            ? Math.Clamp(size.Width / size.Height * 640, 400, 680)
            : double.NaN;
        IndexLayout.ColumnDefinitions[1].Width = new GridLength(portrait ? 1 : 2.8, GridUnitType.Star);
        IndexLayout.ColumnDefinitions[2].Width = portrait ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        IndexLayout.RowDefinitions[1].Height = new GridLength(portrait ? Math.Clamp(size.Height * 0.18, 160, 260) : 0);
        Grid.SetColumn(IndexArtwork, portrait ? 1 : 2);
        Grid.SetRow(IndexArtwork, portrait ? 1 : 0);
        IndexArtLayout.ColumnDefinitions[1].Width = new GridLength(portrait ? 180 : 0);
        IndexArtLayout.RowDefinitions[1].Height = new GridLength(portrait ? 0 : 100);
        Grid.SetColumn(IndexArtCaption, portrait ? 1 : 0);
        Grid.SetRow(IndexArtCaption, portrait ? 0 : 1);
        IndexArtCaption.VerticalAlignment = portrait ? VerticalAlignment.Center : VerticalAlignment.Stretch;
    }
}
