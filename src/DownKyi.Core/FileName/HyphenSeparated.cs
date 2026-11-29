using System.Collections.Frozen;

namespace DownKyi.Core.FileName;

public static class HyphenSeparated
{
    public static IReadOnlyDictionary<int, string> Hyphen { get; } = new Dictionary<int, string>
    {
        { 100, "/" },
        { 101, "_" },
        { 102, "-" },
        { 103, "+" },
        { 104, "," },
        { 105, "." },
        { 106, "&" },
        { 107, "#" },
        { 108, "(" },
        { 109, ")" },
        { 110, "[" },
        { 111, "]" },
        { 112, "{" },
        { 113, "}" },
        { 114, " " },
    }.ToFrozenDictionary();
}
