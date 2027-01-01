using System.Text.Json;
using DownKyi.Application.Downloads;
using DownKyi.Application.Settings;
using DownKyi.Application.Time;
using DownKyi.Domain.Downloads;
using DownKyi.Domain.Results;
using Microsoft.Data.Sqlite;

namespace DownKyi.Infrastructure.Downloads;

internal sealed class SqliteDownloadStoreQueries(
    SqliteDownloadStoreDatabase database,
    IClock clock,
    Func<CancellationToken, Task>? onSnapshotOpened = null)
{
    private const int MaximumHistoryPageSize = 500;
    private readonly SqliteDownloadStoreDatabase _database = database;
    private readonly IClock _clock = clock;

    public async Task<IReadOnlyList<DownloadStagingCleanup>> GetPendingStagingCleanupAsync(
        CancellationToken cancellationToken)
    {
        using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT task_id, output_base_path, staging_token FROM download_staging_cleanup
            ORDER BY task_id, staging_token
            """;
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var cleanups = new List<DownloadStagingCleanup>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            cleanups.Add(new DownloadStagingCleanup(
                new DownloadTaskId(reader.GetString(0)), reader.GetString(1), reader.GetString(2)));
        }

        return cleanups;
    }

    public async Task<DownloadTask?> FindAsync(
        DownloadTaskId taskId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(taskId);
        using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = DownloadTaskSqlReader.SelectColumns + "\n" + $"""
            WHERE db.id = @id
              AND {SqliteDownloadStoreQuarantine.ExcludeDownloadingRecordSql}
            """;
        command.Parameters.AddWithValue("@id", taskId.Value);
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            return DownloadTaskRecordMapper.Read(reader);
        }
        catch (DownloadRecordCorruptException exception)
        {
            await reader.DisposeAsync().ConfigureAwait(false);
            await SqliteDownloadStoreQuarantine
                .RecordAsync(
                    connection,
                    "downloading",
                    taskId.Value,
                    exception,
                    _clock.UtcNow,
                    cancellationToken)
                .ConfigureAwait(false);
            using var lease = await _database.LockIndexAsync(cancellationToken).ConfigureAwait(false);
            _database.DuplicateIndex.RemoveActive(taskId);
            return null;
        }
    }

    public async Task<IReadOnlyList<DownloadTaskId>> GetInterruptedIdsAsync(CancellationToken cancellationToken)
    {
        using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT db.id
            FROM download_base db INNER JOIN downloading dl ON dl.id = db.id
            WHERE {SqliteDownloadStoreQuarantine.ExcludeDownloadingRecordSql}
              AND (dl.phase IN (@downloading, @pausing)
                   OR (dl.phase IS NULL AND dl.download_status IN (2, 4)))
            """;
        command.Parameters.AddWithValue("@downloading", (int)DownloadPhase.Downloading);
        command.Parameters.AddWithValue("@pausing", (int)DownloadPhase.Pausing);
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var ids = new List<DownloadTaskId>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = reader.GetString(0);
            if (!string.IsNullOrWhiteSpace(id)) ids.Add(new DownloadTaskId(id));
        }
        return ids;
    }

    public async ValueTask<DownloadDuplicateKind> FindDuplicateAsync(
        DownloadDuplicateKey key,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            using (await _database.LockIndexAsync(cancellationToken).ConfigureAwait(false))
            {
                if (_database.DuplicateIndex.TryFind(key, out var kind)) return kind;
            }

            await PrepareLookupAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private Task PrepareLookupAsync(CancellationToken cancellationToken) =>
        Task.Run(async () =>
        {
            using (await _database.LockIndexAsync(cancellationToken).ConfigureAwait(false))
            {
                var index = _database.DuplicateIndex;
                if (!index.ActiveLoaded)
                    index.RestoreActive(await ReadUnfinishedAsync(cancellationToken).ConfigureAwait(false));
            }
            await WarmHistoryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    public async Task<IReadOnlyList<DownloadTask>> GetUnfinishedAsync(CancellationToken cancellationToken)
    {
        using var lease = await _database.LockIndexAsync(cancellationToken).ConfigureAwait(false);
        var tasks = await ReadUnfinishedAsync(cancellationToken).ConfigureAwait(false);
        _database.DuplicateIndex.RestoreActive(tasks);
        return tasks;
    }

    public async Task WarmHistoryAsync(CancellationToken cancellationToken)
    {
        await _database.HistoryScanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await LoadHistorySnapshotAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _database.HistoryScanGate.Release();
        }
    }

    private const string SelectHistoryKeys = DownloadHistoryRecordMapper.SelectIndexColumns + "\nWHERE "
        + SqliteDownloadStoreQuarantine.ExcludeDownloadHistoryRecordSql;

    private async Task LoadHistorySnapshotAsync(CancellationToken cancellationToken)
    {
        var index = _database.DuplicateIndex;
        using (await _database.LockIndexAsync(cancellationToken).ConfigureAwait(false))
        {
            if (index.HistoryCount.HasValue) return;
        }

        using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = SelectHistoryKeys;
        SqliteDataReader reader;
        using (await _database.LockIndexAsync(cancellationToken).ConfigureAwait(false))
        {
            if (index.HistoryCount.HasValue) return;
            reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            index.BeginHistoryScan();
        }

        SqliteDownloadDuplicateIndex.HistorySnapshot? completed = null;
        try
        {
            using (reader)
            {
                if (onSnapshotOpened != null) await onSnapshotOpened(cancellationToken).ConfigureAwait(false);
                var snapshot = new SqliteDownloadDuplicateIndex.HistorySnapshot();
                var mapper = new DownloadHistoryRecordMapper();
                await ScanHistoryAsync(reader, row => snapshot.Add(mapper.ReadIndexEntry(row)), cancellationToken)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                completed = snapshot;
            }
        }
        finally
        {
            using var lease = await _database.LockIndexAsync(CancellationToken.None).ConfigureAwait(false);
            index.EndHistoryScan(completed);
        }
    }

    private async Task<IReadOnlyList<DownloadTask>> ReadUnfinishedAsync(CancellationToken cancellationToken)
    {
        using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = DownloadTaskSqlReader.SelectColumns + "\n" + $"""
            WHERE {SqliteDownloadStoreQuarantine.ExcludeDownloadingRecordSql}
            ORDER BY db.main_title COLLATE NOCASE, db.[order] ASC, db.id ASC
            """;
        return await ReadManyAsync(
            connection,
            command,
            "downloading",
            _clock.UtcNow,
            cancellationToken,
            restoring: true).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DownloadTask>> GetUnfinishedByCidAsync(
        long cid,
        CancellationToken cancellationToken)
    {
        using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.Parameters.AddWithValue("@cid", cid);
        command.CommandText = DownloadTaskSqlReader.SelectColumns + "\n" + $"""
            WHERE db.cid = @cid
              AND {SqliteDownloadStoreQuarantine.ExcludeDownloadingRecordSql}
            ORDER BY db.main_title COLLATE NOCASE, db.[order] ASC, db.id ASC
            """;
        return await ReadManyAsync(
            connection,
            command,
            "downloading",
            _clock.UtcNow,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DownloadTask>> GetUnfinishedByCidsAsync(
        IReadOnlyCollection<long> cids,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cids);
        var distinctCids = cids.Distinct().ToArray();
        if (distinctCids.Length == 0)
        {
            return [];
        }

        using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = DownloadTaskSqlReader.SelectColumns + "\n" + $"""
            WHERE db.cid IN (SELECT CAST(value AS INTEGER) FROM json_each(@cids))
              AND {SqliteDownloadStoreQuarantine.ExcludeDownloadingRecordSql}
            ORDER BY db.main_title COLLATE NOCASE, db.[order] ASC, db.id ASC
            """;
        command.Parameters.AddWithValue("@cids", JsonSerializer.Serialize(distinctCids));
        return await ReadManyAsync(
            connection,
            command,
            "downloading",
            _clock.UtcNow,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> GetHistoryPreviewCountAsync(int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        using (await _database.LockIndexAsync(cancellationToken).ConfigureAwait(false))
        {
            if (_database.DuplicateIndex.HistoryCount is { } count) return Math.Min(count, limit);
        }

        using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = SelectHistoryKeys;
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var mapper = new DownloadHistoryRecordMapper();
        var valid = 0;
        await ScanHistoryAsync(reader, row =>
        {
            _ = mapper.ReadIndexEntry(row);
            valid++;
        }, cancellationToken, limit).ConfigureAwait(false);
        return valid;
    }

    public async Task<DownloadHistoryPage> GetHistoryPageAsync(
        DownloadHistoryCursor? cursor,
        int pageSize,
        CancellationToken cancellationToken,
        DownloadFinishedSort sort = DownloadFinishedSort.DownloadDesc)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, MaximumHistoryPageSize);
        const string select = DownloadHistoryRecordMapper.SelectColumns + "\nWHERE "
            + SqliteDownloadStoreQuarantine.ExcludeDownloadHistoryRecordSql;
        const string ascending = " ORDER BY h.finished_timestamp ASC, h.id ASC LIMIT @limit";
        const string descending = " ORDER BY h.finished_timestamp DESC, h.id DESC LIMIT @limit";
        const string byTitle = " ORDER BY h.main_title COLLATE DOWNKYI_ORDINAL ASC, h.[order] ASC, h.id ASC LIMIT @limit";
        const string afterTime = " AND (h.finished_timestamp, h.id) > (@cursor_timestamp, @cursor_id)";
        const string beforeTime = " AND (h.finished_timestamp, h.id) < (@cursor_timestamp, @cursor_id)";
        const string afterTitle = " AND (h.main_title COLLATE DOWNKYI_ORDINAL, h.[order], h.id) > (@cursor_title, @cursor_order, @cursor_id)";
        using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (sort == DownloadFinishedSort.Number)
        {
            connection.CreateCollation("DOWNKYI_ORDINAL", string.CompareOrdinal);
        }
        using var command = connection.CreateCommand();
        var cursorTimestamp = command.Parameters.Add("@cursor_timestamp", SqliteType.Integer);
        var cursorId = command.Parameters.Add("@cursor_id", SqliteType.Text);
        var cursorTitle = command.Parameters.Add("@cursor_title", SqliteType.Text);
        var cursorOrder = command.Parameters.Add("@cursor_order", SqliteType.Integer);
        var limit = command.Parameters.Add("@limit", SqliteType.Integer);
        var targetCount = checked(pageSize + 1);
        var items = new List<DownloadHistoryRecord>(targetCount);
        var scanCursor = cursor;
        while (items.Count < targetCount)
        {
            switch (sort, scanCursor == null)
            {
                case (DownloadFinishedSort.DownloadAsc, true): command.CommandText = select + ascending; break;
                case (DownloadFinishedSort.DownloadAsc, false): command.CommandText = select + afterTime + ascending; break;
                case (DownloadFinishedSort.DownloadDesc, true): command.CommandText = select + descending; break;
                case (DownloadFinishedSort.DownloadDesc, false): command.CommandText = select + beforeTime + descending; break;
                case (DownloadFinishedSort.Number, true): command.CommandText = select + byTitle; break;
                case (DownloadFinishedSort.Number, false): command.CommandText = select + afterTitle + byTitle; break;
                default: throw new ArgumentOutOfRangeException(nameof(sort));
            }
            cursorTimestamp.Value = scanCursor?.FinishedTimestamp ?? 0;
            cursorId.Value = scanCursor?.TaskId.Value ?? string.Empty;
            cursorTitle.Value = scanCursor?.MainTitle ?? string.Empty;
            cursorOrder.Value = scanCursor?.Order ?? 0;
            var remainingCount = targetCount - items.Count;
            limit.Value = remainingCount;
            var batch = await ReadHistoryManyAsync(command, cancellationToken)
                .ConfigureAwait(false);
            items.AddRange(batch.Records);
            if (batch.RowsRead < remainingCount)
            {
                break;
            }

            if (batch.Records.Count > 0)
            {
                var last = batch.Records[^1];
                scanCursor = new DownloadHistoryCursor(last.FinishedTimestamp, last.Id, last.MainTitle, last.Order);
            }
        }

        var hasMore = items.Count > pageSize;
        if (hasMore)
        {
            items.RemoveAt(items.Count - 1);
        }

        DownloadHistoryCursor? nextCursor = null;
        if (hasMore && items.Count > 0)
        {
            var last = items[^1];
            nextCursor = new DownloadHistoryCursor(last.FinishedTimestamp, last.Id, last.MainTitle, last.Order);
        }

        return new DownloadHistoryPage(items, nextCursor);
    }

    public async Task<IReadOnlyList<DownloadHistoryRecord>> GetHistoryByCidAsync(
        long cid,
        CancellationToken cancellationToken)
    {
        using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.Parameters.AddWithValue("@cid", cid);
        command.CommandText = DownloadHistoryRecordMapper.SelectColumns + "\n" + $"""
            WHERE h.cid = @cid
              AND {SqliteDownloadStoreQuarantine.ExcludeDownloadHistoryRecordSql}
            ORDER BY h.finished_timestamp DESC, h.id DESC
            """;
        var result = await ReadHistoryManyAsync(command, cancellationToken).ConfigureAwait(false);
        return result.Records;
    }

    public async Task<IReadOnlyList<DownloadHistoryRecord>> GetHistoryByCidsAsync(
        IReadOnlyCollection<long> cids,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cids);
        var distinctCids = cids.Distinct().ToArray();
        if (distinctCids.Length == 0)
        {
            return [];
        }

        using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = DownloadHistoryRecordMapper.SelectColumns + "\n" + $"""
            WHERE h.cid IN (SELECT CAST(value AS INTEGER) FROM json_each(@cids))
              AND {SqliteDownloadStoreQuarantine.ExcludeDownloadHistoryRecordSql}
            ORDER BY h.finished_timestamp DESC, h.id DESC
            """;
        command.Parameters.AddWithValue("@cids", JsonSerializer.Serialize(distinctCids));
        var result = await ReadHistoryManyAsync(command, cancellationToken).ConfigureAwait(false);
        return result.Records;
    }

    private async Task<(IReadOnlyList<DownloadHistoryRecord> Records, int RowsRead)> ReadHistoryManyAsync(
        SqliteCommand command,
        CancellationToken cancellationToken)
    {
        var records = new List<DownloadHistoryRecord>();
        var mapper = new DownloadHistoryRecordMapper();
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rowsRead = await ScanHistoryAsync(reader, row => records.Add(mapper.Read(row)),
            cancellationToken).ConfigureAwait(false);
        return (records, rowsRead);
    }

    private async Task<int> ScanHistoryAsync(
        SqliteDataReader reader, Action<SqliteDataReader> accept, CancellationToken cancellationToken,
        int limit = int.MaxValue)
    {
        var corrupt = new List<string>();
        var rowsRead = 0;
        while (rowsRead - corrupt.Count < limit && await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rowsRead++;
            try
            {
                accept(reader);
            }
            catch (DownloadRecordCorruptException)
            {
                corrupt.Add(reader.GetString(reader.GetOrdinal("id")));
            }
        }

        if (corrupt.Count > 0)
        {
            await reader.DisposeAsync().ConfigureAwait(false);
            await _database.ExecuteImmediateTransactionAsync(
                (connection, transaction, token) =>
                    QuarantineCorruptHistoryAsync(connection, transaction, corrupt, _clock.UtcNow, token),
                cancellationToken).ConfigureAwait(false);
            using var lease = await _database.LockIndexAsync(cancellationToken).ConfigureAwait(false);
            _database.DuplicateIndex.InvalidateHistory();
        }

        return rowsRead;
    }

    private static async Task<OperationResult> QuarantineCorruptHistoryAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        List<string> ids,
        DateTimeOffset quarantinedAtUtc,
        CancellationToken cancellationToken)
    {
        using var query = connection.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = DownloadHistoryRecordMapper.SelectColumns + "\nWHERE h.id = @id";
        var id = query.Parameters.Add("@id", SqliteType.Text);
        var mapper = new DownloadHistoryRecordMapper();
        foreach (var recordId in ids)
        {
            id.Value = recordId;
            try
            {
                using var reader = await query.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    _ = mapper.Read(reader);
                }
            }
            catch (DownloadRecordCorruptException exception)
            {
                await SqliteDownloadStoreQuarantine.RecordAsync(
                    connection, "download_history", recordId, exception, quarantinedAtUtc, cancellationToken, transaction)
                    .ConfigureAwait(false);
            }
        }

        return OperationResult.Success();
    }

    private async Task<IReadOnlyList<DownloadTask>> ReadManyAsync(
        SqliteConnection connection,
        SqliteCommand command,
        string sourceTable,
        DateTimeOffset quarantinedAtUtc,
        CancellationToken cancellationToken,
        bool restoring = false)
    {
        var tasks = new List<DownloadTask>();
        var corrupt = new List<(string RecordId, DownloadRecordCorruptException Error)>();
        using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var recordId = reader.GetString(reader.GetOrdinal("id"));
                try
                {
                    tasks.Add(DownloadTaskRecordMapper.Read(reader));
                }
                catch (DownloadRecordCorruptException exception)
                {
                    corrupt.Add((recordId, exception));
                }
            }
        }

        foreach (var item in corrupt)
        {
            await SqliteDownloadStoreQuarantine
                .RecordAsync(
                    connection,
                    sourceTable,
                    item.RecordId,
                    item.Error,
                    quarantinedAtUtc,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (corrupt.Count > 0 && !restoring)
        {
            using var lease = await _database.LockIndexAsync(cancellationToken).ConfigureAwait(false);
            foreach (var item in corrupt)
            {
                if (!string.IsNullOrWhiteSpace(item.RecordId))
                    _database.DuplicateIndex.RemoveActive(new DownloadTaskId(item.RecordId));
            }
        }
        return tasks;
    }
}
