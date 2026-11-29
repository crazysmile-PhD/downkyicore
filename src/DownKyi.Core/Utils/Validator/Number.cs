using System.Globalization;
using System.Text.RegularExpressions;

namespace DownKyi.Core.Utils.Validator;

public static class Number
{
    public static long GetInt(string value)
    {
        return Regex.IsMatch(value, @"^\d+$")
               && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var result)
            ? result
            : -1;
    }
}
