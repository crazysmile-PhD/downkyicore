using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Media;

namespace DownKyi.Views.Home;

internal sealed class PosterWave
{
    private const int Accent = 13;
    private const int BandCount = 21;
    private const double Duration = 1.4;
    private const double DriftPeriod = 12;
    private static readonly Band[] Bands = CreateBands();
    internal static readonly (StreamGeometry Contours, StreamGeometry Signal) Rest = Draw([]);

    private readonly List<(double X, double Start)> _plucks = [];
    private double? _lastContact;

    internal bool IsActive => _plucks.Count > 0;

    internal void Leave() => _lastContact = null;

    internal void Reset()
    {
        _plucks.Clear();
        _lastContact = null;
    }

    internal bool TryPluck(Point point, double seconds, bool pressed)
    {
        var distance = Math.Abs(point.Y - SignalHeight(point.X) - DriftAt(point.X, seconds));
        if (point.X is < 0 or > 1024 || distance > (pressed ? 78 : 40))
        {
            _lastContact = null;
            return false;
        }

        if (!pressed && (distance > 24 || (_lastContact is double x && Math.Abs(point.X - x) < 140)))
        {
            return false;
        }

        if (_plucks.Count > 0 && seconds - _plucks[^1].Start < 0.18)
        {
            return false;
        }

        _lastContact = point.X;
        _plucks.Add((point.X, seconds));
        return true;
    }

    internal (StreamGeometry Contours, StreamGeometry Signal) FrameAt(double seconds)
    {
        while (_plucks.Count > 0 && seconds - _plucks[0].Start >= Duration)
        {
            _plucks.RemoveAt(0);
        }

        Span<(double Drift, double Pulse)> offsets = stackalloc (double, double)[261];
        for (var i = 0; i < offsets.Length; i++)
        {
            var x = (i * 4) - 8;
            offsets[i] = (DriftAt(x, seconds), IsActive ? DisplacementAt(x, seconds) : 0);
        }

        return Draw(offsets);
    }

    internal static double DriftAt(double x, double seconds)
    {
        if (x is <= 0 or >= 1024)
        {
            return 0;
        }

        var u = x / 1024;
        return 6.875 * Math.Sin(Math.PI * u) * Math.Sin(Math.Tau * ((seconds / DriftPeriod) - u));
    }

    internal double DisplacementAt(double x, double seconds)
    {
        var shift = 0.0;
        foreach (var (origin, start) in _plucks)
        {
            var dx = x - origin;
            var distance = Math.Sqrt((dx * dx) + 400) - 20;
            var age = seconds - start;
            var time = age - (distance / 880);
            if (time <= 0 || age >= Duration)
            {
                continue;
            }

            var rise = Math.Min(1, time * 11);
            var envelope = rise * (2 - rise) * Math.Exp((-4.5 * time) - (distance / 340));
            shift -= 27 * Math.Sin(Math.Tau * 3.2 * time) * envelope * Math.Min(1, (Duration - age) * 5);
        }

        return 26 * Math.Tanh(shift / 26);
    }

    private static double SignalHeight(double x)
    {
        var points = Bands[Accent].Top;
        for (var i = 3; i < points.Length; i += 3)
        {
            var a = points[i - 3];
            var b = points[i];
            if (x <= b.X)
            {
                return a.Y + ((b.Y - a.Y) * (x - a.X) / (b.X - a.X)) + 3;
            }
        }

        return points[^1].Y;
    }

