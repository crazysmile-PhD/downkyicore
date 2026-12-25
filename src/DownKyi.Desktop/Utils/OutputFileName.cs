using System;
using System.IO;
using System.Text;

namespace DownKyi.Utils;

internal static class OutputFileName
{
    private const int MaximumLength = 255;
    private static bool UsesUtf16 => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    public static int GetLength(ReadOnlySpan<char> text) =>
        UsesUtf16 ? text.Length : Encoding.UTF8.GetByteCount(text);

    public static string AppendSuffix(string path, string suffix) =>
        LimitStem(path, GetLength(suffix)) + suffix;

    public static string LimitStem(string path, int reservedLength)
    {
        var limit = MaximumLength - reservedLength;
        var name = Path.GetFileName(path.AsSpan());
        if (GetLength(name) <= limit) return path;

        var length = 0;
        foreach (var rune in name.EnumerateRunes())
        {
            limit -= UsesUtf16 ? rune.Utf16SequenceLength : rune.Utf8SequenceLength;
            if (limit < 0) break;
            length += rune.Utf16SequenceLength;
        }

        var stem = name[..length].TrimEnd(" .");
        return string.Concat(path.AsSpan(0, path.Length - name.Length), stem.IsEmpty ? "_" : stem);
    }
}
