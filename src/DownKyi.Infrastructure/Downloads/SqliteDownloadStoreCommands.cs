using DownKyi.Application.Downloads;
using DownKyi.Domain.Downloads;
using DownKyi.Domain.Results;

namespace DownKyi.Infrastructure.Downloads;

internal sealed class SqliteDownloadStoreCommands(SqliteDownloadStoreDatabase database)
{
    private readonly SqliteDownloadStoreDatabase _database = database;

    public Task<OperationResult> UpdateFromAsync(
        DownloadTask previous,
        DownloadTask task,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(task);
        ArgumentOutOfRangeException.ThrowIfNotEqual(task.Id, previous.Id);
        if (task.Phase is not (DownloadPhase.Queued or DownloadPhase.Downloading or DownloadPhase.Pausing or DownloadPhase.Paused) ||
            task.Version - previous.Version != 1 || task.CreatedAtUtc != previous.CreatedAtUtc ||
            previous.Failure != null || previous.Completion != null ||
            !ReferenceEquals(task.Metadata, previous.Metadata) || !ReferenceEquals(task.Plan, previous.Plan) ||
            !ReferenceEquals(task.Output, previous.Output))
        {
            return UpdateAsync(task, previous.Version, cancellationToken);
        }

        return _database.ExecuteTransactionAsync(
            async (connection, transaction, token) =>
            {
                var changed = await DownloadTaskSqlWriter
                    .UpdateActivityAsync(connection, transaction, task, previous, token)
                    .ConfigureAwait(false);
                return changed
                    ? OperationResult.Success()
                    : DownloadStoreOperationResults.Conflict(task.Id, "has changed since it was loaded");
            },
            cancellationToken);
    }

    public Task<OperationResult> UpdateAsync(
        DownloadTask task,
        long expectedVersion,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (task.Phase == DownloadPhase.Completed)
        {
            throw new ArgumentException(
                "Completed tasks must be committed through the history transition.",
                nameof(task));
        }
        ArgumentOutOfRangeException.ThrowIfNegative(expectedVersion);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(expectedVersion, task.Version);

        return _database.ExecuteTransactionAsync(
            async (connection, transaction, token) =>
            {
                if (task.Phase == DownloadPhase.Queued)
                {
                    using var cleanup = connection.CreateCommand();
                    cleanup.Transaction = transaction;
                    cleanup.CommandText = """
                        INSERT INTO download_staging_cleanup(task_id, output_base_path, staging_token)
                        SELECT id, file_path, staging_token FROM download_base
                        WHERE id = @id AND version = @version AND staging_token <> @new_token
                        """;
                    cleanup.Parameters.AddWithValue("@id", task.Id.Value);
                    cleanup.Parameters.AddWithValue("@version", expectedVersion);
                    cleanup.Parameters.AddWithValue("@new_token", task.Output.StagingToken);
                    await cleanup.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                var deleting = task.Phase == DownloadPhase.Deleted;
                var updated = deleting
                    ? await DownloadTaskSqlWriter.DeleteBaseAsync(connection, transaction, task.Id, expectedVersion, token)
                        .ConfigureAwait(false)
                    : await DownloadTaskSqlWriter.UpdateBaseAsync(connection, transaction, task, expectedVersion, token)
                        .ConfigureAwait(false);
                if (updated == 0)
                {
                    return DownloadStoreOperationResults.Conflict(
                        task.Id,
                        "has changed since it was loaded");
                }

                if (!deleting)
                {
                    await DownloadTaskSqlWriter
                        .UpsertDownloadingAsync(connection, transaction, task, token)
                        .ConfigureAwait(false);
                }

                return OperationResult.Success();
            },
            cancellationToken, index => index.SetActive(task));
    }

    public Task<OperationResult> CompleteAsync(
        DownloadTask task,
        DownloadHistoryRecord history,
        long expectedVersion,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedVersion);
        if (task.Phase != DownloadPhase.Completed || task.Id != history.Id)
        {
            throw new ArgumentException(
                "The completed task and history record must describe the same task.",
                nameof(task));
        }

        return _database.ExecuteTransactionAsync(
            async (connection, transaction, token) =>
            {
                var deleted = await DownloadTaskSqlWriter.DeleteBaseAsync(connection, transaction, task.Id, expectedVersion, token)
                    .ConfigureAwait(false);
                if (deleted == 0)
                {
                    return DownloadStoreOperationResults.Conflict(
                        task.Id,
                        "has changed since it was loaded");
                }

                if (!await DownloadHistorySqlWriter
                        .InsertAsync(connection, transaction, history, token)
                        .ConfigureAwait(false))
                {
                    return DownloadStoreOperationResults.Conflict(task.Id, "already has history");
                }

                // The same commit that retires the active task transfers ownership
                // of its staging directory. History deletion cannot discard this receipt.
                using var cleanup = connection.CreateCommand();
                cleanup.Transaction = transaction;
                cleanup.CommandText = """
                    INSERT INTO download_staging_cleanup(task_id, output_base_path, staging_token)
                    VALUES (@id, @base_path, @staging_token)
                    """;
                cleanup.Parameters.AddWithValue("@id", task.Id.Value);
                cleanup.Parameters.AddWithValue("@base_path", task.Output.BasePath);
                cleanup.Parameters.AddWithValue("@staging_token", task.Output.StagingToken);
                await cleanup.ExecuteNonQueryAsync(token).ConfigureAwait(false);

                return OperationResult.Success();
            },
            cancellationToken, index =>
            {
                index.RemoveActive(task.Id);
                index.AddHistory(history);
            });
    }