    private static (StreamGeometry Contours, StreamGeometry Signal) Draw(ReadOnlySpan<(double Drift, double Pulse)> offsets)
    {
        var contours = new StreamGeometry();
        var signal = new StreamGeometry();
        using var ink = contours.Open();
        using var color = signal.Open();
        for (var index = 0; index < Bands.Length; index++)
        {
            var band = Bands[index];
            var path = index == Accent ? color : ink;
            var top = band.Top;
            var bottom = band.Bottom;
            path.BeginFigure(Offset(top[0], offsets, band.Weight), true);
            for (var i = 1; i < top.Length; i += 3)
            {
                path.CubicBezierTo(Offset(top[i], offsets, band.Weight), Offset(top[i + 1], offsets, band.Weight),
                    Offset(top[i + 2], offsets, band.Weight));
            }

            path.LineTo(Offset(bottom[^1], offsets, band.Weight));
            for (var i = bottom.Length - 2; i > 0; i -= 3)
            {
                path.CubicBezierTo(Offset(bottom[i], offsets, band.Weight), Offset(bottom[i - 1], offsets, band.Weight),
                    Offset(bottom[i - 2], offsets, band.Weight));
            }

            path.EndFigure(true);
        }

        return (contours, signal);
    }

    private static Point Offset(Point point, ReadOnlySpan<(double Drift, double Pulse)> offsets, double weight)
    {
        if (offsets.IsEmpty)
        {
            return point;
        }

        var sample = (point.X + 8) / 4;
        var i = Math.Min((int)sample, offsets.Length - 2);
        var (drift, pulse) = offsets[i];
        var (nextDrift, nextPulse) = offsets[i + 1];
        var slow = drift + ((nextDrift - drift) * (sample - i));
        var fast = pulse + ((nextPulse - pulse) * (sample - i));
        return new Point(point.X, point.Y + slow + (fast * weight));
    }

    private static Band[] CreateBands()
    {
        Point[] upper =
        [
            new(-8, 79), new(116, 79), new(155, 10), new(255, 10),
            new(400, 10), new(410, 143), new(540, 143),
            new(690, 143), new(672, 22), new(798, 22),
            new(920, 22), new(885, 185), new(1032, 185)
        ];
        Point[] lower =
        [
            new(-8, 213), new(106, 213), new(159, 150), new(263, 150),
            new(435, 150), new(462, 400), new(658, 400),
            new(783, 400), new(802, 227), new(882, 227),
            new(939, 227), new(944, 314), new(1032, 314)
        ];

        Point Interpolate(int index, double fraction) => new(
            upper[index].X + ((lower[index].X - upper[index].X) * fraction),
            upper[index].Y + ((lower[index].Y - upper[index].Y) * fraction));

        Point[] Outline(double fraction)
        {
            var points = new List<Point> { Interpolate(0, fraction) };
            for (var i = 0; i < upper.Length - 1; i += 3)
            {
                Subdivide(points, Interpolate(i, fraction), Interpolate(i + 1, fraction),
                    Interpolate(i + 2, fraction), Interpolate(i + 3, fraction), 4);
            }

            return points.ToArray();
        }

        var bands = new Band[BandCount];
        for (var index = 0; index < bands.Length; index++)
        {
            var start = (double)index / BandCount;
            var thickness = index == Accent ? 0.77 : 0.47 + (0.16 * Math.Sin(Math.Tau * start));
            var distance = (index - Accent) / 6.5;
            bands[index] = new Band(Outline(start), Outline(start + (thickness / BandCount)),
                0.08 + (0.92 * Math.Exp(-distance * distance)));
        }

        return bands;
    }

    private static void Subdivide(List<Point> points, Point a, Point b, Point c, Point d, int depth)
    {
        if (depth == 0)
        {
            points.Add(b);
            points.Add(c);
            points.Add(d);
            return;
        }

        var ab = (a + b) / 2;
        var bc = (b + c) / 2;
        var cd = (c + d) / 2;
        var left = (ab + bc) / 2;
        var right = (bc + cd) / 2;
        var middle = (left + right) / 2;
        Subdivide(points, a, ab, left, middle, depth - 1);
        Subdivide(points, middle, right, cd, d, depth - 1);
    }

    private sealed record Band(Point[] Top, Point[] Bottom, double Weight);
}
