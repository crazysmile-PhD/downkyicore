using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace DownKyi.Views.Home;

internal partial class EyePoster : AnimatedPoster
{
    private readonly ProjectorEye _eye = new();
    private readonly TranslateTransform _gaze = new();
    private readonly RotateTransform _bladeRotation = new();
    private readonly BitmapCache _openContours = new() { RenderAtScale = 1.5 };

    public EyePoster() : base(50, interactionRate: ProjectorEye.InteractionRate)
    {
        InitializeComponent();
        IndexBlades.Data = ProjectorEye.Blades;
        IndexGaze.RenderTransform = _gaze;
        IndexBlades.RenderTransform = _bladeRotation;
        (IndexContours.Data, IndexAperture.Clip) = ProjectorEye.OpenEye;
    }

    internal override Canvas Surface => IndexPoster;
    protected override bool IsInteracting => _eye.IsAnimating;

    internal override void Track(Point? point)
    {
        if (_eye.Track(point, Seconds)) AnimateInteraction();
    }

    internal void LookAtInput()
    {
        _eye.LookAtInput(Seconds, blink: false);
        AnimateInteraction();
    }

    internal override bool Press(Point point)
    {
        if (!ProjectorEye.Contains(point)) return false;

        var now = Seconds;
        _eye.Track(point, now);
        _eye.LookAtInput(now, blink: true);
        AnimateInteraction();
        return true;
    }

    protected override void ResetInteraction() => _eye.Track(null, Seconds);

    protected override void DrawFrame()
    {
        var pose = _eye.At(Seconds);
        var lids = _eye.LidsAt(pose.Openness);
        if (pose.Openness > 0 && (IsInteracting || pose.X != _gaze.X || pose.Y != _gaze.Y ||
            ProjectorEye.BladeTravel(pose.Rotation - _bladeRotation.Angle) >= 0.25))
        {
            _gaze.X = pose.X;
            _gaze.Y = pose.Y;
            _bladeRotation.Angle = pose.Rotation;
        }

        var cache = _eye.IsTracking && ReferenceEquals(lids.Rings, ProjectorEye.OpenEye.Rings) ? _openContours : null;
        if (IndexContours.CacheMode != cache) IndexContours.CacheMode = cache;
        if (ReferenceEquals(IndexContours.Data, lids.Rings)) return;
        (IndexContours.Data, IndexAperture.Clip) = lids;
    }
}
