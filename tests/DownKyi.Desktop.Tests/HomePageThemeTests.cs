using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DownKyi.Application.Desktop;
using DownKyi.Application.Settings;
using DownKyi.ViewModels;
using DownKyi.Views;
using DownKyi.Views.Home;

namespace DownKyi.Desktop.Tests;

public sealed class HomePageThemeTests
{
    [AvaloniaFact]
    public void RepeatedBlinksReuseTheContourAndClipTogether()
    {
        var eye = new ProjectorEye();
        var half = eye.LidsAt(0.5);
        var closed = eye.LidsAt(0);
        var open = eye.LidsAt(1);

        Assert.NotSame(half.Rings, closed.Rings);
        Assert.NotSame(half.Window, closed.Window);
        Assert.Same(ProjectorEye.OpenEye.Rings, open.Rings);
        Assert.Same(ProjectorEye.OpenEye.Window, open.Window);
        Assert.Same(half.Rings, eye.LidsAt(0.501).Rings);
        Assert.Same(half.Window, eye.LidsAt(0.501).Window);
        Assert.NotSame(half.Window, eye.LidsAt(0.51).Window);
    }

    [AvaloniaFact]
    public void RepeatedBlinksKeepTheGazeStillAndFinishTheShutterAtIdleRate()
    {
        var eye = new ProjectorEye();
        eye.LookAtInput(0, blink: true);
        Assert.Equal(0, eye.At(0.14).Openness);
        Assert.Equal(1, eye.At(0.37).Openness);
        Assert.True(eye.IsAnimating);
        eye.At(0.50);
        Assert.True(eye.IsAnimating);
        eye.At(0.53);
        Assert.False(eye.IsAnimating);

        var settled = eye.At(0.8);
        Assert.Equal(12, settled.X);
        Assert.Equal(21, settled.Y);
        eye.LookAtInput(0.8, blink: true);
        var closed = eye.At(0.94);
        Assert.Equal(0, closed.Openness);
        Assert.True(eye.IsAnimating);
        Assert.Equal(settled.X, closed.X);
        Assert.Equal(settled.Y, closed.Y);
        Assert.Equal(1, eye.At(1.17).Openness);
    }

    [AvaloniaFact]
    public void EyePacesFastDisplaysWithoutHalvingNormalOrSlowRefreshRates()
    {
        foreach (var rate in new[] { 30, 60, 90, 120, 144, 240 })
        {
            var poster = new EyePoster();
            var frames = 0;
            for (var tick = 0; tick < rate; tick++)
            {
                if (poster.TryBeginFrame(TimeSpan.FromSeconds((double)tick / rate))) frames++;
            }

            Assert.InRange(frames, Math.Min(60, rate), Math.Min(62, rate));
        }

        var eye = new EyePoster();
        Assert.True(eye.TryBeginFrame(TimeSpan.Zero));
        Assert.True(eye.TryBeginFrame(TimeSpan.FromMilliseconds(16)));
        Assert.True(eye.TryBeginFrame(TimeSpan.FromMilliseconds(33)));
        Assert.True(eye.TryBeginFrame(TimeSpan.FromSeconds(1)));
        Assert.False(eye.TryBeginFrame(TimeSpan.FromMilliseconds(1008)));
        Assert.True(eye.TryBeginFrame(TimeSpan.FromMilliseconds(1017)));
    }

    [AvaloniaFact]
    public void EyeIgnoresTinyTargetChangesAndRemembersPointerMovementWhileReading()
    {
        var eye = new ProjectorEye();
        Assert.True(eye.Track(new Point(990, 480)));
        eye.At(0.6);
        Assert.False(eye.IsAnimating);
        Assert.False(eye.Track(new Point(970, 485)));
        eye.LookAtInput(0.6, blink: false);
        eye.At(1.2);
        Assert.False(eye.Track(new Point(10, 50)));
        Assert.Equal(12, eye.At(1.69).X, 2);
        eye.At(1.72);
        Assert.True(eye.IsAnimating);
        Assert.True(eye.At(2.3).X < -35);
    }

