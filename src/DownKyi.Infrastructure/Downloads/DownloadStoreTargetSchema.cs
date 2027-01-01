using System.Collections.Immutable;
using Microsoft.Data.Sqlite;

namespace DownKyi.Infrastructure.Downloads;

internal static class DownloadStoreTargetSchema
{
    private static readonly ImmutableArray<string> LegacyHistoryColumns =
        ["id", "max_speed_display", "finished_timestamp", "finished_time"];

    public static readonly ImmutableArray<DownloadStoreTargetTable> Tables =
    [
        new(
            "download_base",
            CreateTable: static () => new("""
                CREATE TABLE download_base (
                    id                    TEXT PRIMARY KEY,
                    need_download_content TEXT NOT NULL DEFAULT '{}',
                    bvid                  TEXT NOT NULL DEFAULT '',
                    avid                  INTEGER NOT NULL DEFAULT 0,
                    cid                   INTEGER NOT NULL DEFAULT 0,
                    episode_id            INTEGER NOT NULL DEFAULT 0,
                    cover_url             TEXT NOT NULL DEFAULT '',
                    page_cover_url        TEXT NOT NULL DEFAULT '',
                    zone_id               INTEGER NOT NULL DEFAULT 0,
                    [order]               INTEGER NOT NULL DEFAULT 0,
                    main_title            TEXT NOT NULL DEFAULT '',
                    name                  TEXT NOT NULL DEFAULT '',
                    duration              TEXT NOT NULL DEFAULT '',
                    video_codec_name      TEXT NOT NULL DEFAULT '',
                    resolution            TEXT NOT NULL DEFAULT '{}',
                    audio_codec           TEXT,
                    file_path             TEXT NOT NULL DEFAULT '',
                    file_size             TEXT,
                    page                  INTEGER NOT NULL DEFAULT 1
                )
                """),
            RequiredColumns: [
                "id", "need_download_content", "bvid", "avid", "cid", "episode_id", "cover_url",
                "page_cover_url", "zone_id", "order", "main_title", "name", "duration", "video_codec_name",
                "resolution", "audio_codec", "file_path", "file_size", "page"
            ],
            AddedColumns: [
                new("version", static () => new("ALTER TABLE download_base ADD COLUMN version INTEGER NOT NULL DEFAULT 0")),
                new("created_at_utc", static () =>
                    new("ALTER TABLE download_base ADD COLUMN created_at_utc INTEGER NOT NULL DEFAULT 0")),
                new("updated_at_utc", static () =>
                    new("ALTER TABLE download_base ADD COLUMN updated_at_utc INTEGER NOT NULL DEFAULT 0")),
                new("output_reservation_key", static () => new("ALTER TABLE download_base ADD COLUMN output_reservation_key TEXT")),
                new("nfo_request", static () => new("ALTER TABLE download_base ADD COLUMN nfo_request TEXT")),
                new("published_artifacts", static () =>
                    new("ALTER TABLE download_base ADD COLUMN published_artifacts TEXT NOT NULL DEFAULT '{}'")),
                new("staging_token", static () =>
                    new("ALTER TABLE download_base ADD COLUMN staging_token TEXT NOT NULL DEFAULT ''")),
                new("publishing_key", static () => new("ALTER TABLE download_base ADD COLUMN publishing_key TEXT")),
                new("publishing_file_name", static () => new("ALTER TABLE download_base ADD COLUMN publishing_file_name TEXT")),
                new("publishing_length", static () => new("ALTER TABLE download_base ADD COLUMN publishing_length INTEGER")),
                new("publishing_sha256", static () => new("ALTER TABLE download_base ADD COLUMN publishing_sha256 TEXT"))
            ]),
        new(
            "downloading",
            CreateTable: static () => new("""
                CREATE TABLE downloading (
                    id                    TEXT PRIMARY KEY REFERENCES download_base(id) ON DELETE CASCADE,
                    gid                   TEXT,
                    download_files        TEXT NOT NULL DEFAULT '{}',
                    downloaded_files      TEXT NOT NULL DEFAULT '[]',
                    play_stream_type      INTEGER NOT NULL DEFAULT 0,
                    download_status       INTEGER NOT NULL DEFAULT 0,
                    download_content      TEXT,
                    download_status_title TEXT,
                    progress              REAL NOT NULL DEFAULT 0,
                    downloading_file_size TEXT,
                    max_speed             INTEGER NOT NULL DEFAULT 0,
                    speed_display         TEXT
                )
                """),
            RequiredColumns: [
                "id", "gid", "download_files", "downloaded_files", "play_stream_type", "download_status",
                "download_content", "download_status_title", "progress", "downloading_file_size", "max_speed",
                "speed_display"
            ],
            AddedColumns: [
                new("phase", static () => new("ALTER TABLE downloading ADD COLUMN phase INTEGER")),
                new("failure_code", static () => new("ALTER TABLE downloading ADD COLUMN failure_code TEXT")),
                new("failure_message", static () => new("ALTER TABLE downloading ADD COLUMN failure_message TEXT")),
                new("failure_detail", static () => new("ALTER TABLE downloading ADD COLUMN failure_detail TEXT")),
                new("failure_transient", static () => new("ALTER TABLE downloading ADD COLUMN failure_transient INTEGER")),
                new("downloaded_bytes", static () => new("ALTER TABLE downloading ADD COLUMN downloaded_bytes INTEGER")),
                new("total_bytes", static () => new("ALTER TABLE downloading ADD COLUMN total_bytes INTEGER")),
                new("bytes_per_second", static () =>
                    new("ALTER TABLE downloading ADD COLUMN bytes_per_second INTEGER NOT NULL DEFAULT 0")),
                new("is_legacy_transfer", static () =>
                    new("ALTER TABLE downloading ADD COLUMN is_legacy_transfer INTEGER NOT NULL DEFAULT 1 CHECK(is_legacy_transfer IN (0, 1))"))
            ]),
        new(
            "download_history",
            CreateTable: static () => new("""
                CREATE TABLE download_history (
                    id                    TEXT PRIMARY KEY,
                    cid                   INTEGER NOT NULL DEFAULT 0,
                    zone_id               INTEGER NOT NULL DEFAULT 0,
                    [order]               INTEGER NOT NULL DEFAULT 0,
                    main_title            TEXT NOT NULL DEFAULT '',
                    name                  TEXT NOT NULL DEFAULT '',
                    duration              TEXT NOT NULL DEFAULT '',
                    video_codec_name      TEXT NOT NULL DEFAULT '',
                    resolution            TEXT NOT NULL DEFAULT '{}',
                    audio_codec           TEXT,
                    file_size             TEXT,
                    published_artifacts   TEXT NOT NULL DEFAULT '{}',
                    finished_timestamp    INTEGER NOT NULL DEFAULT 0,
                    finished_time         TEXT NOT NULL DEFAULT '',
                    max_speed_display     TEXT
                )
                """),
            RequiredColumns: [
                "id", "cid", "zone_id", "order", "main_title", "name", "duration", "video_codec_name",
                "resolution", "audio_codec", "file_size", "published_artifacts", "finished_timestamp",
                "finished_time", "max_speed_display"
            ],
            AddedColumns: [
                new("requested_content", static () => new("ALTER TABLE download_history ADD COLUMN requested_content TEXT"))
            ],
            OptionalInput: true),
        new(
            "download_staging_cleanup",
            CreateTable: static () => new("""
                CREATE TABLE download_staging_cleanup (
                    task_id               TEXT NOT NULL,
                    output_base_path      TEXT NOT NULL,
                    staging_token         TEXT NOT NULL,
                    PRIMARY KEY(task_id, staging_token)
                )
                """),
            RequiredColumns: [
                "task_id", "output_base_path", "staging_token"
            ],
            AddedColumns: [],
            OptionalInput: true)
    ];

    public static bool HasRequiredProjectionInputs(DownloadStoreShape shape) =>
        (!shape.HasTable("downloaded") || shape.HasColumns("downloaded", LegacyHistoryColumns))
        && Tables.All(table =>
            (table.OptionalInput && !shape.HasTable(table.Name))
            || shape.HasColumns(table.Name, table.RequiredColumns));
}

internal sealed record DownloadStoreTargetTable(
    string Name,
    Func<SqliteCommand> CreateTable,
    ImmutableArray<string> RequiredColumns,
    ImmutableArray<DownloadStoreTargetColumn> AddedColumns,
    bool OptionalInput = false)
{
    public ImmutableArray<string> Columns { get; } = [.. RequiredColumns, .. AddedColumns.Select(column => column.Name)];
}

internal sealed record DownloadStoreTargetColumn(string Name, Func<SqliteCommand> AddColumn);
