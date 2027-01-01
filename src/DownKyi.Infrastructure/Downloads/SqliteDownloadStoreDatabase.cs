using DownKyi.Application.Lifetime;
using DownKyi.Application.Time;
using DownKyi.Domain.Results;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace DownKyi.Infrastructure.Downloads;

internal sealed class SqliteDownloadStoreDatabase : IDisposable
{
    private static readonly Action<ILogger, int, Exception?> LogOrphanCleanup = LoggerMessage.Define<int>(
        LogLevel.Information,
        new EventId(1001, "DownloadStoreOrphanCleanup"),
        "Removed {Count} orphaned downloading records.");
    private static readonly Action<ILogger, int, Exception?> LogCheckpointDeferred = LoggerMessage.Define<int>(
        LogLevel.Debug,
        new EventId(1002, "DownloadCheckpointDeferred"),
        "SQLite deferred a passive download checkpoint (code {Code}).");

    // At roughly six frames per small state change this leaves headroom below the
    // normal 1,000-frame automatic checkpoint. The automatic safeguard stays on.
    private const int CheckpointInterval = 128;
    private const int QuietPeriodMilliseconds = 50;
    private readonly Lock _maintenance = new();
    private readonly Timer _checkpoint;
    private int _commits;

    private readonly SqliteDownloadTaskStoreOptions _options;
    private readonly IClock _clock;
    private readonly ILogger _logger;
    private readonly Type _disposedObjectType;
    private readonly string _connectionString;
    private readonly AsyncOperationGate _initializationGate = new(new SemaphoreSlim(1, 1));
    private readonly AsyncOperationGate _duplicateGate = new(new SemaphoreSlim(1, 1));
    private volatile bool _initialized;
    private volatile bool _disposed;
    private volatile SqliteDownloadDuplicateIndex? _duplicateIndex;

    internal SqliteDownloadDuplicateIndex? DuplicateIndex
    {
        get => _duplicateIndex;
        set => _duplicateIndex = value;
    }

