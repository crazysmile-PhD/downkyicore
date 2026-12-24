using System;
using System.Collections.Immutable;
using System.Linq;
using DownKyi.Application.Downloads;
using DownKyi.Core.BiliApi.BiliUtils;
using DownKyi.Core.BiliApi.VideoStream;
using DownKyi.Domain.Downloads;
using DownKyi.Models;
using DownKyi.Utils;
using DownKyi.ViewModels.DownloadManager;
using LegacyDownloadStatus = DownKyi.Models.DownloadStatus;

namespace DownKyi.Services.Download;

internal static class DownloadTaskProjectionMapper
{
    public static DownloadTask CreateNewTask(DownloadingItem item, DateTimeOffset createdAtUtc)
    {
        ArgumentNullException.ThrowIfNull(item);
        var downloadBase = item.DownloadBase
            ?? throw new ArgumentException("A new download requires base metadata.", nameof(item));
        var downloading = item.Downloading
            ?? throw new ArgumentException("A new download requires runtime data.", nameof(item));
        if (downloading.DownloadStatus is not (
                LegacyDownloadStatus.NotStarted or LegacyDownloadStatus.WaitForDownload))
        {
            throw new ArgumentException(
                "New downloads must enter through the queued Domain state.",
                nameof(item));
        }

        return DownloadTask.Create(
            new DownloadTaskId(downloadBase.Id),
            ToMetadata(downloadBase),
            new DownloadPlan(
                downloadBase.NeedDownloadContent,
                downloading.DownloadFiles,
                (int)downloading.PlayStreamType,
                ToNfoRequest(item.Metadata)),
            new DownloadOutput(downloadBase.FilePath, downloadBase.FileSize),
            createdAtUtc);
    }

    public static DownloadingItem ToDownloadingItem(DownloadTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        var item = new DownloadingItem { Downloading = new Downloading() };
        Apply(task, item);
        return item;
    }

    public static DownloadedItem ToDownloadedItem(DownloadHistoryRecord history)
    {
        ArgumentNullException.ThrowIfNull(history);
        var downloadBase = ToDownloadBase(history);
        return new DownloadedItem
        {
            DownloadBase = downloadBase,
            HistoryRecord = history,
            Downloaded = new Downloaded
            {
                Id = history.Id.Value,
                MaxSpeedDisplay = history.MaximumSpeedText,
                FinishedTimestamp = history.FinishedTimestamp,
                FinishedTime = history.FinishedTimeText,
                DownloadBase = downloadBase
            }
        };
    }

    public static void Apply(DownloadTask task, DownloadingItem item, DownloadTask? preceding = null)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(item);
        if (preceding == null || preceding.Metadata != task.Metadata ||
            preceding.Plan.RequestedContent != task.Plan.RequestedContent ||
            preceding.Output.BasePath != task.Output.BasePath ||
            preceding.Output.FileSizeText != task.Output.FileSizeText)
        {
            item.DownloadBase = ToDownloadBase(task);
        }
        if (preceding == null || preceding.Plan.NfoRequest != task.Plan.NfoRequest)
        {
            item.Metadata = ToMovieMetadata(task.Plan.NfoRequest);
        }
        item.IsToggleVisible = task.Phase is not (DownloadPhase.Completed or DownloadPhase.Canceled or DownloadPhase.Deleted)
                               && !task.Transfer.HasLegacyProvenance
                               && (task.Phase != DownloadPhase.Failed
                                   || task.Failure is not { IsTransient: false }
                                   || task.Failure.Code is "download.playback.selection-unavailable"
                                       or "download.validate.published-missing");
        item.Failure = task.Failure;
        var downloading = item.Downloading;
        downloading.Id = task.Id.Value;
        if (preceding == null || preceding.Plan.TransferFiles != task.Plan.TransferFiles)
        {
            downloading.DownloadFiles = task.Plan.TransferFiles.ToDictionary(entry => entry.Key, entry => entry.Value);
        }
        if (preceding == null || preceding.Transfer.CompletedFileKeys != task.Transfer.CompletedFileKeys)
        {
            downloading.DownloadedFiles = task.Transfer.CompletedFileKeys.ToList();
        }
        downloading.PlayStreamType = (PlayStreamType)task.Plan.StreamType;
        if (preceding == null || preceding.Transfer.MaximumBytesPerSecond != task.Transfer.MaximumBytesPerSecond)
        {
            downloading.MaxSpeed = task.Transfer.MaximumBytesPerSecond;
        }
        downloading.DownloadBase = item.DownloadBase;
        ApplyActivity(task, item, preceding);

