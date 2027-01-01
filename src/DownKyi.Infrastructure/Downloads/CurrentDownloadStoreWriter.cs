using Microsoft.Data.Sqlite;

namespace DownKyi.Infrastructure.Downloads;

internal static class CurrentDownloadStoreWriter
{
    public static async Task ProjectAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        DownloadStoreShape shape,
        CancellationToken cancellationToken)
    {
        await AlignTablesAsync(connection, transaction, shape, cancellationToken).ConfigureAwait(false);
        if (!shape.IsNew)
        {
            await RepairStagingTokensAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        }
        if (shape.HasTable("downloaded"))
        {
            await ProjectHistoryAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        }
        await EnsureIndexesAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
    }

    private static async Task AlignTablesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        DownloadStoreShape shape,
        CancellationToken cancellationToken)
    {
        foreach (var table in DownloadStoreTargetSchema.Tables)
        {
            if (!shape.HasTable(table.Name))
            {
                using var create = table.CreateTable();
                create.Connection = connection;
                create.Transaction = transaction;
                await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            foreach (var column in table.AddedColumns)
            {
                if (shape.HasColumn(table.Name, column.Name))
                {
                    continue;
                }

                using var add = column.AddColumn();
                add.Connection = connection;
                add.Transaction = transaction;
                await add.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS download_quarantine (
                quarantine_id      INTEGER PRIMARY KEY AUTOINCREMENT,
                source_table       TEXT NOT NULL,
                record_id          TEXT NOT NULL,
                field_name         TEXT NOT NULL,
                reason             TEXT NOT NULL,
                quarantined_at_utc INTEGER NOT NULL,
                UNIQUE(source_table, record_id)
            );

            DROP TABLE IF EXISTS download_schema_migrations;
            DROP TABLE IF EXISTS download_upgrade_admission_gate;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task RepairStagingTokensAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE download_base
            SET staging_token = lower(hex(randomblob(16)))
            WHERE staging_token IS NULL
               OR length(staging_token) <> 32
               OR staging_token GLOB '*[^0-9A-Fa-f]*'
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ProjectHistoryAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM download_quarantine
            WHERE source_table = 'downloaded'
              AND record_id IN (SELECT id FROM downloading);

            DELETE FROM downloaded
            WHERE id IN (SELECT id FROM downloading);

            INSERT OR IGNORE INTO download_history
                (id, cid, zone_id, [order], main_title, name, duration,
                 video_codec_name, resolution, audio_codec, file_size,
                 published_artifacts, finished_timestamp, finished_time,
                 max_speed_display)
            SELECT
                db.id, db.cid, db.zone_id, db.[order], db.main_title, db.name,
                db.duration, db.video_codec_name, db.resolution, db.audio_codec,
                db.file_size, db.published_artifacts, d.finished_timestamp,
                d.finished_time, d.max_speed_display
            FROM download_base db
            INNER JOIN downloaded d ON d.id = db.id;

            UPDATE download_quarantine
            SET source_table = 'download_history'
            WHERE source_table = 'downloaded'
              AND record_id IN (SELECT id FROM downloaded);

            DELETE FROM download_base
            WHERE id IN (SELECT id FROM downloaded);

            DROP TABLE downloaded;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static async Task EnsureIndexesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE INDEX IF NOT EXISTS ix_downloading_status
                ON downloading(download_status);
            CREATE INDEX IF NOT EXISTS ix_download_history_finished_timestamp
                ON download_history(finished_timestamp DESC, id DESC);
            CREATE INDEX IF NOT EXISTS ix_download_base_main_title_order
                ON download_base(main_title, [order]);
            CREATE INDEX IF NOT EXISTS ix_download_base_cid
                ON download_base(cid);
            CREATE INDEX IF NOT EXISTS ix_download_history_cid
                ON download_history(cid);
            CREATE INDEX IF NOT EXISTS ix_download_base_file_path
                ON download_base(file_path);
            CREATE INDEX IF NOT EXISTS ix_download_base_file_path_nocase
                ON download_base(file_path COLLATE NOCASE);
            DROP INDEX IF EXISTS ux_download_base_output_reservation;
            CREATE INDEX IF NOT EXISTS ix_download_base_output_reservation
                ON download_base(output_reservation_key)
                WHERE output_reservation_key IS NOT NULL;
            CREATE INDEX IF NOT EXISTS ix_download_base_unkeyed_output
                ON download_base(file_path)
                WHERE output_reservation_key IS NULL;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
