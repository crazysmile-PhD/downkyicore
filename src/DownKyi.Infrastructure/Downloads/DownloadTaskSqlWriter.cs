using DownKyi.Application.Downloads;
using DownKyi.Domain.Downloads;
using Microsoft.Data.Sqlite;

namespace DownKyi.Infrastructure.Downloads;

internal static class DownloadTaskSqlWriter
{
    public static async Task InsertBaseAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        DownloadTask task,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO download_base
                (id, need_download_content, bvid, avid, cid, episode_id, cover_url, page_cover_url,
                 zone_id, [order], main_title, name, duration, video_codec_name, resolution,
                  audio_codec, file_path, output_reservation_key, file_size, published_artifacts, staging_token,
                  publishing_key, publishing_file_name, publishing_length, publishing_sha256, page, nfo_request, version,
                 created_at_utc, updated_at_utc)
            VALUES
                (@id, @need_download_content, @bvid, @avid, @cid, @episode_id, @cover_url, @page_cover_url,
                 @zone_id, @order, @main_title, @name, @duration, @video_codec_name, @resolution,
                   @audio_codec, @file_path, @output_reservation_key, @file_size, @published_artifacts, @staging_token,
                   @publishing_key, @publishing_file_name, @publishing_length, @publishing_sha256, @page, @nfo_request, @version,
                 @created_at_utc, @updated_at_utc)
            """;
        BindBase(command, task);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<int> UpdateBaseAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        DownloadTask task,
        long expectedVersion,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE download_base SET
                need_download_content = @need_download_content,
                bvid = @bvid, avid = @avid, cid = @cid, episode_id = @episode_id,
                cover_url = @cover_url, page_cover_url = @page_cover_url,
                zone_id = @zone_id, [order] = @order, main_title = @main_title, name = @name,
                duration = @duration, video_codec_name = @video_codec_name, resolution = @resolution,
                audio_codec = @audio_codec, file_path = @file_path,
                output_reservation_key = @output_reservation_key,
                 file_size = @file_size, published_artifacts = @published_artifacts,
                 staging_token = @staging_token,
                 publishing_key = @publishing_key, publishing_file_name = @publishing_file_name,
                 publishing_length = @publishing_length, publishing_sha256 = @publishing_sha256,
                 page = @page, nfo_request = @nfo_request,
                version = @version, created_at_utc = @created_at_utc, updated_at_utc = @updated_at_utc
            WHERE id = @id AND version = @expected_version
            """;
        BindBase(command, task);
        command.Parameters.AddWithValue("@expected_version", expectedVersion);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<bool> UpdateActivityAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        DownloadTask task,
        DownloadTask previous,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE download_base SET version = @version, updated_at_utc = @updated_at_utc
            WHERE id = @id AND version = @expected_version
            """;
        command.Parameters.AddWithValue("@id", task.Id.Value);
        command.Parameters.AddWithValue("@version", task.Version);
        command.Parameters.AddWithValue("@expected_version", previous.Version);
        command.Parameters.AddWithValue("@updated_at_utc", task.UpdatedAtUtc.ToUnixTimeMilliseconds());
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
        {
            return false;
        }

        if (task.Phase == previous.Phase)
        {
            command.CommandText = """
                UPDATE downloading SET
                    gid = @gid, downloaded_files = @downloaded_files, download_content = @download_content,
                    download_status_title = @download_status_title, max_speed = @max_speed,
                    is_legacy_transfer = @is_legacy_transfer, progress = @progress,
                    downloaded_bytes = @downloaded_bytes, total_bytes = @total_bytes,
                    bytes_per_second = @bytes_per_second, downloading_file_size = @downloaded_size_text,
                    speed_display = @speed_text
                WHERE id = @id
                """;
            BindTransfer(command, task);
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        }

        if (!ReferenceEquals(task.Progress, previous.Progress) || !ReferenceEquals(task.Transfer, previous.Transfer))
        {
            return await UpsertDownloadingAsync(connection, transaction, task, cancellationToken).ConfigureAwait(false) == 1;
        }

        command.CommandText = """
            UPDATE downloading SET phase = @phase, download_status = @download_status
            WHERE id = @id
            """;
        command.Parameters.AddWithValue("@phase", (int)task.Phase);
        command.Parameters.AddWithValue("@download_status", ToLegacyStatus(task.Phase));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    public static void BindProgress(SqliteCommand command, DownloadProgress progress)
    {
        command.Parameters.AddWithValue("@progress", progress.Percentage);
        command.Parameters.AddWithValue("@downloaded_bytes", progress.DownloadedBytes ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@total_bytes", progress.TotalBytes ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@bytes_per_second", progress.BytesPerSecond);
        command.Parameters.AddWithValue(
            "@downloaded_size_text",
            progress.DownloadedSizeText ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@speed_text", progress.SpeedText ?? (object)DBNull.Value);
    }

    public static async Task<int> DeleteBaseAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        DownloadTaskId taskId,
        long expectedVersion,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM download_base WHERE id = @id AND version = @expected_version";
        command.Parameters.AddWithValue("@id", taskId.Value);
        command.Parameters.AddWithValue("@expected_version", expectedVersion);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void BindBase(SqliteCommand command, DownloadTask task)
    {
        command.Parameters.AddWithValue("@id", task.Id.Value);
        command.Parameters.AddWithValue(
            "@need_download_content",
            DownloadStoreJson.WriteContentSelection(task.Plan.RequestedContent));
        command.Parameters.AddWithValue("@bvid", task.Metadata.Media.Bvid);
        command.Parameters.AddWithValue("@avid", task.Metadata.Media.Avid);
        command.Parameters.AddWithValue("@cid", task.Metadata.Media.Cid);
        command.Parameters.AddWithValue("@episode_id", task.Metadata.Media.EpisodeId);
        command.Parameters.AddWithValue("@cover_url", task.Metadata.CoverAddress);
        command.Parameters.AddWithValue("@page_cover_url", task.Metadata.PageCoverAddress);
        command.Parameters.AddWithValue("@zone_id", task.Metadata.ZoneId);
        command.Parameters.AddWithValue("@order", task.Metadata.Media.Order);
        command.Parameters.AddWithValue("@main_title", task.Metadata.MainTitle);
        command.Parameters.AddWithValue("@name", task.Metadata.Name);
        command.Parameters.AddWithValue("@duration", task.Metadata.DurationText);
        command.Parameters.AddWithValue("@video_codec_name", task.Metadata.VideoCodecName);
        command.Parameters.AddWithValue("@resolution", DownloadStoreJson.WriteQuality(task.Metadata.Resolution));
        command.Parameters.AddWithValue("@audio_codec", DownloadStoreJson.WriteQuality(task.Metadata.AudioCodec));
        command.Parameters.AddWithValue("@file_path", task.Output.BasePath);
        command.Parameters.AddWithValue(
            "@output_reservation_key",
            DownloadOutputPathKey.Create(task.Output.BasePath, DownloadOutputPathKey.UsesCaseInsensitiveComparison));
        command.Parameters.AddWithValue("@file_size", task.Output.FileSizeText ?? (object)DBNull.Value);
        command.Parameters.AddWithValue(
            "@published_artifacts",
            DownloadStoreJson.WriteStringMap(task.Output.PublishedArtifacts));
        command.Parameters.AddWithValue("@staging_token", task.Output.StagingToken);
        var publishing = task.Output.PublishingArtifact;
        command.Parameters.AddWithValue("@publishing_key", publishing?.Key ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@publishing_file_name", publishing?.FileName ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@publishing_length", publishing?.Length ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@publishing_sha256", publishing?.Sha256 ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@page", task.Metadata.Media.Page);
        command.Parameters.AddWithValue(
            "@nfo_request",
            task.Plan.NfoRequest == null
                ? DBNull.Value
                : DownloadStoreJson.WriteNfoRequest(task.Plan.NfoRequest));
        command.Parameters.AddWithValue("@version", task.Version);
        command.Parameters.AddWithValue("@created_at_utc", task.CreatedAtUtc.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("@updated_at_utc", task.UpdatedAtUtc.ToUnixTimeMilliseconds());
    }

    public static async Task<int> UpsertDownloadingAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        DownloadTask task,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO downloading
                (id, gid, download_files, downloaded_files, play_stream_type, download_status,
                 download_content, download_status_title, progress, downloading_file_size,
                max_speed, speed_display, phase, failure_code, failure_message, failure_detail, failure_transient,
                 downloaded_bytes, total_bytes, bytes_per_second, is_legacy_transfer)
            VALUES
                (@id, @gid, @download_files, @downloaded_files, @play_stream_type, @download_status,
                 @download_content, @download_status_title, @progress, @downloaded_size_text,
                @max_speed, @speed_text, @phase, @failure_code, @failure_message, @failure_detail, @failure_transient,
                 @downloaded_bytes, @total_bytes, @bytes_per_second, @is_legacy_transfer)
            ON CONFLICT(id) DO UPDATE SET
                gid = excluded.gid,
                download_files = excluded.download_files,
                downloaded_files = excluded.downloaded_files,
                play_stream_type = excluded.play_stream_type,
                download_status = excluded.download_status,
                download_content = excluded.download_content,
                download_status_title = excluded.download_status_title,
                progress = excluded.progress,
                downloading_file_size = excluded.downloading_file_size,
                max_speed = excluded.max_speed,
                speed_display = excluded.speed_display,
                phase = excluded.phase,
                failure_code = excluded.failure_code,
                failure_message = excluded.failure_message,
                failure_detail = excluded.failure_detail,
                failure_transient = excluded.failure_transient,
                downloaded_bytes = excluded.downloaded_bytes,
                total_bytes = excluded.total_bytes,
                bytes_per_second = excluded.bytes_per_second,
                is_legacy_transfer = excluded.is_legacy_transfer
            """;
        command.Parameters.AddWithValue("@id", task.Id.Value);
        command.Parameters.AddWithValue("@download_files", DownloadStoreJson.WriteStringMap(task.Plan.TransferFiles));
        command.Parameters.AddWithValue("@play_stream_type", task.Plan.StreamType);
        command.Parameters.AddWithValue("@download_status", ToLegacyStatus(task.Phase));
        command.Parameters.AddWithValue("@phase", (int)task.Phase);
        command.Parameters.AddWithValue("@failure_code", task.Failure?.Code ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@failure_message", task.Failure?.Message ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@failure_detail", task.Failure?.Detail ?? (object)DBNull.Value);
        command.Parameters.AddWithValue(
            "@failure_transient",
            task.Failure == null ? DBNull.Value : task.Failure.IsTransient ? 1 : 0);
        BindTransfer(command, task);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void BindTransfer(SqliteCommand command, DownloadTask task)
    {
        command.Parameters.AddWithValue("@gid", task.Transfer.BackendIdentity ?? (object)DBNull.Value);
        command.Parameters.AddWithValue(
            "@downloaded_files",
            DownloadStoreJson.WriteStringList(task.Transfer.CompletedFileKeys));
        command.Parameters.AddWithValue("@download_content", task.Transfer.ActiveContent ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@download_status_title", task.Transfer.StatusText ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@max_speed", task.Transfer.MaximumBytesPerSecond);
        command.Parameters.AddWithValue("@is_legacy_transfer", task.Transfer.IsLegacyTransfer ? 1 : 0);
        BindProgress(command, task.Progress);
    }

    private static int ToLegacyStatus(DownloadPhase phase)
    {
        return phase switch
        {
            DownloadPhase.Pausing => 2,
            DownloadPhase.Paused or DownloadPhase.Canceled => 3,
            DownloadPhase.Downloading => 4,
            DownloadPhase.Failed => 6,
            _ => 1
        };
    }
}