        var status = MapPhase(task.Phase);
        if (downloading.DownloadStatus != status)
        {
            downloading.DownloadStatus = status;
            item.NotifyStatusChanged();
        }
    }

    private static void ApplyActivity(DownloadTask task, DownloadingItem item, DownloadTask? preceding)
    {
        if (preceding == null || preceding.Phase != task.Phase ||
            preceding.Transfer.ActiveContent != task.Transfer.ActiveContent ||
            preceding.Transfer.StatusText != task.Transfer.StatusText ||
            preceding.Failure != task.Failure)
        {
            item.DownloadContent = task.Transfer.ActiveContent;
            item.DownloadStatusTitle = MapStatusText(task);
        }
        if (preceding == null || preceding.Progress != task.Progress)
        {
            ApplyLiveProgress(task.Progress, item);
        }
        if (task.Phase is not (DownloadPhase.Downloading or DownloadPhase.Pausing))
        {
            item.SpeedDisplay = null;
        }
    }

    public static void ApplyLiveProgress(DownloadProgress progress, DownloadingItem item, long maximumBytesPerSecond = 0)
    {
        ArgumentNullException.ThrowIfNull(progress);
        ArgumentNullException.ThrowIfNull(item);
        item.Progress = checked((float)progress.Percentage);
        item.DownloadingFileSize = progress.DownloadedSizeText;
        item.SpeedDisplay = progress.SpeedText;
        item.Downloading.MaxSpeed = Math.Max(
            item.Downloading.MaxSpeed,
            Math.Max(progress.BytesPerSecond, maximumBytesPerSecond));
    }

    private static DownloadTaskMetadata ToMetadata(DownloadBase downloadBase)
    {
        return new DownloadTaskMetadata(
            new DownloadMediaIdentity(
                downloadBase.Bvid,
                downloadBase.Avid,
                downloadBase.Cid,
                downloadBase.EpisodeId,
                downloadBase.Page,
                downloadBase.Order),
            downloadBase.MainTitle,
            downloadBase.Name,
            downloadBase.Duration,
            downloadBase.VideoCodecName,
            new DownloadQuality(downloadBase.Resolution.Id, downloadBase.Resolution.Name),
            new DownloadQuality(downloadBase.AudioCodec.Id, downloadBase.AudioCodec.Name),
            downloadBase.CoverUrl,
            downloadBase.PageCoverUrl,
            downloadBase.ZoneId);
    }

    private static DownloadNfoRequest? ToNfoRequest(MovieMetadata? metadata)
    {
        return metadata == null
            ? null
            : new DownloadNfoRequest(
                metadata.Title,
                metadata.Plot,
                metadata.Year,
                metadata.Genres.ToImmutableArray(),
                metadata.Tags.ToImmutableArray(),
                metadata.Actors.Select(actor => new DownloadNfoActor(actor.Name, actor.Role)).ToImmutableArray(),
                metadata.BilibiliId == null
                    ? null
                    : new DownloadNfoUniqueId(metadata.BilibiliId.Type, metadata.BilibiliId.Value),
                metadata.Premiered,
                metadata.Ratings.Select(rating => new DownloadNfoRating(
                    rating.Name,
                    rating.Value,
                    rating.Max,
                    rating.IsDefault)).ToImmutableArray());
    }

    private static MovieMetadata? ToMovieMetadata(DownloadNfoRequest? request)
    {
        if (request == null)
        {
            return null;
        }

        var metadata = new MovieMetadata
        {
            Title = request.Title,
            Plot = request.Plot,
            Year = request.Year,
            BilibiliId = request.BilibiliId == null
                ? null!
                : new UniqueId(request.BilibiliId.Type, request.BilibiliId.Value),
            Premiered = request.Premiered
        };
        foreach (var genre in request.Genres)
        {
            metadata.Genres.Add(genre);
        }

        foreach (var tag in request.Tags)
        {
            metadata.Tags.Add(tag);
        }

        foreach (var actor in request.Actors)
        {
            metadata.Actors.Add(new Actor(actor.Name, actor.Role));
        }

        foreach (var rating in request.Ratings)
        {
            metadata.Ratings.Add(new Rating(
                rating.Name,
                rating.Value,
                rating.Max,
                rating.IsDefault));
        }

        return metadata;
    }

    private static DownloadBase ToDownloadBase(DownloadTask task)
    {
        return new DownloadBase
        {
            Id = task.Id.Value,
            NeedDownloadContent = task.Plan.RequestedContent,
            Bvid = task.Metadata.Media.Bvid,
            Avid = task.Metadata.Media.Avid,
            Cid = task.Metadata.Media.Cid,
            EpisodeId = task.Metadata.Media.EpisodeId,
            CoverUrl = task.Metadata.CoverAddress,
            PageCoverUrl = task.Metadata.PageCoverAddress,
            ZoneId = task.Metadata.ZoneId,
            Order = task.Metadata.Media.Order,
            MainTitle = task.Metadata.MainTitle,
            Name = task.Metadata.Name,
            Duration = task.Metadata.DurationText,
            VideoCodecName = task.Metadata.VideoCodecName,
            Resolution = new Quality
            {
                Id = task.Metadata.Resolution.Id,
                Name = task.Metadata.Resolution.Name
            },
            AudioCodec = new Quality
            {
                Id = task.Metadata.AudioCodec.Id,
                Name = task.Metadata.AudioCodec.Name
            },
            FilePath = task.Output.BasePath,
            FileSize = task.Output.FileSizeText,
            Page = task.Metadata.Media.Page
        };
    }

    private static DownloadBase ToDownloadBase(DownloadHistoryRecord history)
    {
        return new DownloadBase
        {
            Id = history.Id.Value,
            NeedDownloadContent = history.EffectiveRequestedContent,
            Cid = history.Cid,
            ZoneId = history.ZoneId,
            Order = history.Order,
            MainTitle = history.MainTitle,
            Name = history.Name,
            Duration = history.DurationText,
            VideoCodecName = history.VideoCodecName,
            Resolution = new Quality
            {
                Id = history.ResolutionId,
                Name = history.ResolutionName
            },
            AudioCodec = new Quality
            {
                Name = history.AudioCodecName
            },
            FileSize = history.FileSizeText
        };
    }

    private static LegacyDownloadStatus MapPhase(DownloadPhase phase)
    {
        return phase switch
        {
            DownloadPhase.Pausing => LegacyDownloadStatus.PauseStarted,
            DownloadPhase.Paused or DownloadPhase.Canceled => LegacyDownloadStatus.Pause,
            DownloadPhase.Downloading => LegacyDownloadStatus.Downloading,
            DownloadPhase.Failed => LegacyDownloadStatus.DownloadFailed,
            DownloadPhase.Completed => LegacyDownloadStatus.DownloadSucceed,
            _ => LegacyDownloadStatus.WaitForDownload
        };
    }

    private static string? MapStatusText(DownloadTask task)
    {
        return task.Phase switch
        {
            DownloadPhase.Queued => DictionaryResource.GetString("Waiting"),
            DownloadPhase.Pausing => DictionaryResource.GetString("Pausing"),
            DownloadPhase.Paused => DictionaryResource.GetString("Paused"),
            DownloadPhase.Failed => task.Failure?.Message
                ?? DictionaryResource.GetString("DownloadFailed"),
            DownloadPhase.Downloading when string.IsNullOrWhiteSpace(task.Transfer.StatusText) =>
                DictionaryResource.GetString("WhileDownloading"),
            _ => task.Transfer.StatusText
        };
    }
}