    [AvaloniaFact]
    public void EyeUsesAnimationFramesOnlyWhileMovingOrBlinking()
    {
        var eye = new ProjectorEye();
        eye.Track(new Point(1024, 12));
        eye.At(0.016);
        Assert.True(eye.IsAnimating);
        eye.At(0.5);
        Assert.False(eye.IsAnimating);

        eye.LookAtInput(0.5, blink: false);
        eye.At(0.516);
        Assert.True(eye.IsAnimating);
        eye.At(1.59);
        Assert.False(eye.IsAnimating);
        eye.At(1.61);
        Assert.True(eye.IsAnimating);
        eye.At(2.2);
        Assert.False(eye.IsAnimating);

        eye.Track(null);
        eye.At(2.216);
        Assert.True(eye.IsAnimating);
        for (var tick = 300; tick < 650; tick++)
        {
            eye.At(tick / 100.0);
            Assert.False(eye.IsAnimating);
        }

        eye.At(6.5);
        Assert.True(eye.IsAnimating);
        Assert.Equal(1, eye.At(6.9).Openness);
        Assert.True(eye.IsAnimating);
        eye.At(7.1);
        Assert.False(eye.IsAnimating);
    }

    [AvaloniaFact]
    public void EyeTracksTheLatestPointerOnRenderAndDiscardsFramesFromBeforeAPause()
    {
        var eye = new EyePoster();
        var window = new Window { Content = eye, Width = 1024, Height = 368 };
        window.Styles.Add(new FluentTheme());
        try
        {
            window.Show();
            window.UpdateLayout();
            Assert.True(eye.IsPlaying);
            var pupil = Assert.IsType<Canvas>(eye.FindControl<Canvas>("IndexGaze"));
            var gaze = Assert.IsType<TranslateTransform>(pupil.RenderTransform);
            eye.Track(new Point(0, 184));
            eye.IsVisible = false;
            eye.IsVisible = true;
            var x = gaze.X;
            var updates = 0;
            gaze.PropertyChanged += (_, e) =>
            {
                if (e.Property == TranslateTransform.XProperty) updates++;
            };
            eye.Track(new Point(0, 184));
            eye.Track(new Point(1024, 184));
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
            Dispatcher.UIThread.RunJobs();
            Assert.True(gaze.X > x);
            Assert.Equal(1, updates);

            eye.IsVisible = false;
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, updates);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ChangingPosterGeometryKeepsTheMeasuredSizeValid()
    {
        var eye = new EyePoster();
        var layer = Assert.IsType<PosterLayer>(eye.FindControl<Control>("IndexContours"));
        layer.Measure(Size.Infinity);
        layer.Arrange(new Rect(layer.DesiredSize));
        layer.Data = ProjectorEye.Lids(0.5).Rings;
        Assert.True(layer.IsMeasureValid);
        Assert.True(layer.IsArrangeValid);
    }

    [AvaloniaFact]
    public Task PupilFollowsThePointerAndBlinksWithoutMovingTheLettering()
    {
        return AvaloniaTestDispatcher.RunAsync(() =>
        {
            var eye = new ProjectorEye();
            eye.Track(new Point(1024, 12));
            var right = eye.At(0.5);
            Assert.InRange(right.X, 42, 44);
            Assert.InRange(right.Y, -18, -14);
            eye.Track(new Point(0, 350));
            var left = eye.At(1);
            Assert.InRange(left.X, -44, -35);
            Assert.InRange(left.Y, 14, 18);
            eye.LookAtInput(1.1, blink: true);
            Assert.Equal(0, eye.At(1.24).Openness, 8);
            var typing = eye.At(1.7);
            Assert.Equal(1, typing.Openness);
            Assert.InRange(typing.Y, 20, 21);
            Assert.True(ProjectorEye.Contains(new Point(305, 184)));
            Assert.False(ProjectorEye.Contains(new Point(140, 8)));
            Assert.False(ProjectorEye.Contains(new Point(512, 460)));
        });
    }

    [AvaloniaFact]
    public Task ActivatingTheEyeFocusesTheUrlWithoutStartingANavigationOrParse()
    {
        return AvaloniaTestDispatcher.RunAsync(() =>
        {
            var application = DesktopTestResources.EnsureProductThemeResources();
            var theme = new FluentTheme();
            application.Styles.Insert(0, theme);
            var requests = new List<AppNavigationRequest>();
            var searches = new List<string>();
            var view = new ViewIndex
            {
                DataContext = new StartupIndexViewModel(
                    new UserApplicationSettings(42, string.Empty, false, false, string.Empty, string.Empty),
                    requests.Add, searches.Add, HomePageTheme.ProjectorEye)
            };
            var window = new Window { Content = view, Width = 1100, Height = 760 };
            try
            {
                window.Show();
                window.UpdateLayout();
                var input = Assert.IsType<TextBox>(view.FindControl<TextBox>("NameInputUrl"));
                var poster = Assert.Single(view.GetVisualDescendants().OfType<EyePoster>()).Surface;
                var button = Assert.IsType<Button>(view.FindControl<Button>("IndexParseButton"));
                var title = poster.Bounds;
                input.Text = "BV1xx411c7mD";
                Assert.True(button.Focus());
                var center = poster.TranslatePoint(new Point(305, 184), window);
                Assert.NotNull(center);
                window.MouseMove(center.Value);
                window.MouseDown(center.Value, MouseButton.Left);
                window.MouseUp(center.Value, MouseButton.Left);
                window.UpdateLayout();
                Assert.True(input.IsFocused);
                Assert.Equal("BV1xx411c7mD", input.Text);
                Assert.Equal(title, poster.Bounds);
                Assert.Empty(requests);
                Assert.Empty(searches);
            }
            finally
            {
                window.Close();
                application.Styles.Remove(theme);
            }
        });
    }

    [AvaloniaFact]
    public Task AutomaticBlinkReopensAndTheRestingGazeStaysInsideTheLens()
    {
        return AvaloniaTestDispatcher.RunAsync(() =>
        {
            var eye = new ProjectorEye();
            for (var tick = 0; tick <= 650; tick++)
            {
                var pose = eye.At(tick / 100.0);
                Assert.InRange(pose.X, -10, 10);
                Assert.InRange(pose.Y, -3.5, 3.5);
                Assert.Equal(1, pose.Openness);
            }

            Assert.Equal(0, eye.At(6.64).Openness, 8);
            Assert.Equal(1, eye.At(6.9).Openness);
        });
    }

    [AvaloniaFact]
    public Task PluckingTheSignalPropagatesAndThenReturnsToTheSlowWave()
    {
        return AvaloniaTestDispatcher.RunAsync(() =>
        {
            var wave = new PosterWave();
            var crest = new Point(613, 306);
            Assert.False(wave.TryPluck(new Point(160, 352), 0, pressed: true));
            Assert.True(wave.TryPluck(crest, 0, pressed: false));
            Assert.True(wave.IsActive);
            Assert.False(wave.TryPluck(crest, 0.3, pressed: false));
            var frame = wave.FrameAt(0.075);
            Assert.NotSame(PosterWave.Rest.Contours, frame.Contours);
            Assert.NotSame(PosterWave.Rest.Signal, frame.Signal);
            Assert.Equal(0, wave.DisplacementAt(613, 0));
            Assert.InRange(wave.DisplacementAt(613, 0.075), -17, -15);
            Assert.Equal(0, wave.DisplacementAt(413, 0.075));
            Assert.InRange(wave.DisplacementAt(613, 0.225), 8, 10);
            Assert.InRange(wave.DisplacementAt(413, 0.28), -12, -9);
            Assert.Equal(wave.DisplacementAt(413, 0.28), wave.DisplacementAt(813, 0.28));
            Assert.True(wave.TryPluck(new Point(613, 360), 0.4, pressed: true));
            Assert.True(wave.IsActive);
            var settled = wave.FrameAt(1.81);
            Assert.NotSame(PosterWave.Rest.Contours, settled.Contours);
            Assert.NotSame(PosterWave.Rest.Signal, settled.Signal);
            Assert.False(wave.IsActive);
            Assert.Equal(0, wave.DisplacementAt(613, 1.81));
        });
    }

    [Fact]
    public void IdleDriftIsSlowPeriodicAndPinnedToThePosterEdges()
    {
        for (var step = 0; step < 120; step++)
        {
            var t = step / 10.0;
            Assert.Equal(0, PosterWave.DriftAt(0, t));
            Assert.Equal(0, PosterWave.DriftAt(1024, t));
            foreach (var x in new[] { 180, 512, 830 })
            {
                var shift = PosterWave.DriftAt(x, t);
                Assert.InRange(shift, -6.875, 6.875);
                Assert.Equal(shift, PosterWave.DriftAt(x, t + 12), 10);
                Assert.InRange(Math.Abs(PosterWave.DriftAt(x, t + 0.1) - shift), 0, 0.36);
            }
        }

        Assert.Equal(-6.875, PosterWave.DriftAt(512, 3), 10);
        Assert.Equal(6.875, PosterWave.DriftAt(512, 9), 10);
        Assert.Equal(-PosterWave.DriftAt(256, 0), PosterWave.DriftAt(768, 0), 10);
    }

    [AvaloniaFact]
    public Task ChangingHomeThemesStopsHiddenPostersAndKeepsTheSearchUsable()
    {
        return AvaloniaTestDispatcher.RunAsync(() =>
        {
            var application = DesktopTestResources.EnsureProductThemeResources();
            var theme = new FluentTheme();
            application.Styles.Insert(0, theme);
            var requests = new List<AppNavigationRequest>();
            var searches = new List<string>();
            var view = new ViewIndex
            {
                DataContext = new StartupIndexViewModel(
                    new UserApplicationSettings(42, string.Empty, false, false, string.Empty, string.Empty),
                    requests.Add, searches.Add, HomePageTheme.Wave)
            };
            var window = new Window { Content = view, Width = 800, Height = 550 };
            try
            {
                window.Show();
                window.UpdateLayout();
                var input = Assert.IsType<TextBox>(view.FindControl<TextBox>("NameInputUrl"));
                var host = Assert.IsType<Decorator>(view.FindControl<Decorator>("PosterHost"));
                var artwork = Assert.IsType<Border>(view.FindControl<Border>("IndexArtwork"));
                var wave = Assert.IsType<WavePoster>(host.Child);
                Assert.False(artwork.IsEffectivelyVisible);
                Assert.True(wave.IsPlaying);
                var signal = Assert.IsType<PosterLayer>(wave.FindControl<PosterLayer>("IndexSignal"));
                Assert.True(input.Focus());
                input.Text = "BV1xx411c7mD";
                var hover = wave.Surface.TranslatePoint(new Point(613, 306), window);
                Assert.NotNull(hover);
                var idle = signal.Data;
                window.MouseMove(hover.Value);
                AvaloniaHeadlessPlatform.ForceRenderTimerTick(3);
                Dispatcher.UIThread.RunJobs();
                Assert.NotSame(idle, signal.Data);

                view.IsVisible = false;
                Assert.False(wave.IsPlaying);
                Assert.Same(PosterWave.Rest.Signal, signal.Data);
                view.IsVisible = true;
                Assert.True(wave.IsPlaying);
                Assert.NotSame(PosterWave.Rest.Signal, signal.Data);
                Assert.True(input.Focus());
                view.HomePageTheme = HomePageTheme.ProjectorEye;
                window.UpdateLayout();
                Assert.False(wave.IsPlaying);
                var eye = Assert.IsType<EyePoster>(host.Child);
                Assert.True(eye.IsPlaying);
                Assert.True(input.IsFocused);
                Assert.Equal("BV1xx411c7mD", input.Text);
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                Assert.Equal("BV1xx411c7mD", Assert.Single(searches));
                Assert.Empty(requests);

                view.HomePageTheme = HomePageTheme.Classic;
                window.UpdateLayout();
                Assert.False(eye.IsPlaying);
                Assert.Null(host.Child);
                Assert.True(artwork.IsEffectivelyVisible);
                Assert.Same(input, view.FindControl<TextBox>("NameInputUrl"));
                Assert.True(input.IsFocused);
            }
            finally
            {
                window.Close();
                application.Styles.Remove(theme);
            }
        });
    }
}
