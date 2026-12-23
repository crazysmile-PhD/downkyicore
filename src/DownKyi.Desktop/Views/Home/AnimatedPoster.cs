using System;
using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace DownKyi.Views.Home;

internal abstract class AnimatedPoster : UserControl
{
    private readonly Stopwatch _clock = new();
    private readonly DispatcherTimer _timer = new();
    private Visual[] _visibilityPath = [];

    protected AnimatedPoster(int intervalMilliseconds)
    {
        _timer.Interval = TimeSpan.FromMilliseconds(intervalMilliseconds);
        _timer.Tick += (_, _) => DrawFrame();
    }

    protected double Seconds => _clock.Elapsed.TotalSeconds;
    internal bool IsPlaying => _clock.IsRunning;
    internal abstract Canvas Surface { get; }
    internal abstract void Track(Point? point);
    internal abstract bool Press(Point point);
    protected abstract void DrawFrame();
    protected abstract void ResetInteraction();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _visibilityPath = this.GetSelfAndVisualAncestors().ToArray();
        foreach (var visual in _visibilityPath) visual.PropertyChanged += VisibilityChanged;
        UpdatePlayback();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        foreach (var visual in _visibilityPath) visual.PropertyChanged -= VisibilityChanged;
        _visibilityPath = [];
        Pause();
        base.OnDetachedFromVisualTree(e);
    }

    private void VisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty || e.Property == Window.WindowStateProperty) UpdatePlayback();
    }

    private void UpdatePlayback()
    {
        if (Design.IsDesignMode || _visibilityPath.Any(visual =>
                !visual.IsVisible || visual is Window { WindowState: WindowState.Minimized }))
        {
            Pause();
            return;
        }

        if (_clock.IsRunning) return;
        _clock.Start();
        DrawFrame();
        _timer.Start();
    }

    private void Pause()
    {
        _timer.Stop();
        _clock.Stop();
        ResetInteraction();
    }

    protected void AnimateInteraction()
    {
        if (!_timer.IsEnabled || TopLevel.GetTopLevel(this) is not { } parent) return;

        _timer.Stop();
        parent.RequestAnimationFrame(AdvanceInteraction);
    }

    protected virtual bool IsInteracting => false;

    private void AdvanceInteraction(TimeSpan timestamp)
    {
        if (!IsPlaying || _timer.IsEnabled || TopLevel.GetTopLevel(this) is not { } parent) return;

        DrawFrame();
        if (IsInteracting)
        {
            parent.RequestAnimationFrame(AdvanceInteraction);
        }
        else
        {
            _timer.Start();
        }
    }
}
