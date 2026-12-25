using DownKyi.Infrastructure.Downloads;
using DownKyi.Infrastructure.Storage;
using DownKyi.Infrastructure.Storage.Database;
using Microsoft.Data.Sqlite;

namespace DownKyi.Infrastructure.Tests;

public sealed class DatabaseBackupStoreTests : IDisposable
{
    private readonly SqliteDownloadStoreFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    [Fact]
    public async Task RetryingBeforeTheNoticeReusesOnlyAnIdenticalSnapshot()
    {
        var token = TestContext.Current.CancellationToken;
        var path = Path.Combine(_fixture.TempDirectory, "Data.db");
        Directory.CreateDirectory(_fixture.TempDirectory);
        var store = new DatabaseBackupStore(path, _fixture.Clock);
        using var source = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false
        }.ToString());
        await source.OpenAsync(token);
        using var command = source.CreateCommand();
        command.CommandText = "CREATE TABLE marker (n INTEGER); INSERT INTO marker VALUES (1);";
        await command.ExecuteNonQueryAsync(token);
        await DownloadStoreBackup.CreateAsync(source, path, _fixture.Clock, token);
        var later = new SqliteDownloadStoreFixture.TestClock(_fixture.Clock.UtcNow.AddMinutes(1));
        await DownloadStoreBackup.CreateAsync(source, path, later, token);
        Assert.Single(await store.ListAsync(token));
        command.CommandText = "INSERT INTO marker VALUES (2);";
        await command.ExecuteNonQueryAsync(token);
        await DownloadStoreBackup.CreateAsync(source, path, _fixture.Clock, token);
        var counts = new List<long>();
        foreach (var backup in await store.ListAsync(token))
        {
            using var snapshot = new SqliteDatabase(Path.Combine(store.GetOrCreateDirectory(), backup.Name));
            snapshot.ExecuteQuery(query => query.CommandText = "SELECT COUNT(*) FROM marker", reader =>
            {
                Assert.True(reader.Read());
                counts.Add(reader.GetInt64(0));
            });
        }
        Assert.Equal([1L, 2L], counts.Order());
        Assert.Empty(Directory.GetFiles(_fixture.TempDirectory, "*.tmp"));
    }

    [Fact]
    public async Task OnlyPublishedApplicationBackupsEnterRetentionAndNewFilesStayPending()
    {
        var token = TestContext.Current.CancellationToken;
        var database = Path.Combine(_fixture.TempDirectory, "Data.db");
        var store = new DatabaseBackupStore(database, _fixture.Clock);
        var folder = store.GetOrCreateDirectory();
        var old = Path.Combine(folder, "Data.db.schema-20241225T091520333Z.bak");
        var legacy = new DatabaseBackupStore(Path.Combine(_fixture.TempDirectory, "Download_debug.db"), _fixture.Clock).GetMigrationBackupPath();
        var unrelated = new[]
        {
            Path.Combine(folder, "manual.db"),
            Path.Combine(folder, "preferences.bak"),
            Path.Combine(folder, "Data.db.schema-20260229T091520333Z.bak"),
            Path.Combine(folder, "Data.db.schema-20241225T091520333Z.expires-20251325T091520333Z.bak"),
            Path.Combine(folder, "Download_migrated_manual.db"),
            Path.Combine(folder, "Download_migrated_" + Guid.NewGuid().ToString("N") + ".db.tmp"),
            Path.Combine(Directory.CreateDirectory(Path.Combine(folder, "mine")).FullName, Path.GetFileName(old)),
            database,
            database + "-wal",
            database + "-shm"
        };
        foreach (var path in unrelated.Append(old).Append(legacy))
            await File.WriteAllTextAsync(path, "keep", token);

        File.SetLastWriteTimeUtc(old, _fixture.Clock.UtcNow.AddMonths(-2).UtcDateTime);
        Assert.Equal(TimeSpan.FromDays(3), await store.RemoveExpiredAsync(token));
        var shown = await store.ListAsync(token);
        Assert.Equal(2, shown.Count);
        Assert.Equal(0, await store.ClearAsync(shown, token));
        var late = new DatabaseBackupStore(Path.Combine(_fixture.TempDirectory, "Download.db"), _fixture.Clock).GetMigrationBackupPath();
        await File.WriteAllTextAsync(late, "new", token);
        await store.AcknowledgeAsync(shown, token);
        var confirmed = await store.ListAsync(token);
        Assert.Equal(Path.GetFileName(late), Assert.Single(confirmed, item => item.ExpiresAt == null).Name);
        Assert.All(confirmed.Where(item => item.ExpiresAt != null),
            item => Assert.Equal(_fixture.Clock.UtcNow.AddDays(3), item.ExpiresAt));
        await store.AcknowledgeAsync(confirmed, token);
        Assert.Equal(2, await store.ClearAsync(confirmed, token));
        Assert.Single(await store.ListAsync(token));
        foreach (var path in unrelated) Assert.Equal("keep", await File.ReadAllTextAsync(path, token));
    }

    [Fact]
    public async Task ConfirmationDoesNotAuthorizeDeletingAReplacementOrFollowingLinks()
    {
        var token = TestContext.Current.CancellationToken;
        var database = Path.Combine(_fixture.TempDirectory, "Data.db");
        var store = new DatabaseBackupStore(database, _fixture.Clock);
        var folder = store.GetOrCreateDirectory();
        var saved = Path.Combine(folder, "Data.db.schema-20261225T091520333Z.bak");
        await File.WriteAllTextAsync(saved, "original", token);
        await store.AcknowledgeAsync(await store.ListAsync(token), token);
        var confirmed = await store.ListAsync(token);
        var target = Path.Combine(folder, Assert.Single(confirmed).Name);
        await File.WriteAllTextAsync(target, "replaced after opening confirmation", token);
        Assert.Equal(0, await store.ClearAsync(confirmed, token));
        Assert.True(File.Exists(target));
        if (!OperatingSystem.IsWindows())
        {
            var moved = folder + "-moved";
            Directory.Move(folder, moved);
            Directory.CreateSymbolicLink(folder, moved);
            await Assert.ThrowsAsync<IOException>(() => store.RemoveExpiredAsync(token));
            Assert.True(File.Exists(target));
        }
    }

    [Fact]
    public async Task ExistingMigrationFingerprintSurvivesClearingItsOriginalBackup()
    {
        var token = TestContext.Current.CancellationToken;
        var source = Directory.CreateDirectory(Path.Combine(_fixture.TempDirectory, "old", "Storage")).FullName;
        var target = Path.Combine(_fixture.TempDirectory, "new", "Storage");
        var original = Path.Combine(source, "Download.db");
        var migrated = Path.Combine(target, "Download.db");
        await File.WriteAllTextAsync(original, "prior installation", token);
        var fingerprint = SqliteDatabase.GetMigrationReceiptPath(original).Split(".migrated-", StringSplitOptions.None)[^1];
        var store = new DatabaseBackupStore(Path.Combine(target, "Data.db"), _fixture.Clock);
        var backup = Path.Combine(store.GetOrCreateDirectory(), $"Download_migrated_{fingerprint}_{Guid.NewGuid():N}.db");
        File.Copy(original, backup);
        ApplicationDataPaths.CopyDirectoryIfMissing(source, target);
        Assert.False(File.Exists(migrated));
        await store.AcknowledgeAsync(await store.ListAsync(token), token);
        Assert.Equal(1, await store.ClearAsync(await store.ListAsync(token), token));
        ApplicationDataPaths.CopyDirectoryIfMissing(source, target);
        Assert.False(File.Exists(migrated));
        await File.WriteAllTextAsync(original, "later installation", token);
        ApplicationDataPaths.CopyDirectoryIfMissing(source, target);
        Assert.Equal("later installation", await File.ReadAllTextAsync(migrated, token));
    }

    [Fact]
    public void LegacyDataCopyDoesNotRepopulateTheBackupFolderAfterCleanup()
    {
        var oldRoot = Path.Combine(_fixture.TempDirectory, "old", "Storage");
        var oldBackups = Directory.CreateDirectory(Path.Combine(oldRoot, "Backup"));
        var source = Path.Combine(oldBackups.FullName, "Data.db.schema-20241225T091520333Z.bak");
        var target = Path.Combine(_fixture.TempDirectory, "new", "Storage");
        File.WriteAllText(source, "original");
        ApplicationDataPaths.CopyDirectoryIfMissing(oldRoot, target);
        Assert.False(Directory.Exists(Path.Combine(target, "Backup")));
        Assert.True(File.Exists(source));
    }
}
