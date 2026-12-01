namespace DownKyi.Infrastructure.Storage;

internal static class ApplicationDataPaths
{
    private const string AppDirectoryName = "DownKyi";
    private static readonly string LegacyRoot = Path.GetFullPath(AppContext.BaseDirectory);
    public static bool IsPortableMode { get; } = ResolvePortableMode();
    public static string Root { get; } = ResolveRoot();

    static ApplicationDataPaths()
    {
        if (!IsPortableMode && !PathsEqual(LegacyRoot, Root))
        {
            MigrateLegacyData();
        }
    }

    private static string ResolveRoot()
    {
        var overrideRoot = Environment.GetEnvironmentVariable("DOWNKYI_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(overrideRoot))
        {
            return Path.GetFullPath(overrideRoot);
        }

        if (IsPortableMode)
        {
            return LegacyRoot;
        }

        if (OperatingSystem.IsWindows())
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppDirectoryName);
        }

        if (OperatingSystem.IsMacOS())
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Library",
                "Application Support",
                AppDirectoryName);
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppDirectoryName);
    }

    private static bool ResolvePortableMode()
    {
        var portable = Environment.GetEnvironmentVariable("DOWNKYI_PORTABLE");
        if (!string.IsNullOrWhiteSpace(portable))
        {
            return portable.Equals("1", StringComparison.OrdinalIgnoreCase)
                   || portable.Equals("true", StringComparison.OrdinalIgnoreCase)
                   || portable.Equals("yes", StringComparison.OrdinalIgnoreCase);
        }

        return File.Exists(Path.Combine(LegacyRoot, "portable"))
               || File.Exists(Path.Combine(LegacyRoot, ".portable"))
               || File.Exists(Path.Combine(LegacyRoot, "DownKyi.portable"));
    }

    private static void MigrateLegacyData()
    {
        foreach (var directoryName in new[] { "Aria", "Logs", "Storage", "Config", "Bilibili", "Cache" })
        {
            var source = Path.Combine(LegacyRoot, directoryName);
            var target = Path.Combine(Root, directoryName);
            CopyDirectoryIfMissing(source, target);
        }
    }

    internal static void CopyDirectoryIfMissing(string source, string target)
    {
        if (!Directory.Exists(source) || PathsEqual(source, target))
        {
            return;
        }

        foreach (var sourceFile in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            if (Path.GetFileName(source) == "Config" && IsLegacyLoginFile(sourceFile)) continue;
            var relativePath = Path.GetRelativePath(source, sourceFile);
            var targetFile = Path.Combine(target, relativePath);
            if (File.Exists(targetFile))
            {
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(targetFile)!);
            File.Copy(sourceFile, targetFile);
        }
    }

    internal static bool IsLegacyLoginFile(string path)
    {
        var name = Path.GetFileName(path);
        return name == "Login" || name.StartsWith("Login-", StringComparison.Ordinal)
            && Guid.TryParseExact(name["Login-".Length..], "N", out _);
    }

    internal static IReadOnlyList<string> LegacyLoginPaths =>
        !IsPortableMode && !PathsEqual(LegacyRoot, Root)
            ? [Path.Combine(LegacyRoot, "Config", "Login")]
            : [];

    private static bool PathsEqual(string left, string right)
    {
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            comparison);
    }

    public static string Aria { get; } = Path.Combine(Root, "Aria");

    public static string Logs { get; } = Path.Combine(Root, "Logs");

    public static string Database { get; } = Path.Combine(Root, "Storage");

    public static string Download { get; } = Path.Combine(Database, "Download.db");

    public static string DbPath { get; } = Path.Combine(Database, "Data.db");

    public static string Config { get; } = Path.Combine(Root, "Config");

    public static string Settings { get; } = Path.Combine(Config, "Settings");

    public static string Login { get; } = Path.Combine(Config, "Login");

    public static string Media { get; } = Path.Combine(Root, "Media");

    public static string Cache { get; } = Path.Combine(Root, "Cache");
}