    public async Task<OperationResult> CompleteStagingCleanupAsync(
        DownloadStagingCleanup cleanup,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM download_staging_cleanup
            WHERE task_id = @id AND output_base_path = @base_path AND staging_token = @staging_token
            """;
        command.Parameters.AddWithValue("@id", cleanup.TaskId.Value);
        command.Parameters.AddWithValue("@base_path", cleanup.OutputBasePath);
        command.Parameters.AddWithValue("@staging_token", cleanup.StagingToken);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return OperationResult.Success();
    }

    public Task<OperationResult> AddHistoryAsync(
        DownloadHistoryRecord history,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(history);
        var inserted = false;
        return _database.ExecuteTransactionAsync(
            async (connection, transaction, token) =>
            {
                using (var active = connection.CreateCommand())
                {
                    active.Transaction = transaction;
                    active.CommandText = "SELECT EXISTS (SELECT 1 FROM download_base WHERE id = @id)";
                    active.Parameters.AddWithValue("@id", history.Id.Value);
                    if (Convert.ToInt64(
                            await active.ExecuteScalarAsync(token).ConfigureAwait(false),
                            System.Globalization.CultureInfo.InvariantCulture) != 0)
                    {
                        return DownloadStoreOperationResults.Conflict(
                            history.Id,
                            "already exists as an active task");
                    }
                }

                if (await DownloadHistorySqlWriter.InsertAsync(connection, transaction, history, token)
                        .ConfigureAwait(false))
                {
                    inserted = true;
                    return OperationResult.Success();
                }

                using var existing = connection.CreateCommand();
                existing.Transaction = transaction;
                existing.CommandText = DownloadHistoryRecordMapper.SelectColumns + "\n" + $"""
                    WHERE h.id = @id AND h.cid = @cid
                      AND {SqliteDownloadStoreQuarantine.ExcludeDownloadHistoryRecordSql}
                    """;
                existing.Parameters.AddWithValue("@id", history.Id.Value);
                existing.Parameters.AddWithValue("@cid", history.Cid);
                using var reader = await existing.ExecuteReaderAsync(token).ConfigureAwait(false);
                if (!await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    return DownloadStoreOperationResults.Conflict(history.Id, "has no matching readable history");
                }

                _ = new DownloadHistoryRecordMapper().Read(reader);
                return OperationResult.Success();
            },
            cancellationToken, index =>
            {
                if (inserted) index.AddHistory(history);
            });
    }

    public Task<OperationResult> DeleteAsync(
        DownloadTaskId taskId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(taskId);
        return _database.ExecuteTransactionAsync(
            async (connection, transaction, token) =>
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "DELETE FROM download_base WHERE id = @id";
                command.Parameters.AddWithValue("@id", taskId.Value);
                var changed = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                return changed == 0
                    ? DownloadStoreOperationResults.NotFound(taskId)
                    : OperationResult.Success();
            },
            cancellationToken, index => index.RemoveActive(taskId));
    }

    public Task<OperationResult> DeleteHistoryAsync(
        DownloadTaskId taskId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(taskId);
        DownloadDuplicateKey? key = null;
        var unreadable = false;
        return _database.ExecuteTransactionAsync(
            async (connection, transaction, token) =>
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                const string delete = "DELETE FROM download_history WHERE id = @id RETURNING ";
                const string visible = """
                    , NOT EXISTS (
                        SELECT 1 FROM download_quarantine
                        WHERE source_table = 'download_history' AND record_id = @id) AS visible
                    """;
                // Until the scan has validated this row, it may be a corrupt copy of a valid key.
                var indexed = _database.DuplicateIndex.HistoryCount.HasValue;
                if (indexed) command.CommandText = delete + "cid, requested_content" + visible;
                else command.CommandText = delete + "*" + visible;
                command.Parameters.AddWithValue("@id", taskId.Value);
                using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
                if (!await reader.ReadAsync(token).ConfigureAwait(false))
                    return DownloadStoreOperationResults.NotFound(taskId);

                if (reader.GetBoolean(reader.GetOrdinal("visible")))
                {
                    try
                    {
                        var mapper = new DownloadHistoryRecordMapper();
                        key = indexed ? mapper.ReadDuplicateKey(reader) : mapper.ReadIndexEntry(reader);
                    }
                    catch (DownloadRecordCorruptException)
                    {
                        unreadable = true;
                    }
                }
                return OperationResult.Success();
            },
            cancellationToken, index =>
            {
                if (unreadable) index.InvalidateHistory();
                else if (key.HasValue) index.RemoveHistory(key.Value);
            });
    }

    public Task<OperationResult> ClearHistoryAsync(CancellationToken cancellationToken)
    {
        return _database.ExecuteTransactionAsync(
            async (connection, transaction, token) =>
            {
                const string sql = "DELETE FROM download_history;";
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = sql;
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                return OperationResult.Success();
            },
            cancellationToken, static index => index.ClearHistory());
    }
}
