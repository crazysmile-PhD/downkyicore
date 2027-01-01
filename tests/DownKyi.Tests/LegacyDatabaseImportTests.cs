using DownKyi.Application.Downloads;
using DownKyi.Application.Settings;
using DownKyi.Domain.Downloads;
using DownKyi.Domain.Results;
using DownKyi.Infrastructure.Storage.Database;
using DownKyi.Infrastructure.Time;
using DownKyi.Services.Migration;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Tests;

internal enum LegacyImportFixture
{
    Complete,
    MixedHistory,
    MissingDetailTable,
    MissingDetailColumn,
    MissingDetailRecord,
    NullHistory,
    NullDetail,
    CorruptHistory,
    CorruptDetail,
    UnsupportedHistory,
    UnsupportedDetail,
    DuplicateHistory,
    DuplicateDetail,
    EmptyWithDetails,
    EmptyWithoutDetails,
    MissingHistoryTable
}

public sealed class LegacyDatabaseImportTests : IDisposable
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACompletedUpgradeDoesNotBringTheSameInstallationDatabaseBack(bool encrypted)
    {
        var token = TestContext.Current.CancellationToken;
        var seed = CreateDatabase(encrypted);
        var oldRoot = Directory.CreateDirectory(Path.Combine(_directory, "installation", "Storage")).FullName;
        var newRoot = Path.Combine(_directory, "profile", "Storage");
        var original = Path.Combine(oldRoot, "Download.db");
        var migrated = Path.Combine(newRoot, "Download.db");
        File.Copy(seed, original);
        File.Copy(seed + "-wal", original + "-wal");
        DownKyi.Infrastructure.Storage.ApplicationDataPaths.CopyDirectoryIfMissing(oldRoot, newRoot);
        var service = new HistoryService();
        var result = await CreateCoordinator(service).UpgradeDatabaseAsync(migrated, new ProgressRecorder(), token);
        Assert.Equal(LegacyUpgradeOutcome.Completed, result.Outcome);
        Assert.False(File.Exists(migrated));
        Assert.True(File.Exists(original));

        var backups = new DatabaseBackupStore(migrated, new SystemClock());
        var pending = await backups.ListAsync(token);
        Assert.Single(pending);
        await backups.AcknowledgeAsync(pending, token);
        Assert.Equal(1, await backups.ClearAsync(await backups.ListAsync(token), token));
        Assert.Empty(await backups.ListAsync(token));

        DownKyi.Infrastructure.Storage.ApplicationDataPaths.CopyDirectoryIfMissing(oldRoot, newRoot);
        Assert.False(File.Exists(migrated));
        Assert.False(File.Exists(migrated + "-wal"));

        using var writer = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = encrypted ? new Uri(original).AbsoluteUri + "?cipher=sqlcipher&legacy=4" : original,
            Password = encrypted ? LegacyKey : string.Empty,
            Pooling = false
        }.ToString());
        await writer.OpenAsync(token);
        using var cmd = writer.CreateCommand();
        cmd.CommandText = "INSERT INTO wal_evidence VALUES ('new activity')";
        await cmd.ExecuteNonQueryAsync(token);
        DownKyi.Infrastructure.Storage.ApplicationDataPaths.CopyDirectoryIfMissing(oldRoot, newRoot);
        Assert.True(File.Exists(migrated));
        using var copy = new SqliteDatabase(migrated, encrypted ? LegacyKey : null);
        copy.ExecuteQuery(command => command.CommandText = "SELECT COUNT(*) FROM wal_evidence", reader =>
        {
            Assert.True(reader.Read());
            Assert.Equal(2, reader.GetInt32(0));
        });
    }

    [Theory]
    [InlineData("clean")]
    [InlineData("mixed")]
    [InlineData("quarantined")]
    [InlineData("rejected")]
    public async Task MigrationOnlyReportsSuccessForReadableHistory(string mode)
    {
        var token = TestContext.Current.CancellationToken;
        var legacy = CreateDatabase(encrypted: false,
            mode == "mixed" ? LegacyImportFixture.MixedHistory : LegacyImportFixture.Complete);
        var path = Path.Combine(_directory, "review-destination.db");
        var options = new DownKyi.Infrastructure.Downloads.SqliteDownloadTaskStoreOptions(path);
        using var pool = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = 5
        }.ToString());
        try
        {
            using var destination = new DownKyi.Infrastructure.Downloads.SqliteDownloadTaskStore(options, new SystemClock());
            await destination.InitializeAsync(token);
            var service = DownloadHistoryService.CreateForSharedStore(destination);
            var importer = CreateCoordinator(service);
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Pooling = false,
                Mode = SqliteOpenMode.ReadWrite
            }.ToString());
            await db.OpenAsync(token);
            using var cmd = db.CreateCommand();
            if (mode == "quarantined")
            {
                var blocker = Path.Combine(_directory, "Backup");
                await File.WriteAllTextAsync(blocker, "fixture", token);
                var partial = await importer.UpgradeDatabaseAsync(legacy, new ProgressRecorder(), token);
                Assert.Equal(LegacyUpgradeOutcome.Failed, partial.Outcome);
                Assert.True(File.Exists(legacy));
                Assert.Single((await service.GetPageAsync(null, 100, token)).Items);
                File.Delete(blocker);
                cmd.CommandText = "UPDATE download_history SET published_artifacts = '{' WHERE id='legacy-01'";
                Assert.Equal(1, await cmd.ExecuteNonQueryAsync(token));
                Assert.Empty((await service.GetPageAsync(null, 100, token)).Items);
                Assert.Single(await destination.GetQuarantinedRecordsAsync(token));
                Assert.True((await service.ClearAsync(token)).IsSuccess);
            }
            if (mode == "rejected")
            {
                cmd.CommandText = """
                    CREATE TRIGGER reject_fixture BEFORE INSERT ON download_history
                    BEGIN SELECT RAISE(ABORT, 'fixture constraint'); END;
                    """;
                await cmd.ExecuteNonQueryAsync(token);
            }

            var progress = new ProgressRecorder();
            var result = await importer.UpgradeDatabaseAsync(legacy, progress, token);
            if (mode == "mixed")
            {
                Assert.Equal(LegacyUpgradeOutcome.PartiallyCompleted, result.Outcome);
                Assert.False(progress.ReportedCompletion);
                var page = await service.GetPageAsync(null, 100, token);
                Assert.Equal(CompleteIds.Order(StringComparer.Ordinal), page.Items.Select(record => record.Id.Value).Order(StringComparer.Ordinal));
                return;
            }
            if (mode == "rejected")
            {
                Assert.Equal(LegacyUpgradeOutcome.Failed, result.Outcome);
                Assert.True(File.Exists(legacy));
                AssertNotCommitted(legacy, progress);
            }
            else
            {
                Assert.Equal(LegacyUpgradeOutcome.Completed, result.Outcome);
                Assert.False(File.Exists(legacy));
                Assert.Single(Directory.GetFiles(Path.Combine(_directory, "Backup"), "*.db"));
            }
            cmd.CommandText = "SELECT COUNT(*) FROM download_history WHERE id='legacy-01'";
            Assert.Equal(mode == "rejected" ? 0L : 1L, await cmd.ExecuteScalarAsync(token));
            Assert.Equal(mode == "rejected" ? 0 : 1, (await service.GetPageAsync(null, 100, token)).Items.Count);
        }
        finally
        {
            SqliteConnection.ClearPool(pool);
        }
    }

    private static readonly string LegacyKey = LegacyUpgradeCoordinator.GetLegacyDatabasePassword();
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "downkyi-legacy-import", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletedImportPreservesAnEncryptedOrPlainSnapshotIncludingWal(bool encrypted)
    {
        var path = CreateDatabase(encrypted);
        Assert.True(File.Exists(path + "-wal"));
        var history = new HistoryService();
        var progress = new ProgressRecorder();

        var result = await CreateCoordinator(history).UpgradeDatabaseAsync(path, progress, TestContext.Current.CancellationToken);

        Assert.Equal(LegacyUpgradeOutcome.Completed, result.Outcome);
        Assert.True(progress.ReportedCompletion);
        var imported = Assert.Single(history.Records);
        Assert.Equal("legacy-01", imported.Id.Value);
        Assert.Equal("示例", imported.MainTitle);
        Assert.Equal(23456789001L, imported.Cid);
        Assert.Equal("1080P", imported.ResolutionName);
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(path + "-wal"));
        Assert.False(File.Exists(path + "-shm"));
        var backup = Assert.Single(Directory.GetFiles(Path.Combine(_directory, "Backup"), "*.db"));
        using var database = new SqliteDatabase(backup, encrypted ? LegacyKey : null);
        database.ExecuteQuery(command => command.CommandText = "SELECT value FROM wal_evidence", reader =>
        {
            Assert.True(reader.Read());
            Assert.Equal("only-in-wal", reader.GetString(0));
        });
        database.ExecuteQuery(command => command.CommandText = "SELECT (SELECT COUNT(*) FROM downloaded), (SELECT id FROM downloading)", reader =>
        {
            Assert.True(reader.Read());
            Assert.Equal(1, reader.GetInt32(0));
            Assert.Equal("paused", reader.GetString(1));
        });
        Assert.Equal(encrypted ? 0 : 1, progress.Messages.Count(message => message == "尝试备用连接方式"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a SQLite database")]
    [InlineData("SQLite format 3\0truncated")]
    public async Task EmptyOrUnreadableFilesAreNeverRetired(string contents)
    {
        var token = TestContext.Current.CancellationToken;
        var path = Path.Combine(Directory.CreateDirectory(_directory).FullName, "Download.db");
        var bytes = System.Text.Encoding.UTF8.GetBytes(contents);
        await File.WriteAllBytesAsync(path, bytes, token);
        var history = new HistoryService();
        var progress = new ProgressRecorder();

        var result = await CreateCoordinator(history).UpgradeDatabaseAsync(path, progress, token);

        Assert.Equal(bytes.Length == 0 ? LegacyUpgradeOutcome.NoMigration : LegacyUpgradeOutcome.Failed, result.Outcome);
        if (bytes.Length == 0) Assert.Null(result.Failure);
        else Assert.IsType<SqliteException>(result.Failure);
        Assert.Empty(history.Records);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path, token));
        AssertNotCommitted(path, progress);
        Assert.False(Directory.Exists(Path.Combine(_directory, "Backup")));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task EmptyCompletedHistoryIsSkippedEvenWhenTheDetailTableWasNeverCreated(
        bool encrypted,
        bool hasDetailTable)
    {
        var path = CreateDatabase(encrypted,
            hasDetailTable ? LegacyImportFixture.EmptyWithDetails : LegacyImportFixture.EmptyWithoutDetails);
        var original = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        var wal = await File.ReadAllBytesAsync(path + "-wal", TestContext.Current.CancellationToken);
        var history = new HistoryService();

        var result = await CreateCoordinator(history).UpgradeDatabaseAsync(
            path, new ProgressRecorder(), TestContext.Current.CancellationToken);

        Assert.Equal(LegacyUpgradeOutcome.NoMigration, result.Outcome);
        Assert.Null(result.Failure);
        Assert.Empty(history.Records);
        Assert.Equal(original, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
        Assert.Equal(wal, await File.ReadAllBytesAsync(path + "-wal", TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(Path.Combine(_directory, "Backup")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IncompleteRowsDoNotBlockCompleteHistoryOrRetireTheSource(bool encrypted)
    {
        var token = TestContext.Current.CancellationToken;
        var path = CreateDatabase(encrypted, LegacyImportFixture.MixedHistory);
        var original = await File.ReadAllBytesAsync(path, token);
        var wal = await File.ReadAllBytesAsync(path + "-wal", token);
        var history = new HistoryService();

        var result = await CreateCoordinator(history).UpgradeDatabaseAsync(path, new ProgressRecorder(), token);

        Assert.Null(result.Failure);
        Assert.Equal(LegacyUpgradeOutcome.PartiallyCompleted, result.Outcome);
        Assert.Equal(CompleteIds.Length, result.ImportedCount);
        Assert.Equal(15, result.SkippedCount);
        Assert.Equal(CompleteIds.Order(StringComparer.Ordinal), history.Records.Select(record => record.Id.Value).Order(StringComparer.Ordinal));
        var empty = Assert.Single(history.Records, record => record.Id.Value == "never_populated_dictionary");
        Assert.Equal(DownloadContentSelection.None, empty.RequestedContent);
        Assert.Equal(original, await File.ReadAllBytesAsync(path, token));
        Assert.Equal(wal, await File.ReadAllBytesAsync(path + "-wal", token));
        Assert.False(File.Exists(SqliteDatabase.GetMigrationReceiptPath(path)));
        Assert.True(File.Exists(SqliteDatabase.GetPartialMigrationReceiptPath(path)));
        Assert.False(Directory.Exists(Path.Combine(_directory, "Backup")));

        var nextStartup = new HistoryService();
        var unchanged = await CreateCoordinator(nextStartup).UpgradeDatabaseAsync(path, new ProgressRecorder(), token);
        Assert.Equal(LegacyUpgradeOutcome.NoMigration, unchanged.Outcome);
        Assert.Empty(nextStartup.Records);
    }

    [Fact]
    public async Task OpeningACheckpointedDatabaseDoesNotCauseAnotherPartialImport()
    {
        var token = TestContext.Current.CancellationToken;
        var path = CreateDatabase(encrypted: false, LegacyImportFixture.MixedHistory);
        using (var writer = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false
        }.ToString()))
        {
            await writer.OpenAsync(token);
            using var command = writer.CreateCommand();
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
            await command.ExecuteNonQueryAsync(token);
        }
        Assert.False(File.Exists(path + "-wal"));
        var history = new HistoryService();
        var coordinator = CreateCoordinator(history);
        var partial = await coordinator.UpgradeDatabaseAsync(path, new ProgressRecorder(), token);
        Assert.Equal(LegacyUpgradeOutcome.PartiallyCompleted, partial.Outcome);

        var unchanged = await coordinator.UpgradeDatabaseAsync(path, new ProgressRecorder(), token);

        Assert.Equal(LegacyUpgradeOutcome.NoMigration, unchanged.Outcome);
        Assert.Equal(CompleteIds.Length, history.Records.Count);
    }

    [Fact]
    public async Task RepairingIncompleteRowsInTheWalAllowsTheNextImport()
    {
        var token = TestContext.Current.CancellationToken;
        var path = CreateDatabase(encrypted: false, LegacyImportFixture.MixedHistory);
        var history = new HistoryService();
        var coordinator = CreateCoordinator(history);
        var partial = await coordinator.UpgradeDatabaseAsync(path, new ProgressRecorder(), token);
        Assert.Equal(LegacyUpgradeOutcome.PartiallyCompleted, partial.Outcome);

        using var writer = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false
        }.ToString());
        await writer.OpenAsync(token);
        using var command = writer.CreateCommand();
        command.CommandText = """
            INSERT INTO download_base SELECT 'legacy-02', data FROM download_base WHERE id = 'legacy-01';
            UPDATE downloaded SET data = (SELECT data FROM downloaded WHERE id = 'legacy-01') WHERE data IS NULL;
            """;
        await command.ExecuteNonQueryAsync(token);
        history.Records.Clear();

        var result = await coordinator.UpgradeDatabaseAsync(path, new ProgressRecorder(), token);

        Assert.Equal(LegacyUpgradeOutcome.PartiallyCompleted, result.Outcome);
        Assert.Equal(CompleteIds.Length + 2, result.ImportedCount);
        Assert.Equal(13, result.SkippedCount);
        Assert.Contains(history.Records, record => record.Id.Value == "legacy-02");
        Assert.Contains(history.Records, record => record.Id.Value == "legacy-03");
    }

    [Theory]
    [InlineData(LegacyImportFixture.MissingDetailTable)]
    [InlineData(LegacyImportFixture.MissingDetailColumn)]
    [InlineData(LegacyImportFixture.MissingDetailRecord)]
    [InlineData(LegacyImportFixture.NullHistory)]
    [InlineData(LegacyImportFixture.NullDetail)]
    [InlineData(LegacyImportFixture.CorruptHistory)]
    [InlineData(LegacyImportFixture.CorruptDetail)]
    [InlineData(LegacyImportFixture.UnsupportedHistory)]
    [InlineData(LegacyImportFixture.UnsupportedDetail)]
    [InlineData(LegacyImportFixture.DuplicateHistory)]
    [InlineData(LegacyImportFixture.DuplicateDetail)]
    public async Task UnsupportedOrDamagedHistoryPreservesSourceAndReportsFailureWithoutRetry(object fixtureData)
    {
        var path = CreateDatabase(encrypted: true, Assert.IsType<LegacyImportFixture>(fixtureData));
        var original = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        var wal = await File.ReadAllBytesAsync(path + "-wal", TestContext.Current.CancellationToken);
        var progress = new ProgressRecorder();
        var history = new HistoryService();

        var result = await CreateCoordinator(history).UpgradeDatabaseAsync(path, progress, TestContext.Current.CancellationToken);

        Assert.Equal(LegacyUpgradeOutcome.Failed, result.Outcome);
        Assert.NotNull(result.Failure);
        Assert.IsNotType<InvalidCastException>(result.Failure);
        Assert.NotNull(result.ErrorMessage);
        AssertNotCommitted(path, progress);
        Assert.DoesNotContain("尝试备用连接方式", progress.Messages);
        Assert.Empty(history.Records);
        Assert.Equal(original, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
        Assert.Equal(wal, await File.ReadAllBytesAsync(path + "-wal", TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(Path.Combine(_directory, "Backup")));
    }

    [Fact]
    public async Task MissingTablesKeepTheirCauseWithoutPlaintextRetryAndPreserveSourceAndWal()
    {
        var path = CreateDatabase(encrypted: true, LegacyImportFixture.MissingHistoryTable);
        var original = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        var wal = await File.ReadAllBytesAsync(path + "-wal", TestContext.Current.CancellationToken);
        var progress = new ProgressRecorder();
        var history = new HistoryService();

        var result = await CreateCoordinator(history).UpgradeDatabaseAsync(path, progress, TestContext.Current.CancellationToken);

        Assert.Equal(LegacyUpgradeOutcome.Failed, result.Outcome);
        Assert.IsType<InvalidDataException>(result.Failure);
        Assert.Contains("downloaded", result.Failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("尝试备用连接方式", progress.Messages);
        Assert.Empty(history.Records);
        Assert.Equal(original, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
        Assert.Equal(wal, await File.ReadAllBytesAsync(path + "-wal", TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(Path.Combine(_directory, "Backup")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PersistenceFailurePreservesTheCompleteSource(bool hasIncompleteRows)
    {
        var path = CreateDatabase(encrypted: true, hasIncompleteRows ? LegacyImportFixture.MixedHistory : LegacyImportFixture.Complete);
        var original = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        var wal = await File.ReadAllBytesAsync(path + "-wal", TestContext.Current.CancellationToken);
        var history = new HistoryService
        {
            Write = (_, _) => Task.FromResult(OperationResult.Failure(new OperationError(
                "test.write.failed", "History write failed.", OperationErrorKind.Conflict)))
        };

        var progress = new ProgressRecorder();
        var result = await CreateCoordinator(history).UpgradeDatabaseAsync(
            path, progress, TestContext.Current.CancellationToken);

        Assert.Equal(LegacyUpgradeOutcome.Failed, result.Outcome);
        Assert.Equal("History write failed.", result.Failure?.Message);
        AssertNotCommitted(path, progress);
        Assert.Equal(original, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
        Assert.Equal(wal, await File.ReadAllBytesAsync(path + "-wal", TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(Path.Combine(_directory, "Backup")));
    }

    [Fact]
    public async Task CancellationDuringPersistencePreservesTheCompleteSource()
    {
        var path = CreateDatabase(encrypted: true);
        var original = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        var wal = await File.ReadAllBytesAsync(path + "-wal", TestContext.Current.CancellationToken);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var history = new HistoryService
        {
            Write = async (_, token) =>
            {
                await cancellation.CancelAsync().ConfigureAwait(true);
                return await Task.FromCanceled<OperationResult>(token).ConfigureAwait(true);
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateCoordinator(history).UpgradeDatabaseAsync(
            path, new ProgressRecorder(), cancellation.Token));

        Assert.Equal(original, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
        Assert.Equal(wal, await File.ReadAllBytesAsync(path + "-wal", TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(Path.Combine(_directory, "Backup")));
    }

    [Fact]
    public async Task BackupFailureAfterPersistenceStillPreservesSourceAndWal()
    {
        var path = CreateDatabase(encrypted: true);
        var original = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        var wal = await File.ReadAllBytesAsync(path + "-wal", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(_directory, "Backup"), "blocks backup directory creation", TestContext.Current.CancellationToken);
        var history = new HistoryService();

        var progress = new ProgressRecorder();
        var result = await CreateCoordinator(history).UpgradeDatabaseAsync(
            path, progress, TestContext.Current.CancellationToken);

        Assert.Equal(LegacyUpgradeOutcome.Failed, result.Outcome);
        Assert.IsAssignableFrom<IOException>(result.Failure);
        AssertNotCommitted(path, progress);
        Assert.Single(history.Records);
        Assert.Equal(original, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
        Assert.Equal(wal, await File.ReadAllBytesAsync(path + "-wal", TestContext.Current.CancellationToken));

        File.Delete(Path.Combine(_directory, "Backup"));
        var retried = await CreateCoordinator(history).UpgradeDatabaseAsync(
            path, new ProgressRecorder(), TestContext.Current.CancellationToken);
        Assert.Equal(LegacyUpgradeOutcome.Completed, retried.Outcome);
        Assert.Equal(2, history.Records.Count);
        Assert.Equal(history.Records[0].Id, history.Records[1].Id);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private static readonly string[] CompleteIds =
    [
        "legacy-01", "cleared_dictionary", "never_populated_dictionary", "null_dictionary",
        "empty_dictionary_with_capacity", "all_false_dictionary", "null_qualities", "null_optional_max_speed", "legacy-05"
    ];

    private string CreateDatabase(bool encrypted, LegacyImportFixture fixtureData = LegacyImportFixture.Complete)
    {
        Directory.CreateDirectory(_directory);
        var seed = Path.Combine(_directory, "seed.db");
        using var writer = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = encrypted ? new Uri(seed).AbsoluteUri + "?cipher=sqlcipher&legacy=4" : seed,
            Password = encrypted ? LegacyKey : string.Empty,
            Pooling = false
        }.ToString());
        writer.Open();
        using var command = writer.CreateCommand();
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "legacy-download.db");
        command.Parameters.AddWithValue("@fixture", new Uri(fixture).AbsoluteUri + "?mode=ro");
        command.CommandText = """
            ATTACH DATABASE @fixture AS sample KEY '';
            CREATE TABLE downloaded (id VARCHAR(255) UNIQUE, data BLOB);
            CREATE TABLE download_base (id VARCHAR(255) UNIQUE, data BLOB);
            CREATE TABLE downloading (id VARCHAR(255) UNIQUE, data BLOB);
            INSERT INTO downloaded SELECT * FROM sample.downloaded;
            INSERT INTO download_base SELECT * FROM sample.download_base;
            INSERT INTO downloading SELECT * FROM sample.downloading;
            DETACH DATABASE sample;
            PRAGMA journal_mode=WAL;
            PRAGMA wal_autocheckpoint=0;
            CREATE TABLE wal_evidence (value TEXT);
            INSERT INTO wal_evidence VALUES ('only-in-wal');
            """;
        command.ExecuteNonQuery();
        command.Parameters.Clear();
        if (fixtureData != LegacyImportFixture.MixedHistory)
        {
            command.CommandText = """
                DELETE FROM downloaded WHERE id <> 'legacy-01';
                DELETE FROM download_base WHERE id NOT IN ('legacy-01', 'paused');
                """;
            command.ExecuteNonQuery();
        }
        if (fixtureData is not (LegacyImportFixture.MixedHistory or LegacyImportFixture.Complete))
        {
            switch (fixtureData)
            {
                case LegacyImportFixture.MissingDetailTable:
                    command.CommandText = "DROP TABLE download_base";
                    break;
                case LegacyImportFixture.MissingDetailColumn:
                    command.CommandText = "ALTER TABLE download_base RENAME COLUMN data TO payload";
                    break;
                case LegacyImportFixture.MissingDetailRecord:
                    command.CommandText = "DELETE FROM download_base";
                    break;
                case LegacyImportFixture.NullHistory:
                    command.CommandText = "UPDATE downloaded SET data = NULL";
                    break;
                case LegacyImportFixture.NullDetail:
                    command.CommandText = "UPDATE download_base SET data = NULL";
                    break;
                case LegacyImportFixture.CorruptHistory:
                    command.CommandText = "UPDATE downloaded SET data = X'00'";
                    break;
                case LegacyImportFixture.CorruptDetail:
                    command.CommandText = "UPDATE download_base SET data = X'00'";
                    break;
                case LegacyImportFixture.UnsupportedHistory:
                    command.CommandText = "UPDATE downloaded SET data = (SELECT data FROM download_base WHERE id='legacy-01')";
                    break;
                case LegacyImportFixture.UnsupportedDetail:
                    command.CommandText = "UPDATE download_base SET data = (SELECT data FROM downloaded)";
                    break;
                case LegacyImportFixture.DuplicateHistory:
                    command.CommandText = "ALTER TABLE downloaded RENAME TO old; CREATE TABLE downloaded AS SELECT * FROM old UNION ALL SELECT * FROM old";
                    break;
                case LegacyImportFixture.DuplicateDetail:
                    command.CommandText = "ALTER TABLE download_base RENAME TO old; CREATE TABLE download_base AS SELECT * FROM old UNION ALL SELECT * FROM old";
                    break;
                case LegacyImportFixture.EmptyWithDetails:
                    command.CommandText = "DELETE FROM downloaded; DELETE FROM download_base;";
                    break;
                case LegacyImportFixture.EmptyWithoutDetails:
                    command.CommandText = "DELETE FROM downloaded; DROP TABLE download_base;";
                    break;
                case LegacyImportFixture.MissingHistoryTable:
                    command.CommandText = "DROP TABLE downloaded";
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(fixtureData));
            }
            command.ExecuteNonQuery();
        }

        var path = Path.Combine(_directory, "Download.db");
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            File.Copy(seed + suffix, path + suffix);
        }
        return path;
    }

    private static LegacyUpgradeCoordinator CreateCoordinator(IDownloadHistoryService history) =>
        new(TestLoginCookieStore.Empty, history, new SystemClock(), NullLogger<LegacyUpgradeCoordinator>.Instance);

    private static void AssertNotCommitted(string path, ProgressRecorder progress)
    {
        Assert.False(progress.ReportedCompletion);
        Assert.False(File.Exists(SqliteDatabase.GetMigrationReceiptPath(path)));
        Assert.False(File.Exists(SqliteDatabase.GetPartialMigrationReceiptPath(path)));
    }

    private sealed class ProgressRecorder : IProgress<LegacyUpgradeProgress>
    {
        internal List<string> Messages { get; } = [];
        internal bool ReportedCompletion { get; private set; }

        public void Report(LegacyUpgradeProgress value)
        {
            Messages.Add(value.Message);
            ReportedCompletion |= value.Percent >= 100;
        }
    }

    private sealed class HistoryService : IDownloadHistoryService
    {
        internal List<DownloadHistoryRecord> Records { get; } = [];
        internal Func<DownloadHistoryRecord, CancellationToken, Task<OperationResult>>? Write { get; init; }
        public Task<OperationResult> AddAsync(DownloadHistoryRecord history, CancellationToken cancellationToken)
        {
            Records.Add(history);
            return Write?.Invoke(history, cancellationToken) ?? Task.FromResult(OperationResult.Success());
        }
        public Task<IReadOnlyList<DownloadStagingCleanup>> GetPendingStagingCleanupAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<DownloadStagingCleanup>>([]);

        public Task<OperationResult> CompleteStagingCleanupAsync(
            DownloadStagingCleanup cleanup,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<OperationResult> CompleteAsync(DownloadTask completedTask, long expectedVersion, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<DownloadDuplicateKey>> GetCompletedKeysAsync(
            IReadOnlyCollection<long> cids, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<int> GetHistoryPreviewCountAsync(int limit, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<DownloadHistoryPage> GetPageAsync(
            DownloadHistoryCursor? cursor, int pageSize, CancellationToken cancellationToken,
            DownloadFinishedSort sort = DownloadFinishedSort.DownloadDesc) => throw new NotSupportedException();
        public Task<IReadOnlyList<DownloadHistoryRecord>> GetByCidAsync(long cid, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<DownloadHistoryRecord>> GetByCidsAsync(IReadOnlyCollection<long> cids, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<OperationResult> DeleteAsync(DownloadTaskId taskId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<OperationResult> ClearAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
