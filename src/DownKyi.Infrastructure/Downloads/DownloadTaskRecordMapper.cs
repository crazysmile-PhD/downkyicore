using System.Collections.Immutable;
using DownKyi.Domain.Downloads;
using Microsoft.Data.Sqlite;

namespace DownKyi.Infrastructure.Downloads;

internal static class DownloadTaskRecordMapper
{
    public static DownloadTask Read(SqliteDataReader reader)
    {
        try
        {
            return ReadCore(reader);
        }
        catch (DownloadRecordCorruptException)
        {
            throw;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidCastException or OverflowException)
        {
            throw new DownloadRecordCorruptException(
                "record",
                "Stored download violates the download task contract.",
                exception);
        }
    }

    private static DownloadTask ReadCore(SqliteDataReader reader)
    {
        var id = new DownloadTaskId(reader.GetString(reader.GetOrdinal("id")));
        var requestedContent = DownloadStoreJson.ReadContentSelection(
            reader.GetString(reader.GetOrdinal("need_download_content")),
            "need_download_content");
        var transferFiles = GetNullableString(reader, "download_files") is { } files
            ? DownloadStoreJson.ReadStringMap(files, "download_files")
            : ImmutableDictionary<string, string>.Empty;
        var completedFiles = GetNullableString(reader, "downloaded_files") is { } completed
            ? DownloadStoreJson.ReadStringList(completed, "downloaded_files")
            : ImmutableArray<string>.Empty;
        var metadata = new DownloadTaskMetadata(
            new DownloadMediaIdentity(
                GetString(reader, "bvid"),
                reader.GetInt64(reader.GetOrdinal("avid")),
                reader.GetInt64(reader.GetOrdinal("cid")),
                reader.GetInt64(reader.GetOrdinal("episode_id")),
                reader.GetInt32(reader.GetOrdinal("page")),
                reader.GetInt32(reader.GetOrdinal("order"))),
            GetString(reader, "main_title"),
            GetString(reader, "name"),
            GetString(reader, "duration"),
            GetString(reader, "video_codec_name"),
            DownloadStoreJson.ReadQuality(GetNullableString(reader, "resolution"), "resolution"),
            DownloadStoreJson.ReadQuality(GetNullableString(reader, "audio_codec"), "audio_codec"),
            GetString(reader, "cover_url"),
            GetString(reader, "page_cover_url"),
            reader.GetInt32(reader.GetOrdinal("zone_id")));
        var streamType = reader.GetOrdinal("play_stream_type");
        var plan = new DownloadPlan(
            requestedContent,
            transferFiles,
            reader.IsDBNull(streamType) ? 0 : reader.GetInt32(streamType),
            GetNullableString(reader, "nfo_request") is { } nfo
                ? DownloadStoreJson.ReadNfoRequest(nfo, "nfo_request")
                : null);
        var percentage = reader.GetOrdinal("progress");
        var progress = new DownloadProgress(
            reader.IsDBNull(percentage) ? 0 : reader.GetDouble(percentage),
            GetNullableInt64(reader, "downloaded_bytes"),
            GetNullableInt64(reader, "total_bytes"),
            GetNullableInt64(reader, "bytes_per_second") ?? 0,
            GetNullableString(reader, "downloading_file_size"),
            GetNullableString(reader, "speed_display"));
        var transfer = new DownloadTransferState(
            GetNullableString(reader, "gid"),
            completedFiles,
            GetNullableString(reader, "download_content"),
            GetNullableString(reader, "download_status_title"),
            GetNullableInt64(reader, "max_speed") ?? 0,
            reader.GetBoolean(reader.GetOrdinal("is_legacy_transfer")));
        var phase = ReadPhase(reader);
        DownloadFailure? failure = null;
        if (phase == DownloadPhase.Failed)
        {
            var transient = reader.GetOrdinal("failure_transient");
            failure = new DownloadFailure(
                GetNullableString(reader, "failure_code") ?? "download.legacy.failed",
                GetNullableString(reader, "failure_message") ?? transfer.StatusText ?? "Stored download failed.",
                !reader.IsDBNull(transient) && reader.GetBoolean(transient))
            {
                Detail = GetNullableString(reader, "failure_detail")
            };
        }

        var createdAt = ReadTimestamp(reader, "created_at_utc");
        var updatedAt = ReadTimestamp(reader, "updated_at_utc");
        if (updatedAt < createdAt)
        {
            throw new DownloadRecordCorruptException("updated_at_utc", "Updated timestamp precedes creation.");
        }

        return DownloadTask.Restore(
            id,
            metadata,
            plan,
            new DownloadOutput(
                GetString(reader, "file_path"),
                GetNullableString(reader, "file_size"),
                DownloadStoreJson.ReadStringMap(GetString(reader, "published_artifacts"), "published_artifacts"),
                GetString(reader, "staging_token"),
                ReadPublishingArtifact(reader)),
            phase,
            progress,
            transfer,
            failure,
            null,
            reader.GetInt64(reader.GetOrdinal("version")),
            createdAt,
            updatedAt);
    }

    private static DownloadPhase ReadPhase(SqliteDataReader reader)
    {
        var ordinal = reader.GetOrdinal("phase");
        var value = reader.IsDBNull(ordinal)
            ? MapLegacyStatus(reader.GetInt32(reader.GetOrdinal("download_status")))
            : (DownloadPhase)reader.GetInt32(ordinal);
        if (!Enum.IsDefined(value) || value is DownloadPhase.Completed or DownloadPhase.Deleted)
        {
            throw new DownloadRecordCorruptException("phase", "Stored download phase is invalid for an unfinished row.");
        }

        return value;
    }

    private static DownloadPhase MapLegacyStatus(int status)
    {
        return status switch
        {
            2 => DownloadPhase.Pausing,
            3 => DownloadPhase.Paused,
            4 => DownloadPhase.Downloading,
            6 => DownloadPhase.Failed,
            _ => DownloadPhase.Queued
        };
    }

    private static string GetString(SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? string.Empty : reader.GetString(ordinal);
    }

    private static string? GetNullableString(SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    private static DownloadPublishingArtifact? ReadPublishingArtifact(SqliteDataReader reader)
    {
        var key = GetNullableString(reader, "publishing_key");
        var fileName = GetNullableString(reader, "publishing_file_name");
        var length = GetNullableInt64(reader, "publishing_length");
        var sha256 = GetNullableString(reader, "publishing_sha256");
        if (key == null && fileName == null && length == null && sha256 == null)
        {
            return null;
        }

        if (key == null || fileName == null || length == null || sha256 == null)
        {
            throw new DownloadRecordCorruptException(
                "publishing_artifact", "Stored publishing artifact is incomplete.");
        }

        return new DownloadPublishingArtifact(key, fileName, length.Value, sha256);
    }

    private static long? GetNullableInt64(SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);
    }

    private static DateTimeOffset ReadTimestamp(SqliteDataReader reader, string column)
    {
        return DateTimeOffset.FromUnixTimeMilliseconds(GetNullableInt64(reader, column) ?? 0);
    }
}
