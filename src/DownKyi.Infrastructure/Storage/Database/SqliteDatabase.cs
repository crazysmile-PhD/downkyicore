using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace DownKyi.Infrastructure.Storage.Database;

public sealed class SqliteDatabase : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly SqliteTransaction _transaction;
    private readonly string? _secretKey;

    public SqliteDatabase(string dbPath, string? secretKey = null)
    {
        _secretKey = secretKey;
        _connection = new SqliteConnection(CreateConnectionString(dbPath, secretKey, SqliteOpenMode.ReadOnly));
        try
        {
            _connection.Open();
            _transaction = _connection.BeginTransaction(deferred: true);
            ExecuteQuery(command => command.CommandText = "SELECT name FROM sqlite_master LIMIT 1", reader => reader.Read());
        }
        catch
        {
            _connection.Dispose();
            throw;
        }
    }

    public void ExecuteQuery(Action<SqliteCommand> configureCommand, Action<SqliteDataReader> readAction)
    {
        ArgumentNullException.ThrowIfNull(configureCommand);
        ArgumentNullException.ThrowIfNull(readAction);

        using var command = _connection.CreateCommand();
        command.Transaction = _transaction;
        configureCommand(command);
        if (string.IsNullOrWhiteSpace(command.CommandText))
        {
            throw new InvalidOperationException("SQLite query command text must be configured.");
        }

        using var reader = command.ExecuteReader();
        readAction(reader);
    }

    internal static bool HasCompletedMigration(string source, string target)
    {
        var fingerprint = MigrationFingerprint(source);
        var receipt = ReceiptPath(target, fingerprint);
        if (File.Exists(receipt)) return true;
        if (!DatabaseBackupStore.HasMigrationSnapshot(target, fingerprint)) return false;
        RecordMigration(receipt);
        return true;
    }

    public static string GetMigrationReceiptPath(string databasePath) =>
        ReceiptPath(databasePath, MigrationFingerprint(databasePath));

    public static string GetPartialMigrationReceiptPath(string databasePath) =>
        $"{databasePath}.partial-{MigrationFingerprint(databasePath, ignoreEmptyWal: true)}";

    private static string ReceiptPath(string path, string fingerprint) => $"{path}.migrated-{fingerprint}";

    public static void RecordMigration(string receipt)
    {
        if (File.Exists(receipt)) return;
        using var marker = File.Open(receipt, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    }

    internal static bool HasSameContents(string source, string target) =>
        File.Exists(source) && File.Exists(target) && new FileInfo(source).Length == new FileInfo(target).Length &&
        ComputePartHash(source).AsSpan().SequenceEqual(ComputePartHash(target));

    private static byte[] ComputePartHash(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return SHA256.HashData(stream);
    }

    private static string MigrationFingerprint(string path, bool ignoreEmptyWal = false)
    {
        using var fingerprint = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var wal = path + "-wal";
        foreach (var part in new[] { path, wal, path + "-journal" })
        {
            // Opening a WAL database read-only can create an empty WAL beside the retained source.
            if (!File.Exists(part) || (ignoreEmptyWal && part == wal && new FileInfo(part).Length == 0))
            {
                fingerprint.AppendData([0]);
                continue;
            }

            fingerprint.AppendData([1]);
            fingerprint.AppendData(ComputePartHash(part));
        }
        return Convert.ToHexString(fingerprint.GetHashAndReset());
    }

    public void CreateBackup(string backupPath)
    {
        using (new FileStream(backupPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
        }

        try
        {
            using var destination = new SqliteConnection(
                CreateConnectionString(backupPath, _secretKey, SqliteOpenMode.ReadWrite));
            destination.Open();
            _connection.BackupDatabase(destination);
        }
        catch
        {
            File.Delete(backupPath);
            throw;
        }
    }

    public void Dispose()
    {
        try
        {
            _transaction.Dispose();
        }
        finally
        {
            _connection.Dispose();
        }
    }

    private static string CreateConnectionString(string path, string? secretKey, SqliteOpenMode mode) =>
        new SqliteConnectionStringBuilder
        {
            Mode = mode,
            DataSource = secretKey == null
                ? path
                : new Uri(Path.GetFullPath(path)).AbsoluteUri + "?cipher=sqlcipher&legacy=4",
            Password = secretKey ?? string.Empty,
            Pooling = false,
            DefaultTimeout = 30
        }.ToString();
}
