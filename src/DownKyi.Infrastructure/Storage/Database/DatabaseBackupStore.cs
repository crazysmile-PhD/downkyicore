using System.Globalization;
using System.Text.RegularExpressions;
using DownKyi.Application.Time;

namespace DownKyi.Infrastructure.Storage.Database;

public sealed record DatabaseBackup(string Name, long Length, DateTime LastWriteUtc, DateTimeOffset? ExpiresAt);

public sealed partial class DatabaseBackupStore
{
    private const string FolderName = "Backup";
    private const string Timestamp = "yyyyMMdd'T'HHmmssfff'Z'";
    private const string ExpiryMarker = ".expires-";
    private static readonly TimeSpan Retention = TimeSpan.FromDays(3);
    private readonly string _databaseName;
    private readonly string _storage;
    private readonly string _directory;
    private readonly IClock _clock;

    public DatabaseBackupStore(string databasePath, IClock clock)
    {
        _databaseName = Path.GetFileName(databasePath);
        _storage = Path.GetDirectoryName(Path.GetFullPath(databasePath))!;
        _directory = Path.Combine(_storage, FolderName);
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    internal static bool IsBackupPath(string relativePath) =>
        relativePath.StartsWith(FolderName + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    internal static bool HasMigrationSnapshot(string databasePath, string fingerprint)
    {
        var folder = Path.Combine(Path.GetDirectoryName(databasePath)!, FolderName);
        var prefix = $"{Path.GetFileNameWithoutExtension(databasePath)}_migrated_{fingerprint}_";
        return Directory.Exists(folder) && Directory.EnumerateFiles(folder, $"{prefix}*.db")
            .Any(path => MigrationName().IsMatch(Path.GetFileNameWithoutExtension(path)));
    }

    public string GetOrCreateDirectory()
    {
        Directory.CreateDirectory(_storage);
        CheckDirectory(_storage);
        Directory.CreateDirectory(_directory);
        CheckDirectory(_directory);
        return _directory;
    }

    public string GetMigrationBackupPath() => Path.Combine(GetOrCreateDirectory(),
        $"{Path.GetFileNameWithoutExtension(_databaseName)}_migrated_{Guid.NewGuid():N}.db");

    internal string GetSchemaBackupPath()
    {
        var folder = GetOrCreateDirectory();
        var timestamp = _clock.UtcNow.UtcDateTime;
        string path;
        do
        {
            path = Path.Combine(folder, $"{_databaseName}.schema-{timestamp.ToString(Timestamp, CultureInfo.InvariantCulture)}.bak");
            timestamp = timestamp.AddMilliseconds(1);
        } while (Path.Exists(path));
        return path;
    }

    internal void PublishSchemaBackup(string staged, string destination, CancellationToken cancellationToken)
    {
        var previous = Enumerate(cancellationToken)
            .Where(item => item.ExpiresAt == null && item.Name.EndsWith(".bak", StringComparison.Ordinal))
            .MaxBy(item => item.Name, StringComparer.Ordinal);
        var duplicate = previous != null && SqliteDatabase.HasSameContents(staged, Path.Combine(_directory, previous.Name));
        cancellationToken.ThrowIfCancellationRequested();
        if (!duplicate) File.Move(staged, destination);
    }

    public Task<IReadOnlyList<DatabaseBackup>> ListAsync(CancellationToken cancellationToken) =>
        Task.Run<IReadOnlyList<DatabaseBackup>>(() => Enumerate(cancellationToken).ToArray(), cancellationToken);

    public Task AcknowledgeAsync(IReadOnlyList<DatabaseBackup> shown, CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            var deadline = (_clock.UtcNow + Retention).UtcDateTime.ToString(Timestamp, CultureInfo.InvariantCulture);
            var pending = shown.Where(item => item.ExpiresAt == null).ToHashSet();
            foreach (var item in Enumerate(cancellationToken).Where(pending.Contains).ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = Path.Combine(_directory, item.Name);
                File.Move(path, Path.ChangeExtension(path, $"{ExpiryMarker}{deadline}{Path.GetExtension(path)}"));
            }
        }, cancellationToken);

    public Task<int> ClearAsync(IReadOnlyList<DatabaseBackup> confirmed, CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            var selected = confirmed.Where(item => item.ExpiresAt != null).ToHashSet();
            return Delete(Enumerate(cancellationToken).Where(selected.Contains), cancellationToken);
        }, cancellationToken);

    public Task<TimeSpan> RemoveExpiredAsync(CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            var now = _clock.UtcNow;
            var scheduled = Enumerate(cancellationToken).Where(item => item.ExpiresAt != null).ToArray();
            Delete(scheduled.Where(item => item.ExpiresAt <= now), cancellationToken);
            return scheduled.Where(item => item.ExpiresAt > now)
                .Select(item => item.ExpiresAt!.Value - now).Append(Retention).Min();
        }, cancellationToken);

    private int Delete(IEnumerable<DatabaseBackup> selected, CancellationToken cancellationToken)
    {
        var count = 0;
        Exception? failure = null;
        foreach (var item in selected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                File.Delete(Path.Combine(_directory, item.Name));
                count++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                failure ??= e;
            }
        }
        if (failure != null) throw new IOException("One or more database backups could not be removed.", failure);
        return count;
    }

    private IEnumerable<DatabaseBackup> Enumerate(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(_directory)) yield break;
        CheckDirectory(_storage);
        CheckDirectory(_directory);
        foreach (var file in new DirectoryInfo(_directory).EnumerateFiles())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0 ||
                !IsBackup(file.Name, out var expiresAt))
                continue;
            yield return new DatabaseBackup(file.Name, file.Length, file.LastWriteTimeUtc, expiresAt);
        }
    }

    private bool IsBackup(string name, out DateTimeOffset? expiresAt)
    {
        expiresAt = null;
        var stem = Path.GetFileNameWithoutExtension(name);
        var marker = stem.LastIndexOf(ExpiryMarker, StringComparison.Ordinal);
        if (marker >= 0)
        {
            if (!TryParseTime(stem.AsSpan(marker + ExpiryMarker.Length), out var deadline)) return false;
            expiresAt = deadline;
            stem = stem[..marker];
        }
        var prefix = _databaseName + ".schema-";
        return Path.GetExtension(name) switch
        {
            ".bak" => stem.StartsWith(prefix, StringComparison.Ordinal) &&
                      TryParseTime(stem.AsSpan(prefix.Length), out _),
            ".db" => MigrationName().IsMatch(stem),
            _ => false
        };
    }

    private static void CheckDirectory(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException("The database backup directory cannot be a link.");
        }
    }

    private static bool TryParseTime(ReadOnlySpan<char> value, out DateTimeOffset time) =>
        DateTimeOffset.TryParseExact(value, Timestamp, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out time);

    [GeneratedRegex(@"\ADownload(?:_debug)?_migrated_(?:[A-F0-9]{64}_)?[a-f0-9]{32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex MigrationName();
}
