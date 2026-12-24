using System.Buffers;
using System.Globalization;

namespace DownKyi.Core.Utils;

public static class Format
{
    public static string FormatDuration(long duration)
    {
        string formatDuration;
        if (duration / 60 > 0)
        {
            var dur = duration / 60;
            formatDuration = dur / 60 > 0 ? $"{dur / 60}h{dur % 60}m{duration % 60}s" : $"{duration / 60}m{duration % 60}s";
        }
        else
        {
            formatDuration = $"{duration}s";
        }

        return formatDuration;
    }

    public static string FormatDuration2(long duration)
    {
        string formatDuration;
        if (duration / 60 > 0)
        {
            var dur = duration / 60;
            formatDuration = dur / 60 > 0 ? $"{dur / 60:D2}:{dur % 60:D2}:{duration % 60:D2}" : $"00:{duration / 60:D2}:{duration % 60:D2}";
        }
        else
        {
            formatDuration = $"00:00:{duration:D2}";
        }

        return formatDuration;
    }

    public static string FormatDuration3(long duration)
    {
        string formatDuration;
        if (duration / 60 > 0)
        {
            var dur = duration / 60;
            formatDuration = dur / 60 > 0 ? $"{dur / 60:D2}:{dur % 60:D2}:{duration % 60:D2}" : $"{duration / 60:D2}:{duration % 60:D2}";
        }
        else
        {
            formatDuration = $"00:{duration:D2}";
        }

        return formatDuration;
    }

    public static string FormatNumber(long number)
    {
        return number switch
        {
            > 99999999 => (number / 100000000.0f).ToString("F1", CultureInfo.CurrentCulture) + "亿",
            > 9999 => (number / 10000.0f).ToString("F1", CultureInfo.CurrentCulture) + "万",
            _ => number.ToString(CultureInfo.CurrentCulture)
        };
    }

    public static string FormatSpeedWithBandwidth(double bytesPerSecond)
    {
        var speed = (float)bytesPerSecond;
        var formattedSpeed = speed switch
        {
            <= 0 => "0B/s",
            < 1024 => $"{speed:F2}B/s",
            < 1024 * 1024 => $"{speed / 1024:F2}KB/s",
            _ => $"{speed / 1024 / 1024:F2}MB/s"
        };
        var mbps = Math.Max(0, bytesPerSecond) * 8 / 1000 / 1000;
        return $"{formattedSpeed} ({mbps:F2} Mbps)";
    }

    public static string FormatFileSize(long fileSize)
    {
        return fileSize switch
        {
            <= 0 => "0B",
            < 1024 => fileSize + "B",
            < 1024 * 1024 => (fileSize / 1024.0).ToString("#.##", CultureInfo.CurrentCulture) + "KB",
            < 1024 * 1024 * 1024 => (fileSize / 1024.0 / 1024.0).ToString("#.##", CultureInfo.CurrentCulture) + "MB",
            _ => (fileSize / 1024.0 / 1024.0 / 1024.0).ToString("#.##", CultureInfo.CurrentCulture) + "GB"
        };
    }

    private static readonly SearchValues<char> InvalidFileNameChars = SearchValues.Create(Path.GetInvalidFileNameChars());
    private static readonly char[] FileNamePadding = [' ', '.'];

    public static string FormatFileName(string originName)
    {
        ArgumentNullException.ThrowIfNull(originName);
        if (!originName.AsSpan().ContainsAny(InvalidFileNameChars))
        {
            return originName.Trim(FileNamePadding);
        }

        var buffer = new char[originName.Length];
        var length = 0;
        foreach (var character in originName)
        {
            if (!InvalidFileNameChars.Contains(character))
            {
                buffer[length++] = character;
            }
        }

        return buffer.AsSpan(0, length).Trim(" .").ToString();
    }
}
