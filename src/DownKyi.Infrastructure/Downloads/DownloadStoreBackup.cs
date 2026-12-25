using DownKyi.Application.Time;
using DownKyi.Infrastructure.Storage.Database;
using Microsoft.Data.Sqlite;

namespace DownKyi.Infrastructure.Downloads;

internal static class DownloadStoreBackup
{
    public static async Task CreateAsync(
        SqliteConnection source,
        string databasePath,
        IClock clock,
        CancellationToken cancellationToken)
    {
        var backups = new DatabaseBackupStore(databasePath, clock);
        var backupPath = backups.GetSchemaBackupPath();
        cancellationToken.ThrowIfCancellationRequested();
        var staged = $"{databasePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = staged,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            }.ToString();
            using (var backup = new SqliteConnection(connectionString))
            {
                await backup.OpenAsync(cancellationToken).ConfigureAwait(false);
                source.BackupDatabase(backup);
            }
            backups.PublishSchemaBackup(staged, backupPath, cancellationToken);
        }
        finally
        {
            File.Delete(staged);
        }
    }
}
