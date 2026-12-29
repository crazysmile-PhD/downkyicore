using System;
using Avalonia;
using Avalonia.Media;

namespace DownKyi.Views.Home;

internal sealed class ProjectorEye
{
    internal readonly record struct Pose(double X, double Y, double Rotation, double Openness);

    internal const int InteractionRate = 60;
    private const int BladeCount = 28;
    private const double BladeRadius = 84;
    private const double ClosingDuration = 0.13;
    private const double OpeningStart = 0.155;
    private const double OpeningDuration = 0.21;
    private const double ShutterDuration = 0.56;
    private const double GazeTolerance = 0.5;
    private const double PointerTolerance = 0.05;
    private const int LidSteps = 256;
    private readonly (StreamGeometry Rings, StreamGeometry Window)?[] _lids = new (StreamGeometry, StreamGeometry)?[LidSteps];
    private Point? _pointerTarget;
    private double _pointerSince;
    private double _start = -10;
    private double _typingUntil;
    private double _clickUntil;
    private double _nextBlink = 6.5;
    private double _previous;
    private double _x = 10;
    private double _y;

    internal static readonly StreamGeometry Blades = BuildBlades();
    internal static readonly (StreamGeometry Rings, StreamGeometry Window) OpenEye = Lids(1);
    internal bool IsAnimating { get; private set; }
    internal bool IsTracking { get; private set; }

    internal static bool Contains(Point position)
    {
        var dx = (position.X - 305) / 174;
        var dy = (position.Y - 184) / 178;
        return (dx * dx) + (dy * dy) <= 1;
    }

    internal bool Track(Point? position, double seconds)
    {
        Point? next = position is { } point
            ? new Point(44 * Math.Tanh((point.X - 305) / 230), 18 * Math.Tanh((point.Y - 184) / 136))
            : null;
        if (next == _pointerTarget) return false;

        _pointerTarget = next;
        _clickUntil = 0;
        if (seconds < _typingUntil) return false;
        if (!IsAnimating) _pointerSince = seconds;
        return next is not { } target || IsMovingTo(target.X, target.Y, PointerTolerance);
    }

    private bool IsMovingTo(double x, double y, double tolerance) =>
        Math.Abs(x - _x) > tolerance || Math.Abs(y - _y) > tolerance;

    internal static double BladeTravel(double degrees) => BladeRadius * Math.Abs(degrees) * Math.PI / 180;

    internal void LookAtInput(double seconds, bool blink)
    {
        var until = seconds + 1.1;
        if (blink)
        {
            _clickUntil = until;
            if (seconds - _start > 0.45) Blink(seconds);
        }
        else
        {
            _typingUntil = until;
        }
    }

    internal Pose At(double seconds)
    {
        if (seconds >= _nextBlink) Blink(seconds);
        var elapsed = seconds - _start;
        var open = OpennessAt(elapsed);
        var phase = Math.Tau * seconds / 12;
        double tx, ty;
        var readUntil = Math.Max(_typingUntil, _clickUntil);
        var reading = seconds < readUntil;
        IsTracking = !reading && _pointerTarget.HasValue;
        if (reading)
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

        var delta = Math.Max(0, seconds - _previous);
        var trackingStart = Math.Max(_pointerSince, readUntil);
        if (IsTracking && trackingStart > _previous)
        {
            delta = Math.Min(delta, Math.Max(1d / InteractionRate, seconds - trackingStart));
        }

        var follow = 1 - Math.Exp((IsTracking ? -28 : -12) * delta);
        _previous = seconds;
        _x += (tx - _x) * follow;
        _y += (ty - _y) * follow;
        var moving = IsMovingTo(tx, ty, IsTracking ? PointerTolerance : GazeTolerance);
        if ((IsTracking && !moving) || (reading && !IsMovingTo(tx, ty, 0.01)))
        {
            _x = tx;
            _y = ty;
        }

        var shutter = (Ease(elapsed / ShutterDuration) - 1) * (720d / BladeCount);
        IsAnimating = BladeTravel(shutter) > GazeTolerance || moving;
        var rotation = (4 * Math.Sin(phase)) + (_x * 0.12) + shutter;
        return new Pose(_x, _y, rotation, open);
    }

    private void Blink(double seconds)
    {
        _start = seconds;
        _nextBlink = seconds + 7.8;
    }

    private double OpennessAt(double elapsed)
    {
        if (elapsed >= OpeningStart + OpeningDuration || elapsed <= 0) return 1;
        if (elapsed < ClosingDuration) return Math.Min(1 - (1d / LidSteps), 1 - Ease(elapsed / ClosingDuration));
        if (elapsed <= OpeningStart) return 0;

        var previous = _previous - _start;
        var opening = (elapsed - OpeningStart) / OpeningDuration;
        if (opening < 0.5 && previous < ClosingDuration && LidIndex(1 - Ease(previous / ClosingDuration)) != 0)
        {
            return 0;
        }

        return Ease(opening);
    }

    private static double Ease(double t)
    {
        t = Math.Clamp(t, 0, 1);
        return t * t * (3 - (2 * t));
    }

    private static int LidIndex(double openness) => (int)Math.Round(openness * LidSteps);

    internal (StreamGeometry Rings, StreamGeometry Window) LidsAt(double openness)
    {
        var index = LidIndex(openness);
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