    internal async ValueTask<IndexLease> LockIndexAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, _disposedObjectType);
        await _duplicateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new IndexLease(_duplicateGate);
    }

    internal readonly struct IndexLease(AsyncOperationGate gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    public SqliteDownloadStoreDatabase(
        SqliteDownloadTaskStoreOptions options,
        IClock clock,
        ILogger logger,
        Type disposedObjectType)
    {
        _options = options;
        _clock = clock;
        _logger = logger;
        _disposedObjectType = disposedObjectType;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = options.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = checked((int)Math.Ceiling(options.BusyTimeout.TotalSeconds))
        }.ToString();
        _checkpoint = new Timer(RunCheckpoint, null, Timeout.Infinite, Timeout.Infinite);
    }

    public Task InitializeAsync(CancellationToken cancellationToken) =>
        EnsureInitializedAsync(cancellationToken);

    public async Task BackupAndResetAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, _disposedObjectType);
        await _initializationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                throw new InvalidOperationException(
                    "An initialized download database cannot be reset while the application is running.");
            }

            if (!File.Exists(_options.DatabasePath)
                || new FileInfo(_options.DatabasePath).Length == 0)
            {
                throw new InvalidOperationException("The failed download database is unavailable.");
            }

            using (var connection = await OpenConnectionCoreAsync(cancellationToken)
                       .ConfigureAwait(false))
            {
                await DownloadStoreBackup
                    .CreateAsync(connection, _options.DatabasePath, _clock, cancellationToken)
                    .ConfigureAwait(false);
                await connection.CloseAsync().ConfigureAwait(false);
                SqliteConnection.ClearPool(connection);
            }

            DeleteDatabaseFileSet();
            await InitializeCoreAsync(CancellationToken.None).ConfigureAwait(false);
            _initialized = true;
        }
        finally
        {
            _initializationGate.Release();
        }
    }

    public async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return await OpenConnectionCoreAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<OperationResult> ExecuteTransactionAsync(
        Func<SqliteConnection, SqliteTransaction, CancellationToken, Task<OperationResult>> operation,
        CancellationToken cancellationToken,
        Action<SqliteDownloadDuplicateIndex>? onCommitted = null) =>
        ExecuteTransactionAsync(operation, immediate: false, onCommitted, cancellationToken);

    public Task<OperationResult> ExecuteImmediateTransactionAsync(
        Func<SqliteConnection, SqliteTransaction, CancellationToken, Task<OperationResult>> operation,
        CancellationToken cancellationToken,
        Action<SqliteDownloadDuplicateIndex>? onCommitted = null) =>
        ExecuteTransactionAsync(operation, immediate: true, onCommitted, cancellationToken);

    public void Dispose()
    {
        lock (_maintenance)
        {
            if (_disposed) return;
            _disposed = true;
            _checkpoint.Dispose();
            _initializationGate.Dispose();
            _duplicateGate.Dispose();
        }
    }

    private async Task<OperationResult> ExecuteTransactionAsync(
        Func<SqliteConnection, SqliteTransaction, CancellationToken, Task<OperationResult>> operation,
        bool immediate,
        Action<SqliteDownloadDuplicateIndex>? onCommitted,
        CancellationToken cancellationToken)
    {
        if (onCommitted == null)
            return await ExecuteTransactionCoreAsync(operation, immediate, cancellationToken).ConfigureAwait(false);

        // Serialize membership changes with the initial scan, including the gap between commit and publication.
        using var lease = await LockIndexAsync(cancellationToken).ConfigureAwait(false);
        var result = await ExecuteTransactionCoreAsync(operation, immediate, cancellationToken).ConfigureAwait(false);
        if (result.IsSuccess && DuplicateIndex is { } index) onCommitted(index);
        return result;
    }

    private async Task<OperationResult> ExecuteTransactionCoreAsync(
        Func<SqliteConnection, SqliteTransaction, CancellationToken, Task<OperationResult>> operation,
        bool immediate,
        CancellationToken cancellationToken)
    {
        using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = immediate
            ? BeginImmediateTransaction(connection)
            : (SqliteTransaction)await connection
                .BeginTransactionAsync(cancellationToken)
                .ConfigureAwait(false);
        OperationResult result;
        try
        {
            result = await operation(connection, transaction, cancellationToken).ConfigureAwait(false);
            if (result.IsSuccess)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        // Never wait for maintenance on a command. A one-shot callback coalesces
        // requests, and a busy reader can leave frames for SQLite to finish later.
        if (result.IsSuccess && Interlocked.Increment(ref _commits) >= CheckpointInterval &&
            _maintenance.TryEnter())
        {
            try
            {
                if (!_disposed) _checkpoint.Change(QuietPeriodMilliseconds, Timeout.Infinite);
            }
            finally
            {
                _maintenance.Exit();
            }
        }

        return result;
    }

    private void RunCheckpoint(object? state)
    {
        lock (_maintenance)
        {
            if (_disposed || Interlocked.Exchange(ref _commits, 0) < CheckpointInterval) return;
            try
            {
                using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = _options.DatabasePath,
                    Mode = SqliteOpenMode.ReadWrite,
                    Pooling = false,
                    DefaultTimeout = 1
                }.ToString());
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA main.wal_checkpoint(PASSIVE);";
                command.ExecuteNonQuery();
            }
            catch (SqliteException exception)
            {
                LogCheckpointDeferred(_logger, exception.SqliteErrorCode, null);
            }
        }
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, _disposedObjectType);
        if (_initialized)
        {
            return;
        }

        await _initializationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            await InitializeCoreAsync(cancellationToken).ConfigureAwait(false);
            _initialized = true;
        }
        finally
        {
            _initializationGate.Release();
        }
    }

    private async Task InitializeCoreAsync(CancellationToken cancellationToken)
    {
        var databaseExisted = File.Exists(_options.DatabasePath)
            && new FileInfo(_options.DatabasePath).Length > 0;
        Directory.CreateDirectory(Path.GetDirectoryName(_options.DatabasePath) ?? ".");
        using var connection = await OpenConnectionCoreAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await DownloadStoreSchema.InitializeAsync(
                connection,
                _options.DatabasePath,
                databaseExisted,
                _clock,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (databaseExisted
            && exception is not (OperationCanceledException or DownloadStoreProjectionException))
        {
            throw new DownloadStoreProjectionException(
                "The existing download database could not be projected to the current shape.",
                exception);
        }
        await RemoveOrphanedDownloadingRecordsAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    private void DeleteDatabaseFileSet()
    {
        using var poolKey = new SqliteConnection(_connectionString);
        SqliteConnection.ClearPool(poolKey);
        foreach (var path in new[]
                 {
                     _options.DatabasePath,
                     _options.DatabasePath + "-wal",
                     _options.DatabasePath + "-shm"
                 })
        {
            File.Delete(path);
        }
    }

    private async Task RemoveOrphanedDownloadingRecordsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        try
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                DELETE FROM downloading
                WHERE NOT EXISTS (
                    SELECT 1
                    FROM download_base
                    WHERE download_base.id = downloading.id)
                """;
            var removed = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            if (removed > 0)
            {
                LogOrphanCleanup(_logger, removed, null);
            }
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<SqliteConnection> OpenConnectionCoreAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            using var command = connection.CreateCommand();
            // WAL persists in the database. The other pragmas belong to each connection.
            if (!_initialized)
            {
                command.CommandText = "PRAGMA journal_mode = WAL;";
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            command.CommandText = """
                PRAGMA foreign_keys = ON;
                PRAGMA synchronous = NORMAL;
                PRAGMA temp_store = MEMORY;
                """;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static SqliteTransaction BeginImmediateTransaction(SqliteConnection connection) =>
        connection.BeginTransaction(deferred: false);
}
