using DownKyi.Application.Downloads;
using DownKyi.Application.Settings;
using DownKyi.Domain.Downloads;
using DownKyi.Domain.Results;
using DownKyi.Infrastructure.Storage.Database;
using DownKyi.Infrastructure.Time;
using DownKyi.Models;
using DownKyi.Services.Migration;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Tests;

internal enum LegacyImportFixture
{
    Complete,
    EmptyWithDetails,
    EmptyWithoutDetails,
    MissingDetailTable,
    MissingDetailRecord,
    NullHistory,
    NullDetail,
    MixedHistory,
    CorruptHistory,
    CorruptDetail,
    UnsupportedHistory,
    UnsupportedDetail
}

public sealed class LegacyDatabaseImportTests : IDisposable
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACompletedUpgradeDoesNotBringTheSameInstallationDatabaseBack(bool encrypted)
    {
        var token = TestContext.Current.CancellationToken;
        var seed = CreateDatabase(encrypted, missingTable: false);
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
    [InlineData("quarantined")]
    [InlineData("rejected")]
    public async Task MigrationOnlyReportsSuccessForReadableHistory(string mode)
    {
        var token = TestContext.Current.CancellationToken;
        var legacy = CreateDatabase(encrypted: false, missingTable: false);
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
            var importer = new LegacyUpgradeCoordinator(TestLoginCookieStore.Empty, service,
                new SystemClock(), NullLogger<LegacyUpgradeCoordinator>.Instance);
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

            var result = await importer.UpgradeDatabaseAsync(legacy, new ProgressRecorder(), token);
            if (mode == "rejected")
            {
                Assert.Equal(LegacyUpgradeOutcome.Failed, result.Outcome);
                Assert.True(File.Exists(legacy));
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
        var path = CreateDatabase(encrypted, missingTable: false);
        Assert.True(File.Exists(path + "-wal"));
        var history = new HistoryService();
        var progress = new ProgressRecorder();

        var result = await CreateCoordinator(history).UpgradeDatabaseAsync(path, progress, TestContext.Current.CancellationToken);

        Assert.Equal(LegacyUpgradeOutcome.Completed, result.Outcome);
        var imported = Assert.Single(history.Records);
        Assert.Equal("legacy-01", imported.Id.Value);
        Assert.Equal("Series", imported.MainTitle);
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
        database.ExecuteQuery(command => command.CommandText = "SELECT COUNT(*) FROM downloaded", reader =>
        {
            Assert.True(reader.Read());
            Assert.Equal(1, reader.GetInt32(0));
        });
        Assert.Equal(encrypted ? 0 : 1, progress.Messages.Count(message => message == "尝试备用连接方式"));
    }

    [Fact]
    public async Task SchemaLessDatabaseIsSkippedWithoutCreatingOrRetiringData()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "Download.db");
        await File.WriteAllBytesAsync(path, [], TestContext.Current.CancellationToken);
        var history = new HistoryService();

        var result = await CreateCoordinator(history).UpgradeDatabaseAsync(
            path, new ProgressRecorder(), TestContext.Current.CancellationToken);

        Assert.Equal(LegacyUpgradeOutcome.NoMigration, result.Outcome);
        Assert.Null(result.Failure);
        Assert.Empty(history.Records);
        Assert.Empty(await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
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
        var path = CreateDatabase(encrypted, missingTable: false,
            fixtureData: hasDetailTable ? LegacyImportFixture.EmptyWithDetails : LegacyImportFixture.EmptyWithoutDetails);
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
        var path = CreateDatabase(encrypted, missingTable: false, fixtureData: LegacyImportFixture.MixedHistory);
        var original = await File.ReadAllBytesAsync(path, token);
        var wal = await File.ReadAllBytesAsync(path + "-wal", token);
        var history = new HistoryService();

        var result = await CreateCoordinator(history).UpgradeDatabaseAsync(path, new ProgressRecorder(), token);

        Assert.Null(result.Failure);
        Assert.Equal(LegacyUpgradeOutcome.PartiallyCompleted, result.Outcome);
        Assert.Equal(2, result.ImportedCount);
        Assert.Equal(3, result.SkippedCount);
        Assert.Equal(["legacy-01", "legacy-05"], history.Records.Select(record => record.Id.Value).Order(StringComparer.Ordinal));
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
        var path = CreateDatabase(encrypted: false, missingTable: false, fixtureData: LegacyImportFixture.MixedHistory);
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
        Assert.Equal(2, history.Records.Count);
    }

    [Fact]
    public async Task RepairingIncompleteRowsInTheWalAllowsTheNextImport()
    {
        var token = TestContext.Current.CancellationToken;
        var path = CreateDatabase(encrypted: false, missingTable: false, fixtureData: LegacyImportFixture.MixedHistory);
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
        Assert.Equal(4, result.ImportedCount);
        Assert.Equal(1, result.SkippedCount);
        Assert.Contains(history.Records, record => record.Id.Value == "legacy-02");
        Assert.Contains(history.Records, record => record.Id.Value == "legacy-03");
    }

    [Theory]
    [InlineData(LegacyImportFixture.MissingDetailTable)]
    [InlineData(LegacyImportFixture.MissingDetailRecord)]
    [InlineData(LegacyImportFixture.NullHistory)]
    [InlineData(LegacyImportFixture.NullDetail)]
    [InlineData(LegacyImportFixture.CorruptHistory)]
    [InlineData(LegacyImportFixture.CorruptDetail)]
    [InlineData(LegacyImportFixture.UnsupportedHistory)]
    [InlineData(LegacyImportFixture.UnsupportedDetail)]
    public async Task UnsupportedOrDamagedHistoryPreservesSourceAndReportsFailureWithoutRetry(object fixtureData)
    {
        var path = CreateDatabase(encrypted: true, missingTable: false, fixtureData: Assert.IsType<LegacyImportFixture>(fixtureData));
        var original = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        var wal = await File.ReadAllBytesAsync(path + "-wal", TestContext.Current.CancellationToken);
        var progress = new ProgressRecorder();
        var history = new HistoryService();

        var result = await CreateCoordinator(history).UpgradeDatabaseAsync(path, progress, TestContext.Current.CancellationToken);

        Assert.Equal(LegacyUpgradeOutcome.Failed, result.Outcome);
        Assert.NotNull(result.Failure);
        Assert.IsNotType<InvalidCastException>(result.Failure);
        Assert.NotNull(result.ErrorMessage);
        Assert.DoesNotContain("尝试备用连接方式", progress.Messages);
        Assert.Empty(history.Records);
        Assert.Equal(original, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
        Assert.Equal(wal, await File.ReadAllBytesAsync(path + "-wal", TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(Path.Combine(_directory, "Backup")));
    }

    [Fact]
    public async Task MissingTablesKeepTheirCauseWithoutPlaintextRetryAndPreserveSourceAndWal()
    {
        var path = CreateDatabase(encrypted: true, missingTable: true);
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
        var path = CreateDatabase(encrypted: true, missingTable: false,
            fixtureData: hasIncompleteRows ? LegacyImportFixture.MixedHistory : LegacyImportFixture.Complete);
        var original = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        var wal = await File.ReadAllBytesAsync(path + "-wal", TestContext.Current.CancellationToken);
        var history = new HistoryService
        {
            Write = (_, _) => Task.FromResult(OperationResult.Failure(new OperationError(
                "test.write.failed", "History write failed.", OperationErrorKind.Conflict)))
        };

        var result = await CreateCoordinator(history).UpgradeDatabaseAsync(
            path, new ProgressRecorder(), TestContext.Current.CancellationToken);

        Assert.Equal(LegacyUpgradeOutcome.Failed, result.Outcome);
        Assert.Equal("History write failed.", result.Failure?.Message);
        Assert.False(File.Exists(SqliteDatabase.GetMigrationReceiptPath(path)));
        Assert.False(File.Exists(SqliteDatabase.GetPartialMigrationReceiptPath(path)));
        Assert.Equal(original, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
        Assert.Equal(wal, await File.ReadAllBytesAsync(path + "-wal", TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(Path.Combine(_directory, "Backup")));
    }

    [Fact]
    public async Task CancellationDuringPersistencePreservesTheCompleteSource()
    {
        var path = CreateDatabase(encrypted: true, missingTable: false);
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
        var path = CreateDatabase(encrypted: true, missingTable: false);
        var original = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        var wal = await File.ReadAllBytesAsync(path + "-wal", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(_directory, "Backup"), "blocks backup directory creation", TestContext.Current.CancellationToken);
        var history = new HistoryService();

        var result = await CreateCoordinator(history).UpgradeDatabaseAsync(
            path, new ProgressRecorder(), TestContext.Current.CancellationToken);

        Assert.Equal(LegacyUpgradeOutcome.Failed, result.Outcome);
        Assert.IsAssignableFrom<IOException>(result.Failure);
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

    private string CreateDatabase(bool encrypted, bool missingTable, LegacyImportFixture fixtureData = LegacyImportFixture.Complete)
    {
        Directory.CreateDirectory(_directory);
        var seed = Path.Combine(_directory, "seed.db");
        using (var writer = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = encrypted ? new Uri(seed).AbsoluteUri + "?cipher=sqlcipher&legacy=4" : seed,
            Password = encrypted ? LegacyKey : string.Empty,
            Pooling = false
        }.ToString()))
        {
            writer.Open();
            using var command = writer.CreateCommand();
            command.CommandText = """
                CREATE TABLE download_base (id TEXT PRIMARY KEY, data BLOB);
                CREATE TABLE wal_evidence (value TEXT);
                PRAGMA journal_mode=WAL;
                PRAGMA wal_autocheckpoint=0;
                INSERT INTO wal_evidence VALUES ('only-in-wal');
                """;
            command.ExecuteNonQuery();
            if (!missingTable)
            {
                command.CommandText = """
                    CREATE TABLE downloaded (id TEXT PRIMARY KEY, data BLOB);
                    INSERT INTO downloaded VALUES ('legacy-01', @downloaded);
                    INSERT INTO download_base VALUES ('legacy-01', @base);
                    """;
                command.Parameters.AddWithValue("@downloaded", EncodeRecord(typeof(Downloaded),
                    [("MaxSpeedDisplay", "25 MB/s"), ("FinishedTime", "finished"), ("FinishedTimestamp", 1_700_000_000L)]));
                command.Parameters.AddWithValue("@base", EncodeRecord(typeof(DownloadBase),
                    [("NeedDownloadContent", null), ("Bvid", "BV1fixture"), ("Avid", 1L), ("Cid", 2L),
                     ("EpisodeId", 3L), ("CoverUrl", ""), ("PageCoverUrl", ""), ("ZoneId", 1), ("Order", 1),
                     ("MainTitle", "Series"), ("Name", "Episode"), ("Duration", "01:00"), ("VideoCodecName", "AVC"),
                     ("Resolution", null), ("AudioCodec", null), ("FilePath", "fixture"), ("FileSize", "1 GB"), ("Page", 1)]));
                command.ExecuteNonQuery();
            }
            if (fixtureData != LegacyImportFixture.Complete)
            {
                switch (fixtureData)
                {
                    case LegacyImportFixture.EmptyWithDetails:
                        command.CommandText = """
                            CREATE TABLE downloading (id TEXT PRIMARY KEY, data BLOB);
                            DELETE FROM downloaded;
                            DELETE FROM download_base;
                            """;
                        break;
                    case LegacyImportFixture.EmptyWithoutDetails:
                        command.CommandText = """
                            CREATE TABLE downloading (id TEXT PRIMARY KEY, data BLOB);
                            DELETE FROM downloaded;
                            DROP TABLE download_base;
                            """;
                        break;
                    case LegacyImportFixture.MissingDetailTable:
                        command.CommandText = "DROP TABLE download_base;";
                        break;
                    case LegacyImportFixture.MissingDetailRecord:
                        command.CommandText = "DELETE FROM download_base;";
                        break;
                    case LegacyImportFixture.NullHistory:
                        command.CommandText = "UPDATE downloaded SET data = NULL;";
                        break;
                    case LegacyImportFixture.NullDetail:
                        command.CommandText = "UPDATE download_base SET data = NULL;";
                        break;
                    case LegacyImportFixture.MixedHistory:
                        command.CommandText = """
                            INSERT INTO downloaded VALUES
                                ('legacy-02', @downloaded), ('legacy-03', NULL),
                                ('legacy-04', @downloaded), ('legacy-05', @downloaded);
                            INSERT INTO download_base VALUES
                                ('legacy-03', @base), ('legacy-04', NULL), ('legacy-05', @base);
                            """;
                        break;
                    case LegacyImportFixture.CorruptHistory:
                        command.CommandText = "UPDATE downloaded SET data = X'00';";
                        break;
                    case LegacyImportFixture.CorruptDetail:
                        command.CommandText = "UPDATE download_base SET data = X'00';";
                        break;
                    case LegacyImportFixture.UnsupportedHistory:
                        command.CommandText = "UPDATE downloaded SET data = (SELECT data FROM download_base);";
                        break;
                    case LegacyImportFixture.UnsupportedDetail:
                        command.CommandText = "UPDATE download_base SET data = (SELECT data FROM downloaded);";
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(fixtureData));
                }
                if (fixtureData != LegacyImportFixture.MixedHistory) command.Parameters.Clear();
                command.ExecuteNonQuery();
            }
            var path = Path.Combine(_directory, "Download.db");
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                File.Copy(seed + suffix, path + suffix);
            }
            return path;
        }
    }

    private static byte[] EncodeRecord(Type type, (string Name, object? Value)[] members)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((byte)0);
        writer.Write(1);
        writer.Write(-1);
        writer.Write(1);
        writer.Write(0);
        writer.Write((byte)12);
        writer.Write(2);
        writer.Write(type.Assembly.FullName!);
        writer.Write((byte)5);
        writer.Write(1);
        writer.Write(type.FullName!);
        writer.Write(members.Length);
        foreach (var member in members)
        {
            writer.Write($"<{member.Name}>k__BackingField");
        }
        foreach (var member in members)
        {
            writer.Write(member.Value switch { string => (byte)1, null => (byte)2, _ => (byte)0 });
        }
        foreach (var member in members)
        {
            if (member.Value is long) writer.Write((byte)9);
            else if (member.Value is int) writer.Write((byte)8);
        }
        writer.Write(2);
        var objectId = 3;
        foreach (var member in members)
        {
            switch (member.Value)
            {
                case string value:
                    writer.Write((byte)6);
                    writer.Write(objectId++);
                    writer.Write(value);
                    break;
                case long value:
                    writer.Write(value);
                    break;
                case int value:
                    writer.Write(value);
                    break;
                default:
                    writer.Write((byte)10);
                    break;
            }
        }
        writer.Write((byte)11);
        writer.Flush();
        return stream.ToArray();
    }

    private static LegacyUpgradeCoordinator CreateCoordinator(HistoryService history) =>
        new(TestLoginCookieStore.Empty, history, new SystemClock(), NullLogger<LegacyUpgradeCoordinator>.Instance);

    private sealed class ProgressRecorder : IProgress<LegacyUpgradeProgress>
    {
        internal List<string> Messages { get; } = [];
        public void Report(LegacyUpgradeProgress value) => Messages.Add(value.Message);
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
        public Task<DownloadHistoryPage> GetPageAsync(
            DownloadHistoryCursor? cursor, int pageSize, CancellationToken cancellationToken,
            DownloadFinishedSort sort = DownloadFinishedSort.DownloadDesc) => throw new NotSupportedException();
        public Task<IReadOnlyList<DownloadHistoryRecord>> GetByCidAsync(long cid, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<DownloadHistoryRecord>> GetByCidsAsync(IReadOnlyCollection<long> cids, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<OperationResult> DeleteAsync(DownloadTaskId taskId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<OperationResult> ClearAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
