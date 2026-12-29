using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace DownKyi.Views.Home;

internal partial class EyePoster : AnimatedPoster
{
    private readonly ProjectorEye _eye = new();
    private readonly TranslateTransform _gaze = new();
    private readonly RotateTransform _bladeRotation = new();
    private double _openness = 1;

    public EyePoster() : base(50, interactionRate: 60)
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
        if (_eye.Track(point)) AnimateInteraction();
    }

    internal void LookAtInput()
    {
        _eye.LookAtInput(Seconds, blink: false);
        AnimateInteraction();
    }

    internal override bool Press(Point point)
    {
        if (!ProjectorEye.Contains(point)) return false;

        _eye.LookAtInput(Seconds, blink: true);
        AnimateInteraction();
        return true;
    }

    protected override void ResetInteraction() => _eye.Track(null);

    protected override void DrawFrame()
    {
        var pose = _eye.At(Seconds);
        _gaze.X = pose.X;
        _gaze.Y = pose.Y;
        _bladeRotation.Angle = pose.Rotation;
        if (Math.Abs(_openness - pose.Openness) < 0.00001) return;
        _openness = pose.Openness;
        (IndexContours.Data, IndexAperture.Clip) = _openness >= 1
            ? ProjectorEye.OpenEye
            : ProjectorEye.Lids(_openness);
    }
}
