using Avalonia;
using Avalonia.Controls;

namespace DownKyi.Views.Home;

internal partial class WavePoster : AnimatedPoster
{
    private readonly PosterWave _wave = new();

    public WavePoster() : base(40)
    {
        InitializeComponent();
        (IndexContours.Data, IndexSignal.Data) = PosterWave.Rest;
    }

    internal override Canvas Surface => IndexPoster;
    protected override bool IsInteracting => _wave.IsActive;

    internal override void Track(Point? point)
    {
        if (point is { } position) Pluck(position, pressed: false);
        else _wave.Leave();
    }

    internal override bool Press(Point point)
    {
        Pluck(point, pressed: true);
        return false;
    }

    private void Pluck(Point point, bool pressed)
    {
        if (IsPlaying && _wave.TryPluck(point, Seconds, pressed)) AnimateInteraction();
    }

    protected override void ResetInteraction()
    {
        _wave.Reset();
        (IndexContours.Data, IndexSignal.Data) = PosterWave.Rest;
    }

    protected override void DrawFrame()
    {
        (IndexContours.Data, IndexSignal.Data) = _wave.FrameAt(Seconds);
    }
}
