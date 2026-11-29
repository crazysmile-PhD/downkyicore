using System.Globalization;
using System.Text;

namespace DownKyi.Core.Danmaku2Ass;

internal static class DanmakuAssFormatting
{
    public static int IntCeiling(float number)
    {
        return (int)Math.Ceiling(number);
    }

    public static int DisplayLength(string text)
    {
        return Encoding.Default.GetBytes(text).Length;
    }

    public static string CorrectTypos(string text)
    {
        text = text.Replace("/n", "\\N", StringComparison.Ordinal);
        text = text.Replace("&gt;", ">", StringComparison.Ordinal);
        text = text.Replace("&lt;", "<", StringComparison.Ordinal);
        return text;
    }

    public static string Second2hms(float seconds)
    {
        if (seconds < 0)
        {
            return "0:00:00.00";
        }

        var i = (int)Math.Floor(seconds / 1.0);
        var dec = (int)(Math.Round(seconds % 1.0f, 2) * 100);
        if (dec >= 100)
        {
            dec = 99;
        }

        var min = (int)Math.Floor(i / 60.0);
        var second = (int)(i % 60.0f);

        var hour = (int)Math.Floor(min / 60.0);
        min = (int)Math.Floor(min % 60.0f);

        return $"{hour:D}:{min:D2}:{second:D2}.{dec:D2}";
    }

    public static string Int2rgb(int integer)
    {
        return integer.ToString("X", CultureInfo.InvariantCulture).PadLeft(6, '0');
    }

    public static string Int2bgr(int integer)
    {
        var rgb = Int2rgb(integer);
        var bgr = string.Concat(rgb.AsSpan(4, 2), rgb.AsSpan(2, 2), rgb.AsSpan(0, 2));
        return bgr;
    }

    public static float[] Int2hls(int integer)
    {
        var rgb = Int2rgb(integer);
        int[] rgb_decimals = { 0, 0, 0 };
        rgb_decimals[0] = int.Parse(rgb.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        rgb_decimals[1] = int.Parse(rgb.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        rgb_decimals[2] = int.Parse(rgb.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);

        int[] rgb_coordinates = { 0, 0, 0 };
        rgb_coordinates[0] = (int)Math.Floor(rgb_decimals[0] / 255.0);
        rgb_coordinates[1] = (int)Math.Floor(rgb_decimals[1] / 255.0);
        rgb_coordinates[2] = (int)Math.Floor(rgb_decimals[2] / 255.0);
        var hls_corrdinates = Rgb2hls(rgb_coordinates);

        float[] hls = { 0, 0, 0 };
        hls[0] = hls_corrdinates[0] * 360;
        hls[1] = hls_corrdinates[1] * 100;
        hls[2] = hls_corrdinates[2] * 100;
        return hls;
    }

    private static float[] Rgb2hls(int[] rgb)
    {
        float[] hls = { 0, 0, 0 };
        var maxc = rgb.Max();
        var minc = rgb.Min();
        hls[1] = (minc + maxc) / 2.0f;
        if (minc == maxc)
        {
            return hls;
        }

        if (hls[1] <= 0.5)
        {
            hls[2] = (maxc - minc) / (maxc + minc);
        }
        else
        {
            hls[2] = (maxc - minc) / (2.0f - maxc - minc);
        }

        float rc = (maxc - rgb[0]) / (maxc - minc);
        float gc = (maxc - rgb[1]) / (maxc - minc);
        float bc = (maxc - rgb[2]) / (maxc - minc);
        if (rgb[0] == maxc)
        {
            hls[0] = bc - gc;
        }
        else if (rgb[1] == maxc)
        {
            hls[0] = 2.0f + rc - bc;
        }
        else
        {
            hls[0] = 4.0f + gc - rc;
        }

        hls[0] = hls[0] / 6.0f % 1.0f;
        return hls;
    }

    public static bool IsDark(int integer)
    {
        if (integer == 0)
        {
            return true;
        }

        var hls = Int2hls(integer);
        var hue = hls[0];
        var lightness = hls[1];

        switch (hue)
        {
            case > 30 and < 210 when lightness < 33:
            case < 30 or > 210 when lightness < 66:
                return true;
            default:
                return false;
        }
    }
}
