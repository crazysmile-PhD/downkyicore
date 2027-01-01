using DownKyi.Application.Downloads;
using DownKyi.Domain.Downloads;
using Microsoft.Data.Sqlite;

namespace DownKyi.Infrastructure.Downloads;

internal sealed class DownloadHistoryRecordMapper
{
    public const string SelectColumns = """
        SELECT
            h.id, h.cid, h.zone_id, h.[order], h.main_title, h.name, h.duration,
            h.video_codec_name, h.resolution, h.audio_codec, h.file_size,
            h.published_artifacts, h.finished_timestamp, h.finished_time,
            h.max_speed_display, h.requested_content
        FROM download_history h
        """;

    public const string SelectIndexColumns = """
        SELECT h.id, h.cid, h.zone_id, h.[order], h.resolution, h.audio_codec,
               h.published_artifacts, h.finished_timestamp, h.requested_content
        FROM download_history h
        """;

    private (string? Json, DownloadQuality? Value) _resolution;
    private (string? Json, DownloadQuality? Value) _audioCodec;
    private (string? Json, DownloadContentSelection? Value) _content;

    public DownloadHistoryRecord Read(SqliteDataReader reader)
    {
        var fields = ReadFields(reader);
        return new DownloadHistoryRecord(
            fields.Id,
            fields.Cid,
            fields.ZoneId,
            fields.Order,
            GetString(reader, "main_title"),
            GetString(reader, "name"),
            GetString(reader, "duration"),
            GetString(reader, "video_codec_name"),
            fields.Resolution.Id,
            fields.Resolution.Name,
            fields.AudioCodec.Name,
            GetNullableString(reader, "file_size"),
            fields.Artifacts,
            fields.FinishedTimestamp,
            GetString(reader, "finished_time"),
            GetNullableString(reader, "max_speed_display"),
            fields.RequestedContent);
    }

    public DownloadDuplicateKey ReadIndexEntry(SqliteDataReader reader)
    {
        var fields = ReadFields(reader);
        return DownloadDuplicateKey.From(fields.Cid, fields.RequestedContent ?? DownloadContentSelection.All);
    }

    public DownloadDuplicateKey ReadDuplicateKey(SqliteDataReader reader) =>
        DownloadDuplicateKey.From(reader.GetInt64(reader.GetOrdinal("cid")),
            ReadRequestedContent(reader) ?? DownloadContentSelection.All);

    private DownloadContentSelection? ReadRequestedContent(SqliteDataReader reader)
    {
        var json = GetNullableString(reader, "requested_content");
        if (_content.Json != json)
            _content = (json, json == null ? null : DownloadStoreJson.ReadContentSelection(json, "requested_content"));
        return _content.Value;
    }

    private static DownloadQuality ReadQuality(
        SqliteDataReader reader, string column, ref (string? Json, DownloadQuality? Value) previous)
    {
        var json = GetNullableString(reader, column);
        if (previous.Value == null || previous.Json != json)
            previous = (json, DownloadStoreJson.ReadQuality(json, column));
        return previous.Value;
    }

    private readonly record struct HistoryFields(
        DownloadTaskId Id, long Cid, int ZoneId, int Order,
        DownloadQuality Resolution, DownloadQuality AudioCodec,
        IReadOnlyDictionary<string, string> Artifacts, long FinishedTimestamp,
        DownloadContentSelection? RequestedContent);

    private HistoryFields ReadFields(SqliteDataReader reader)
    {
        try
        {
            return new HistoryFields(
                new DownloadTaskId(reader.GetString(reader.GetOrdinal("id"))),
                reader.GetInt64(reader.GetOrdinal("cid")),
                reader.GetInt32(reader.GetOrdinal("zone_id")),
                reader.GetInt32(reader.GetOrdinal("order")),
                ReadQuality(reader, "resolution", ref _resolution),
                ReadQuality(reader, "audio_codec", ref _audioCodec),
                DownloadStoreJson.ReadStringMap(GetString(reader, "published_artifacts"), "published_artifacts"),
                reader.GetInt64(reader.GetOrdinal("finished_timestamp")),
                ReadRequestedContent(reader));
        }
        catch (DownloadRecordCorruptException)
        {
            throw;
        }
        catch (Exception exception) when (exception is ArgumentException
            or InvalidCastException
            or OverflowException)
        {
            throw new DownloadRecordCorruptException(
                "record",
                "Stored history violates the download history contract.",
                exception);
        }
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
}
