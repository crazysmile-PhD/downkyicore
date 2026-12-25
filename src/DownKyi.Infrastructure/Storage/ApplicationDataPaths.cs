using DownKyi.Infrastructure.Storage.Database;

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

        var directory = Path.GetFileName(Path.TrimEndingDirectorySeparator(source));
        foreach (var sourceFile in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            if (directory == "Config" && IsLegacyLoginFile(sourceFile)) continue;
            var relativePath = Path.GetRelativePath(source, sourceFile);
            var targetFile = Path.Combine(target, relativePath);
            if (directory == "Storage")
            {
                if (DatabaseBackupStore.IsBackupPath(relativePath)) continue;
                var extension = Path.GetExtension(sourceFile);
                if (extension.Equals(".db-wal", StringComparison.OrdinalIgnoreCase) ||
                    extension.Equals(".db-shm", StringComparison.OrdinalIgnoreCase) ||
                    extension.Equals(".db-journal", StringComparison.OrdinalIgnoreCase)) continue;
                if (extension.Equals(".db", StringComparison.OrdinalIgnoreCase))
                {
                    CopyDatabaseIfMissing(sourceFile, targetFile);
                    continue;
                }
            }

            if (File.Exists(targetFile))
            {
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(targetFile)!);
            File.Copy(sourceFile, targetFile);
        }
    }

    private static void CopyDatabaseIfMissing(string source, string target)
    {
        if (File.Exists(target) || File.Exists(target + "-shm")) return;

        if (Path.GetFileName(source) is "Download.db" or "Download_debug.db" &&
            SqliteDatabase.HasCompletedMigration(source, target)) return;

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var staged = $"{target}.{Guid.NewGuid():N}.tmp";
        var stagedPart = staged + ".part.tmp";
        var copied = new List<string>();
        try
        {
            File.Copy(source, staged);
            foreach (var suffix in new[] { "-wal", "-journal" })
            {
                var part = target + suffix;
                if (File.Exists(part))
                {
                    if (!SqliteDatabase.HasSameContents(source + suffix, part)) return;
                    continue;
                }

                if (!File.Exists(source + suffix)) continue;
                File.Copy(source + suffix, stagedPart);
                File.Move(stagedPart, part);
                copied.Add(part);
            }

            File.Move(staged, target);
        }
        finally
        {
            if (File.Exists(stagedPart)) File.Delete(stagedPart);
            if (File.Exists(staged))
            {
                if (!File.Exists(target))
                {
                    foreach (var file in copied) File.Delete(file);
                }
                File.Delete(staged);
            }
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
