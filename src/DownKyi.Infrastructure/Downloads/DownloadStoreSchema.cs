using DownKyi.Application.Time;
using Microsoft.Data.Sqlite;

namespace DownKyi.Infrastructure.Downloads;

internal static class DownloadStoreSchema
{
    public static async Task InitializeAsync(
        SqliteConnection connection,
        string databasePath,
        bool databaseExisted,
        IClock clock,
        CancellationToken cancellationToken)
    {
        var shape = await DownloadStoreShapeReader
            .ReadAsync(connection, cancellationToken)
            .ConfigureAwait(false);
        if (!shape.IsCurrent && !shape.IsNew && databaseExisted)
        {
            await DownloadStoreBackup
                .CreateAsync(connection, databasePath, clock, cancellationToken)
                .ConfigureAwait(false);
        }
        if (!shape.IsNew && !DownloadStoreTargetSchema.HasRequiredProjectionInputs(shape))
        {
            throw new DownloadStoreProjectionException(
                "The download database is missing columns required to preserve its records.");
        }

        using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        await CurrentDownloadStoreWriter
            .ProjectAsync(connection, transaction, shape, cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
}
