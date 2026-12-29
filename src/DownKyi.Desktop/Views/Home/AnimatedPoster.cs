using System;
using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace DownKyi.Views.Home;

internal abstract class AnimatedPoster : UserControl
{
    private readonly Stopwatch _clock = new();
    private readonly DispatcherTimer _timer = new();
    private readonly double _frameInterval;
    private Visual[] _visibilityPath = [];
    private Action<TimeSpan>? _interactionFrame;
    private double _nextFrame;

    protected AnimatedPoster(int intervalMilliseconds, int interactionRate = 0)
    {
        _frameInterval = interactionRate > 0 ? 1d / interactionRate : 0;
        _timer.Interval = TimeSpan.FromMilliseconds(intervalMilliseconds);
        _timer.Tick += (_, _) => DrawIdleFrame();
    }

    protected double Seconds => _clock.Elapsed.TotalSeconds;
    internal bool IsPlaying => _clock.IsRunning;
    internal abstract Canvas Surface { get; }
    internal abstract void Track(Point? point);
    internal abstract bool Press(Point point);
    protected abstract bool IsInteracting { get; }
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
        _timer.Start();
        DrawIdleFrame();
    }

    private void Pause()
    {
        _timer.Stop();
        _clock.Stop();
        _interactionFrame = null;
        ResetInteraction();
    }

    private void DrawIdleFrame()
    {
        DrawFrame();
        if (IsInteracting) AnimateInteraction();
    }

    protected void AnimateInteraction()
    {
        if (!_timer.IsEnabled || TopLevel.GetTopLevel(this) is not { } parent) return;

        _timer.Stop();
        StartInteraction(parent);
    }

    private void StartInteraction(TopLevel parent)
    {
        _nextFrame = 0;
        var compositor = _frameInterval > 0 ? ElementComposition.GetElementVisual(this)?.Compositor : null;
        Action<TimeSpan>? frame = null;
        Action requestFrame = () =>
        {
            if (frame is not null && _interactionFrame == frame) parent.RequestAnimationFrame(frame);
        };
        frame = Advance;
        _interactionFrame = frame;
        requestFrame();

        void Advance(TimeSpan timestamp)
        {
            if (_interactionFrame != frame) return;
            if (compositor is null || TryBeginFrame(timestamp))
            {
                DrawFrame();
                if (!IsInteracting)
                {
                    _interactionFrame = null;
                    _timer.Start();
                    return;
                }
            }

            if (compositor is null) requestFrame();
            else compositor.RequestCompositionUpdate(requestFrame);
        }
    }

    internal bool TryBeginFrame(TimeSpan timestamp)
    {
        var now = timestamp.TotalSeconds;
        var tolerance = _frameInterval / 8;
        if (now + tolerance < _nextFrame) return false;

        if (now < _nextFrame || now - _nextFrame >= _frameInterval) _nextFrame = now;
        _nextFrame += _frameInterval;
        return true;
    }
}
