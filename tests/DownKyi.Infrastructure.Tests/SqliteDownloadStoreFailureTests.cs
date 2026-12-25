using System.Collections.Immutable;
using DownKyi.Application.Downloads;
using DownKyi.Application.Time;
using DownKyi.Domain.Downloads;
using DownKyi.Infrastructure.Downloads;
using Microsoft.Data.Sqlite;

namespace DownKyi.Infrastructure.Tests;

public sealed class SqliteDownloadStoreFailureTests : IDisposable
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingDuringBackupKeepsTheCancellationAndOriginalDatabase(bool reset)
    {
        var token = TestContext.Current.CancellationToken;
        await _fixture.CreateIncompatibleLegacyDatabaseAsync();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var clock = new ShutdownClock();
        using var store = _fixture.CreateStore(clock);
        clock.Shutdown = () =>
        {
            stop.Cancel();
            store.Dispose();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            reset ? store.BackupAndResetAsync(stop.Token) : store.InitializeAsync(stop.Token));

        using var connection = await _fixture.OpenReadOnlyConnectionAsync();
        using var columns = connection.CreateCommand();
        columns.CommandText = "SELECT COUNT(*) FROM pragma_table_info('download_base') WHERE name = 'version'";
        Assert.Equal(0L, await columns.ExecuteScalarAsync(token));
    }

    private sealed class ShutdownClock : IClock
    {
        public Action? Shutdown { get; set; }
        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) =>
            Task.Delay(delay, cancellationToken);

        public DateTimeOffset UtcNow
        {
            get
            {
                Shutdown?.Invoke();
                return DateTimeOffset.UnixEpoch;
            }
        }
    }

    [Fact]
    public async Task StorageMaintenancePreservesTheOnlyCopyOfThePreResetDatabase()
    {
        var token = TestContext.Current.CancellationToken;
        var data = Environment.GetEnvironmentVariable("DOWNKYI_DATA_DIR");
        Assert.False(string.IsNullOrWhiteSpace(data));
        var dbRoot = Path.GetDirectoryName(Storage.ApplicationStorage.GetDbPath())!;
        Assert.Equal(Path.GetFullPath(Path.Combine(data, "Storage")), dbRoot);
        var folder = Directory.CreateDirectory(Path.Combine(dbRoot, "review-" + Guid.NewGuid().ToString("N"))).FullName;
        var file = Path.Combine(folder, "Data.db");
        string Connection(string path) => new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();
        async Task<long> CountMarkersAsync(string path)
        {
            Assert.True(File.Exists(path));
            using var input = new SqliteConnection(Connection(path));
            await input.OpenAsync(token).ConfigureAwait(false);
            using var query = input.CreateCommand();
            query.CommandText = "SELECT COUNT(*) FROM sqlite_schema WHERE name = 'original_fixture'";
            return Assert.IsType<long>(await query.ExecuteScalarAsync(token).ConfigureAwait(false));
        }

        await _fixture.CreateIncompatibleLegacyDatabaseAsync();
        using (var original = await _fixture.OpenReadOnlyConnectionAsync())
        using (var target = new SqliteConnection(Connection(file)))
        {
            await target.OpenAsync(token);
            original.BackupDatabase(target);
            using var marker = target.CreateCommand();
            marker.CommandText = "CREATE TABLE original_fixture (id TEXT); INSERT INTO original_fixture VALUES ('prior')";
            await marker.ExecuteNonQueryAsync(token);
        }
        using var store = new SqliteDownloadTaskStore(new SqliteDownloadTaskStoreOptions(file), _fixture.Clock);
        await Assert.ThrowsAsync<DownloadStoreProjectionException>(() => store.InitializeAsync(token));
        await store.BackupAndResetAsync(token);
        Assert.Equal(0, await CountMarkersAsync(file));
        var backupDir = Path.Combine(folder, "Backup");
        var backups = Directory.GetFiles(backupDir, "Data.db.schema-*.bak");
        Assert.NotEmpty(backups);
        foreach (var copy in backups)
        {
            Assert.Equal(1, await CountMarkersAsync(copy));
            File.SetLastWriteTimeUtc(copy, DateTime.UtcNow.AddDays(-2));
        }
        await Storage.ApplicationStorage.RunMaintenanceAsync(token);
        Assert.All(backups, copy => Assert.True(File.Exists(copy)));
        foreach (var copy in backups) File.SetLastWriteTimeUtc(copy, DateTime.UtcNow.AddDays(-4));
        await Storage.ApplicationStorage.RunMaintenanceAsync(token);
        using var pool = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = file,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = 5
        }.ToString());
        SqliteConnection.ClearPool(pool);
        foreach (var copy in backups) Assert.Equal(1, await CountMarkersAsync(copy));
        Assert.Equal(0, await CountMarkersAsync(file));

        var pending = new Storage.Database.DatabaseBackupStore(file, _fixture.Clock);
        await pending.RemoveExpiredAsync(token);
        var unannounced = await pending.ListAsync(token);
        Assert.Equal(backups.Length, unannounced.Count);
        await pending.AcknowledgeAsync(unannounced, token);
        var expiry = _fixture.Clock.UtcNow.AddDays(3);
        var almost = new Storage.Database.DatabaseBackupStore(file,
            new SqliteDownloadStoreFixture.TestClock(expiry.AddMilliseconds(-1)));
        Assert.Equal(TimeSpan.FromMilliseconds(1), await almost.RemoveExpiredAsync(token));
        foreach (var backup in await almost.ListAsync(token))
            Assert.Equal(1, await CountMarkersAsync(Path.Combine(backupDir, backup.Name)));

        var due = new Storage.Database.DatabaseBackupStore(file, new SqliteDownloadStoreFixture.TestClock(expiry));
        await due.RemoveExpiredAsync(token);
        Assert.Empty(Directory.GetFiles(backupDir, "*.bak"));
        Assert.Equal(0, await CountMarkersAsync(file));
    }

    private readonly SqliteDownloadStoreFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    [Theory]
    [InlineData("""{"downloadVideo":true,"selectedSubtitleTrackIds":"bad"}""")]
    [InlineData("""{"downloadVideo":true,"selectedSubtitleTrackIds":["bad"]}""")]
    [InlineData("""{"downloadVideo":true,"defaultSubtitleTrackId":"bad"}""")]
    [InlineData("""{"downloadVideo":true,"mediaKind":"unknown"}""")]
    [InlineData("""{"downloadVideo":true,"mediaKind":7}""")]
    [InlineData("""{"downloadDanmaku":true,"danmakuOutputFormat":"ass"}""")]
    [InlineData("""{"downloadDanmaku":true,"danmakuOutputFormat":0}""")]
    [InlineData("""{"downloadDanmaku":true,"danmakuOutputFormat":4}""")]
    public async Task InvalidRequestedContentIsQuarantinedWithoutHidingValidRecords(string payload)
    {
        using var store = _fixture.CreateStore();
        Assert.True((await store.AddAsync(
            _fixture.CreatePausedTask("valid-selection"),
            TestContext.Current.CancellationToken)).IsSuccess);
        Assert.True((await store.AddAsync(
            _fixture.CreatePausedTask("corrupt-selection"),
            TestContext.Current.CancellationToken)).IsSuccess);
        await _fixture.CorruptRequestedAssetsAsync("corrupt-selection", payload);

        var restored = Assert.Single(
            await store.GetUnfinishedAsync(TestContext.Current.CancellationToken));
        var quarantine = Assert.Single(
            await store.GetQuarantinedRecordsAsync(TestContext.Current.CancellationToken));

        Assert.Equal("valid-selection", restored.Id.Value);
        Assert.Equal("corrupt-selection", quarantine.RecordId);
        Assert.Equal("need_download_content", quarantine.FieldName);
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("""{"Version":1,"Title":"x","Plot":"x","Year":"2026","Genres":null,"Tags":[],"Actors":[],"BilibiliId":null,"Premiered":"","Ratings":[]}""")]
    public async Task CorruptModernNfoRequestIsQuarantined(string payload)
    {
        using var store = _fixture.CreateStore();
        Assert.True((await store.AddAsync(
            _fixture.CreatePausedTask("valid-nfo-sibling"),
            TestContext.Current.CancellationToken)).IsSuccess);
        Assert.True((await store.AddAsync(
            _fixture.CreatePausedTask("corrupt-nfo", nfoRequest: SqliteDownloadStoreFixture.CreateNfoRequest()),
            TestContext.Current.CancellationToken)).IsSuccess);
        await _fixture.ReplaceNfoRequestAsync("corrupt-nfo", payload);

        Assert.Equal(
            "valid-nfo-sibling",
            Assert.Single(await store.GetUnfinishedAsync(TestContext.Current.CancellationToken)).Id.Value);
        var quarantine = Assert.Single(
            await store.GetQuarantinedRecordsAsync(TestContext.Current.CancellationToken));
        Assert.Equal("corrupt-nfo", quarantine.RecordId);
        Assert.Equal("nfo_request", quarantine.FieldName);
        Assert.DoesNotContain(payload, quarantine.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InitializationHonorsCancellationBeforeOpeningDatabase()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        using var store = _fixture.CreateStore();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.InitializeAsync(cancellation.Token));

        Assert.False(File.Exists(Path.Combine(_fixture.TempDirectory, "download.db")));
    }

    [Fact]
    public async Task ProjectionSqlFailureRollsBackAndKeepsBackup()
    {
        await _fixture.CreateIncompatibleLegacyDatabaseAsync();
        using var store = _fixture.CreateStore();

        await Assert.ThrowsAsync<DownloadStoreProjectionException>(() =>
            store.InitializeAsync(TestContext.Current.CancellationToken));

        using var connection = await _fixture.OpenReadOnlyConnectionAsync().ConfigureAwait(true);
        using var columns = connection.CreateCommand();
        columns.CommandText = "SELECT COUNT(*) FROM pragma_table_info('download_base') WHERE name = 'version'";
        Assert.Equal(0L, await columns.ExecuteScalarAsync(TestContext.Current.CancellationToken));
        Assert.Single(Directory.GetFiles(
            Path.Combine(_fixture.TempDirectory, "Backup"),
            "download.db.schema-*.bak"));
    }

    [Fact]
    public async Task ProjectionFailureCanBackupAndResetToAnEmptyStore()
    {
        await _fixture.CreateIncompatibleLegacyDatabaseAsync();
        using var store = _fixture.CreateStore();
        await Assert.ThrowsAsync<DownloadStoreProjectionException>(() =>
            store.InitializeAsync(TestContext.Current.CancellationToken));

        await store.BackupAndResetAsync(TestContext.Current.CancellationToken);

        Assert.Empty(await store.GetUnfinishedAsync(TestContext.Current.CancellationToken));
        Assert.Empty((await store.GetHistoryPageAsync(
            null,
            10,
            TestContext.Current.CancellationToken)).Items);
        Assert.Single(Directory.GetFiles(
            Path.Combine(_fixture.TempDirectory, "Backup"),
            "download.db.schema-*.bak"));
    }

    [Fact]
    public async Task MissingRequiredSourceColumnIsRejectedBeforeProjectionCommit()
    {
        using (var current = _fixture.CreateStore())
        {
            await current.InitializeAsync(TestContext.Current.CancellationToken);
        }
        using (var connection = await _fixture.OpenConnectionAsync(readOnly: false))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "ALTER TABLE download_base DROP COLUMN bvid";
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        using var reopened = _fixture.CreateStore();
        await Assert.ThrowsAsync<DownloadStoreProjectionException>(() =>
            reopened.InitializeAsync(TestContext.Current.CancellationToken));

        Assert.DoesNotContain("bvid", await _fixture.ReadTableColumnsAsync("download_base"));
    }

    [Fact]
    public async Task CorruptRecordIsQuarantinedWithoutHidingValidRecordsOrPrivateData()
    {
        const string sensitiveValue = "C:\\Users\\private-user\\Downloads\\secret";
        using var store = _fixture.CreateStore();
        Assert.True((await store.AddAsync(
            _fixture.CreatePausedTask("valid"),
            TestContext.Current.CancellationToken)).IsSuccess);
        Assert.True((await store.AddAsync(
            _fixture.CreatePausedTask("corrupt"),
            TestContext.Current.CancellationToken)).IsSuccess);
        await _fixture.CorruptRequestedAssetsAsync("corrupt", sensitiveValue);

        var tasks = await store.GetUnfinishedAsync(TestContext.Current.CancellationToken);
        var quarantine = Assert.Single(
            await store.GetQuarantinedRecordsAsync(TestContext.Current.CancellationToken));

        Assert.Equal("valid", Assert.Single(tasks).Id.Value);
        Assert.Equal("corrupt", quarantine.RecordId);
        Assert.Equal("need_download_content", quarantine.FieldName);
        Assert.DoesNotContain(sensitiveValue, quarantine.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DisposeDoesNotClearProviderPoolOwnedBySiblingConnections()
    {
        var databasePath = Path.Combine(_fixture.TempDirectory, "download.db");
        var store = _fixture.CreateStore();
        await store.InitializeAsync(TestContext.Current.CancellationToken);
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = 5
        }.ToString();

        using (var sibling = new SqliteConnection(connectionString))
        {
            await sibling.OpenAsync(TestContext.Current.CancellationToken);
            await using var createProbe = sibling.CreateCommand();
            createProbe.CommandText = "CREATE TEMP TABLE pool_owner_probe(value INTEGER);";
            await createProbe.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        store.Dispose();

        using var observer = new SqliteConnection(connectionString);
        await observer.OpenAsync(TestContext.Current.CancellationToken);
        await using var findProbe = observer.CreateCommand();
        findProbe.CommandText =
            "SELECT COUNT(*) FROM sqlite_temp_master WHERE type = 'table' AND name = 'pool_owner_probe';";

        Assert.Equal(
            1L,
            (long)(await findProbe.ExecuteScalarAsync(TestContext.Current.CancellationToken))!);
    }

    [Fact]
    public async Task DisposedStoreReportsThePublicStoreAsObjectName()
    {
        var store = _fixture.CreateStore();
        await store.InitializeAsync(TestContext.Current.CancellationToken);
        store.Dispose();

        var operation = store.GetUnfinishedAsync(TestContext.Current.CancellationToken);
        var exception = await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await operation.ConfigureAwait(true));

        Assert.Equal(typeof(SqliteDownloadTaskStore).FullName, exception.ObjectName);
    }
}
