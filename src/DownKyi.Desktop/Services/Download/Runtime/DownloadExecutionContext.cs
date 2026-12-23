using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using DownKyi.Application.Settings;
using DownKyi.Core.BiliApi.VideoStream;
using DownKyi.Core.BiliApi.VideoStream.Models;
using DownKyi.Domain.Downloads;
using DownKyi.Domain.Results;

namespace DownKyi.Services.Download;

internal sealed class DownloadExecutionContext
{
    private readonly Action<DownloadTaskId, CancellationToken> _ensureActive;
    private readonly Dictionary<string, string> _missingPublishedArtifacts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _unpublishedArtifacts = new(StringComparer.Ordinal);

    public DownloadExecutionContext(
        DownloadTaskId taskId,
        DownloadExecutionInput input,
        Action<DownloadTaskId, CancellationToken> ensureActive)
    {
        TaskId = taskId ?? throw new ArgumentNullException(nameof(taskId));
        Input = input ?? throw new ArgumentNullException(nameof(input));
        _ensureActive = ensureActive ?? throw new ArgumentNullException(nameof(ensureActive));
    }

    public DownloadTaskId TaskId { get; }

    public DownloadExecutionInput Input { get; }

    public PlayUrl? PlayUrl { get; set; }

    public string? DownloadDirectory { get; set; }

    public string? StagingDirectory { get; set; }

    public string WorkingBasePath => StagingDirectory == null
        ? Input.OutputBasePath
        : Path.Combine(StagingDirectory, Path.GetFileName(Input.OutputBasePath));

    public Dictionary<string, string> PublishedArtifacts { get; } = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, string> MissingPublishedArtifacts => _missingPublishedArtifacts;

    public IReadOnlyDictionary<string, string> UnpublishedArtifacts => _unpublishedArtifacts;

    public DownloadActionExecutionSummary? ValidatedOutput { get; set; }

    public bool HasPublished(string key) =>
        PublishedArtifacts.TryGetValue(key, out var path) && File.Exists(path);

    public OperationResult RestorePublishedArtifact(string key, string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            {
                return InvalidDestination();
            }

            var integrity = key == DownloadArtifactIdentity.DanmakuXmlTransferKey
                ? DownloadFileIntegrity.CheckXml(path, "i")
                : DownloadFileIntegrity.Check(path, requireReadable: true);
            if (!integrity.IsUsable)
            {
                return InvalidDestination();
            }

            PublishedArtifacts.Add(key, path);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            _missingPublishedArtifacts.Add(key, path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return InvalidDestination();
        }

        return OperationResult.Success();

        static OperationResult InvalidDestination() =>
            OperationResult.Failure(new OperationError(
                "download.validate.published-invalid",
                "A previously published file is invalid or inaccessible.",
                OperationErrorKind.Conflict));
    }

    public void RecordPublishedArtifact(string key, string path)
    {
        PublishedArtifacts[key] = path;
        _missingPublishedArtifacts.Remove(key);
    }

    public void RecordUnpublishedArtifact(string key, string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!HasPublished(key))
        {
            _unpublishedArtifacts[key] = path;
            ValidatedOutput = null;
        }
    }

    public string? PublishedMediaPath => PublishedArtifacts.GetValueOrDefault("media");

    public bool HasUsablePublishedMedia() => DownloadFileIntegrity.Check(PublishedMediaPath).IsUsable;

    public bool TryReuseStagedMedia()
    {
        if (PublishedMediaPath != null)
        {
            return true;
        }

        if (StagingDirectory == null)
        {
            return false;
        }

        foreach (var path in DownloadOutputLayout.GetReusableStagedMediaPaths(
                     WorkingBasePath,
                     NeedsVideo,
                     NeedsAudio,
                     Input.Metadata.AudioCodec.Id))
        {
            if (DownloadFileIntegrity.Check(path).IsUsable)
            {
                OutputMedia = path;
                MediaSucceeded = true;
                return true;
            }
        }

        return false;
    }

    public DownloadMediaKind MediaKind { get; set; }

    public string? AudioFile { get; set; }

    public string? AudioTransferKey { get; set; }

    public string? VideoFile { get; set; }

    public string? VideoTransferKey { get; set; }

    public IReadOnlyList<DurlDownloadResult> DurlDownloads { get; set; } = [];

    public string? OutputMedia
    {
        get;
        set
        {
            field = value;
            ValidatedOutput = null;
        }
    }

    public bool MediaSucceeded
    {
        get;
        set
        {
            field = value;
            ValidatedOutput = null;
        }
    } = true;

    public string? DanmakuFile { get; set; }

    public IReadOnlyList<string>? SubtitleFiles { get; set; }

    public IReadOnlyDictionary<long, string>? SubtitleTrackFiles { get; set; }

    public string? DefaultSubtitleFile { get; set; }

    public string? CoverFile { get; set; }

    public string? PageCoverFile { get; set; }

    public string? GetPreferredUsableCoverFile()
    {
        var (preferred, fallback) = Input.StreamType is PlayStreamType.Bangumi or PlayStreamType.Cheese
            ? (PageCoverFile, CoverFile)
            : (CoverFile, PageCoverFile);
        return DownloadFileIntegrity.Check(preferred).IsUsable
            ? preferred
            : DownloadFileIntegrity.Check(fallback).IsUsable
                ? fallback
                : null;
    }

    public bool NeedsAudio => Input.RequestedContent.Audio;

    public bool NeedsVideo => Input.RequestedContent.Video;

    public bool NeedsMedia => NeedsAudio || NeedsVideo;

    public bool NeedsPendingAudio => NeedsAudio && AudioFile == null;

    public bool NeedsPendingVideo => NeedsVideo && VideoFile == null;

    public bool NeedsPendingMedia => PublishedMediaPath == null && (NeedsPendingAudio || NeedsPendingVideo);

    public bool NeedsDanmaku => Input.RequestedContent.Danmaku;

    public bool NeedsSubtitle => Input.RequestedContent.Subtitle;

    public bool NeedsCover => Input.RequestedContent.Cover;

    public void EnsureActive(CancellationToken cancellationToken)
    {
        _ensureActive(TaskId, cancellationToken);
    }
}

internal sealed record DownloadExecutionInput(
    DownloadTaskMetadata Metadata,
    DownloadContentSelection RequestedContent,
    IReadOnlyDictionary<string, string> TransferFiles,
    IReadOnlyCollection<string> CompletedTransferKeys,
    string OutputBasePath,
    string StagingToken,
    PlayStreamType StreamType,
    DownloadNfoRequest? NfoRequest,
    VideoApplicationSettings VideoSettings,
    DanmakuApplicationSettings DanmakuSettings)
{
    public string? PendingPublicationKey { get; init; }
}

internal sealed record DurlDownloadResult(
    PlayUrlDurl Durl,
    string FilePath,
    string TransferKey);
