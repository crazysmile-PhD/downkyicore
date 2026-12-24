using System.IO;
using DownKyi.Utils;

namespace DownKyi.ViewModels.Toolbox;

internal static class ToolboxOutputPath
{
    public static string GetAvailable(string input, string suffix, string extension)
    {
        var directory = Path.GetDirectoryName(input) ?? string.Empty;
        var name = Path.GetFileNameWithoutExtension(input);
        for (var index = 1; ; index++)
        {
            var ending = index == 1 ? suffix + extension : $"{suffix}_{index}{extension}";
            var stem = OutputFileName.LimitStem(name, OutputFileName.GetLength(ending));
            var candidate = Path.Combine(directory, stem + ending);
            if (!Path.Exists(candidate)) return candidate;
        }
    }
}
