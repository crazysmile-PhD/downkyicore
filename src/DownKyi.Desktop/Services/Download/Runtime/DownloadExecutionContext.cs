using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using DownKyi.Application.Settings;
using DownKyi.Core.BiliApi.Video;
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
    private readonly Dictionary<string, DownloadFileStamp> _publishedStamps = new(StringComparer.Ordinal);
    private (string Path, DownloadFileStamp Stamp)? _validatedXml;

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

    public bool IsInteractive => Input.StreamType == PlayStreamType.InteractiveVideo;

    public string TransferKeyPrefix { get; init; } = string.Empty;

    public IReadOnlyList<InteractiveDanmaku> PlayerDanmaku { get; set; } = [];

    public PlayerV2? Player { get; init; }

    public string? DownloadDirectory { get; set; }

    public string? StagingDirectory { get; set; }

    public string WorkingBasePath => StagingDirectory == null
        ? Input.OutputBasePath
        : Path.Combine(StagingDirectory, Path.GetFileName(Input.OutputBasePath));

    public Dictionary<string, string> PublishedArtifacts { get; } = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, string> MissingPublishedArtifacts => _missingPublishedArtifacts;

    public IReadOnlyDictionary<string, string> UnpublishedArtifacts => _unpublishedArtifacts;

    public DownloadActionExecutionSummary? ValidatedOutput { get; set; }

    public DownloadPublishingArtifact? VerifiedPendingArtifact { get; init; }

    public bool HasPublished(string key) =>
        PublishedArtifacts.TryGetValue(key, out var path) && Path.Exists(path);

    public OperationResult RestorePublishedArtifact(string key, string path, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        try
        {
            var attributes = File.GetAttributes(path);
            var isPackage = key == DownloadArtifactIdentity.InteractivePackageKey;
            if ((attributes & FileAttributes.ReparsePoint) != 0
                || DownloadFileStamp.Read(path, isPackage) is not { } stamp)
            {
                return InvalidDestination();
            }

            var usable = key == DownloadArtifactIdentity.DanmakuXmlTransferKey
                ? DownloadFileIntegrity.CheckXml(path, "i", published: true, cancellationToken).IsUsable
                : isPackage || DownloadFileIntegrity.Check(path, published: true).IsUsable;
            if (!usable || !stamp.Matches(path))
            {
                return InvalidDestination();
            }

            RecordPublishedArtifact(key, path, stamp);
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

    public void RecordPublishedArtifact(string key, string path, DownloadFileStamp stamp)
    {
        PublishedArtifacts[key] = path;
        _publishedStamps[path] = stamp;
        _missingPublishedArtifacts.Remove(key);
    }

    public DownloadFileIntegrityResult CheckPublishedFile(string path)
    {
        if (_publishedStamps.TryGetValue(path, out var expected))
        {
            return expected.Matches(path)
                ? DownloadFileIntegrityResult.Valid()
                : DownloadFileIntegrityResult.Invalid("The published file changed.");
        }

        return DownloadFileIntegrity.Check(path, published: true);
    }

    public DownloadFileIntegrityResult CheckDanmakuXml(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (DownloadFileStamp.Read(path) is not { } stamp)
        {
            return DownloadFileIntegrityResult.Invalid("The XML file is missing or invalid.");
        }

        if (_validatedXml == (path, stamp))
        {
            return DownloadFileIntegrity.Check(path);
        }

        var result = DownloadFileIntegrity.CheckXml(path, "i", cancellationToken: cancellationToken);
        if (result.IsUsable)
        {
            if (DownloadFileStamp.Read(path) != stamp)
            {
                return DownloadFileIntegrityResult.Invalid("The XML file changed while being validated.");
            }

            _validatedXml = (path, stamp);
        }

        return result;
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

    public long? PublishedMediaLength => PublishedMediaPath is { } path && _publishedStamps.TryGetValue(path, out var stamp)
        ? stamp.Length
        : null;

    public string? PublishedMediaPath => PublishedArtifacts.GetValueOrDefault("media");

    public bool HasFinalMedia => PublishedMediaPath != null || VerifiedPendingArtifact is { Key: "media" };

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

        if (VerifiedPendingArtifact is { Key: "media" } pending)
        {
            OutputMedia = Path.Combine(StagingDirectory, pending.FileName);
            MediaSucceeded = true;
            return true;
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
        return IsUsable(preferred)
            ? preferred
            : IsUsable(fallback)
                ? fallback
                : null;

        bool IsUsable(string? path) => path != null && (_publishedStamps.ContainsKey(path)
            ? CheckPublishedFile(path).IsUsable
            : DownloadFileIntegrity.Check(path).IsUsable);
    }

    public bool NeedsAudio => Input.RequestedContent.Audio;

    public bool NeedsVideo => Input.RequestedContent.Video;

    public bool NeedsMedia => NeedsAudio || NeedsVideo;

    public bool NeedsPendingAudio => NeedsAudio && AudioFile == null && !HasFinalMedia;

    public bool NeedsPendingVideo => NeedsVideo && VideoFile == null && !HasFinalMedia;

    public bool NeedsPendingMedia => NeedsPendingAudio || NeedsPendingVideo;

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
    DanmakuApplicationSettings DanmakuSettings,
    int AdaptiveWorkerLimit);

internal sealed record DurlDownloadResult(
    PlayUrlDurl Durl,
    string FilePath,
    string TransferKey);
