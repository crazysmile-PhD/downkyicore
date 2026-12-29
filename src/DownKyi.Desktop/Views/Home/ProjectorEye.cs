using System;
using Avalonia;
using Avalonia.Media;

namespace DownKyi.Views.Home;

internal sealed class ProjectorEye
{
    internal readonly record struct Pose(double X, double Y, double Rotation, double Openness);

    private const int BladeCount = 28;
    private const double BladeRadius = 84;
    private const double ShutterDuration = 0.56;
    private const double GazeTolerance = 0.5;
    private const int LidSteps = 256;
    private readonly (StreamGeometry Rings, StreamGeometry Window)?[] _lids = new (StreamGeometry, StreamGeometry)?[LidSteps];
    private Point? _pointerTarget;
    private double _start = -10;
    private double _readUntil;
    private double _nextBlink = 6.5;
    private double _previous;
    private double _x = 10;
    private double _y;

    internal static readonly StreamGeometry Blades = BuildBlades();
    internal static readonly (StreamGeometry Rings, StreamGeometry Window) OpenEye = Lids(1);
    internal bool IsAnimating { get; private set; }

    internal static bool Contains(Point position)
    {
        var dx = (position.X - 305) / 174;
        var dy = (position.Y - 184) / 178;
        return (dx * dx) + (dy * dy) <= 1;
    }

    internal bool Track(Point? position)
    {
        if (position is null && _pointerTarget is null) return false;

        _pointerTarget = position is { } point
            ? new Point(44 * Math.Tanh((point.X - 305) / 230), 18 * Math.Tanh((point.Y - 184) / 136))
            : null;
        return _previous >= _readUntil && (_pointerTarget is not { } target || IsMovingTo(target.X, target.Y));
    }

    private bool IsMovingTo(double x, double y) =>
        Math.Abs(x - _x) > GazeTolerance || Math.Abs(y - _y) > GazeTolerance;

    internal static double BladeTravel(double degrees) => BladeRadius * Math.Abs(degrees) * Math.PI / 180;

    internal void LookAtInput(double seconds, bool blink)
    {
        _readUntil = seconds + 1.1;
        if (blink && seconds - _start > 0.45) Blink(seconds);
    }

    internal Pose At(double seconds)
    {
        if (seconds >= _nextBlink) Blink(seconds);
        var elapsed = seconds - _start;
        var open = elapsed < 0.13 ? 1 - Ease(elapsed / 0.13) : Ease((elapsed - 0.155) / 0.21);
        var phase = Math.Tau * seconds / 12;
        double tx, ty;
        if (seconds < _readUntil)
        {
            tx = 12;
            ty = 21;
        }
        else if (_pointerTarget is { } target)
        {
            tx = target.X;
            ty = target.Y;
        }
        else
        {
            tx = 10 * Math.Cos(phase);
            ty = 3.5 * Math.Sin(2 * phase);
        }

        var follow = 1 - Math.Exp(-12 * Math.Max(0, seconds - _previous));
        _previous = seconds;
        _x += (tx - _x) * follow;
        _y += (ty - _y) * follow;
        if (seconds < _readUntil && Math.Abs(tx - _x) < 0.01 && Math.Abs(ty - _y) < 0.01)
        {
            _x = tx;
            _y = ty;
        }
        var shutter = (Ease(elapsed / ShutterDuration) - 1) * (720d / BladeCount);
        IsAnimating = BladeTravel(shutter) > GazeTolerance || IsMovingTo(tx, ty);
        var rotation = (4 * Math.Sin(phase)) + (_x * 0.12) + shutter;
        return new Pose(_x, _y, rotation, open);
    }

    private void Blink(double seconds)
    {
        _start = seconds;
        _nextBlink = seconds + 7.8;
    }

    private static double Ease(double t)
    {
        t = Math.Clamp(t, 0, 1);
        return t * t * (3 - (2 * t));
    }

    internal (StreamGeometry Rings, StreamGeometry Window) LidsAt(double openness)
    {
        var index = (int)Math.Round(openness * LidSteps);
        if (index == LidSteps) return OpenEye;
        return _lids[index] ??= Lids((double)index / LidSteps);
    }

    internal static (StreamGeometry Rings, StreamGeometry Window) Lids(double openness)
    {
        var rings = new StreamGeometry();
        var window = new StreamGeometry();
        using var ink = rings.Open();
        using var mask = window.Open();
        ink.SetFillRule(FillRule.EvenOdd);
        var closed = 1 - openness;
        for (var line = 0; line <= 22; line++)
        {
            var t = line / 22.0;
            var height = 178 - (80 * t) - (closed * (13 + (61 * t)));
            Lens(ink, 174, height, 1 - (0.55 * t), 178 + (closed * t * 9));
        }

        Lens(ink, 153, 76 * openness, 0.42, 178 + (closed * 9));
        Lens(mask, 153, 76 * openness, 0.42, 178 + (closed * 9));
        return (rings, window);
    }

    private static void Lens(StreamGeometryContext path, double radius, double height, double depth, double y)
    {
        var dx = radius * depth;
        var dy = height * 4 / 3;
        path.BeginFigure(new Point(174 - radius, y), true);
        path.CubicBezierTo(new Point(174 - dx, y - dy), new Point(174 + dx, y - dy), new Point(174 + radius, y));
        path.CubicBezierTo(new Point(174 + dx, y + dy), new Point(174 - dx, y + dy), new Point(174 - radius, y));
        path.EndFigure(true);
    }

    private static StreamGeometry BuildBlades()
    {
        static Point Polar(double a, double r) => new(84 + (r * Math.Cos(a)), 84 + (r * Math.Sin(a)));
        var geometry = new StreamGeometry();
        using var path = geometry.Open();
        const double step = Math.Tau / BladeCount;
        for (var i = 0; i < BladeCount; i++)
        {
            var a = (i + 0.32) * step;
            var b = (i + 1) * step;
            path.BeginFigure(Polar(a, BladeRadius), true);
            path.ArcTo(Polar(b, BladeRadius), new Size(BladeRadius, BladeRadius), 0, false, SweepDirection.Clockwise);
            path.QuadraticBezierTo(Polar(b + 0.068, 60), Polar(b + 0.34, 39));
            path.LineTo(Polar(a + 0.34, 39));
            path.QuadraticBezierTo(Polar(a + 0.068, 60), Polar(a, BladeRadius));
            path.EndFigure(true);
        }

        return geometry;
    }
}
