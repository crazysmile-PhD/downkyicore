using System.Net.Http;
using DownKyi.Application.Bilibili;
using DownKyi.Application.Diagnostics;
using DownKyi.Core.BiliApi.Models.Json;
using DownKyi.Core.BiliApi.Sign;
using DownKyi.Core.BiliApi.VideoStream;
using DownKyi.Domain.Downloads;
using DownKyi.Domain.Results;
using Microsoft.Extensions.Logging;
using static DownKyi.Services.Download.DownloadArtifactFailure;

using static DownKyi.Services.Download.DownloadArtifactIdentity;

namespace DownKyi.Services.Download;

internal sealed class DownloadSubtitleWriter(IWbiKeyProvider wbiKeyProvider, DownloadTaskStateWriter stateWriter,
    ILogger logger, IBilibiliApiClient client)
{
    public async Task<OperationResult<DownloadSubtitleWriteResult>> DownloadSubtitleAsync(
        DownloadTaskId taskId,
        DownloadTaskMetadata metadata,
        string outputBasePath,
        DownloadContentSelection content,
        DownloadSubtitleWriteResult reusable,
        IReadOnlyDictionary<string, string> missingPublishedArtifacts,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(taskId);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputBasePath);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(reusable);
        ArgumentNullException.ThrowIfNull(missingPublishedArtifacts);

        var trackFiles = new Dictionary<long, string>(reusable.TrackFiles);
        var selectedIds = GetRequestedTrackIds(content, reusable, missingPublishedArtifacts);
        var needsAutomaticDefault = content.SelectedSubtitleTrackIds == null && reusable.DefaultFile == null;
        Exception? parseFailure = null;
        SubtitleFetchResult fetchResult;
        try
        {
            if (selectedIds != null && selectedIds.All(trackFiles.ContainsKey)
                && (!needsAutomaticDefault || selectedIds.Count == 1))
            {
                fetchResult = new SubtitleFetchResult([], selectedIds)
                {
                    FirstTrackId = needsAutomaticDefault ? selectedIds.Single() : null
                };
            }
            else
            {
                var reusableIds = trackFiles.Keys.ToHashSet();
                fetchResult = await WbiRequestExecutor.ExecuteAsync(
                    wbiKeyProvider,
                    (keys, unixTimeSeconds) => client.GetSubtitleSelectionAsync(
                        keys,
                        unixTimeSeconds,
                        metadata.Media.Avid,
                        metadata.Media.Bvid,
                        metadata.Media.Cid,
                        e => parseFailure ??= e,
                        cancellationToken,
                        selectedIds,
                        new SubtitleTrackPreference(
                            content.PreferredSubtitleLanguage,
                            content.PreferredSubtitleType),
                        reusableIds),
                    TimeProvider.System,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (HttpRequestException e)
        {
            logger.LogErrorMessage("Subtitle download failed.", e);
            return SubtitleArtifactFailure(
                GetArtifactHttpFailureCode("subtitle", e.StatusCode),
                "The requested subtitles could not be downloaded.");
        }
        catch (IOException e)
        {
            logger.LogErrorMessage("Subtitle response could not be read.", e);
            return SubtitleArtifactFailure(
                SubtitleResponseReadFailureCode,
                "The requested subtitle response could not be read.");
        }

        if (parseFailure != null)
        {
            logger.LogErrorMessage("Subtitle response parsing failed.", parseFailure);
            return SubtitleArtifactFailure(
                "download.artifact.subtitle.parse",
                "The requested subtitle response was invalid.");
        }

        var subRipTexts = fetchResult.Subtitles;
        var returnedTrackIds = subRipTexts.Select(static subtitle => subtitle.TrackId).ToHashSet();
        if (returnedTrackIds.Count != subRipTexts.Count)
        {
            return SubtitleArtifactFailure(
                "download.artifact.subtitle.duplicate-track",
                "The subtitle response contained duplicate track identifiers.");
        }

        var defaultTrackId = needsAutomaticDefault ? fetchResult.FirstTrackId : content.DefaultSubtitleTrackId;
        var hasMissingSelectedTrack = !returnedTrackIds.SetEquals(
            fetchResult.ExpectedTrackIds.Where(id => !trackFiles.ContainsKey(id)));
        var hasMissingDefaultTrack = defaultTrackId is { } defaultId
            ? !returnedTrackIds.Contains(defaultId) && !trackFiles.ContainsKey(defaultId)
            : needsAutomaticDefault && trackFiles.Count > 0;
        if (hasMissingSelectedTrack || hasMissingDefaultTrack)
        {
            logger.LogWarningMessage("Not all selected subtitle tracks were returned for the download task.");
            return SubtitleArtifactFailure(
                "download.artifact.subtitle.missing-tracks",
                "One or more selected subtitle tracks were not available.");
        }

        if (subRipTexts.Count == 0 && trackFiles.Count == 0)
        {
            logger.LogWarningMessage("No usable subtitles were returned for the download task.");
            return OperationResult.Success(DownloadSubtitleWriteResult.NotAvailable());
        }

        var duplicateLanguageDescriptions = subRipTexts
            .GroupBy(subtitle => subtitle.LanDoc, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var outputFiles = subRipTexts.ToDictionary(
            subtitle => subtitle.TrackId,
            subtitle =>
            {
                if (missingPublishedArtifacts.TryGetValue(GetSubtitleArtifactKey(subtitle.TrackId), out var original))
                {
                    return Path.Combine(Path.GetDirectoryName(outputBasePath)!, Path.GetFileName(original));
                }

                var fileLabel = duplicateLanguageDescriptions.Contains(subtitle.LanDoc)
                    ? $"{subtitle.LanDoc}_{subtitle.TrackId}"
                    : subtitle.LanDoc;
                return DownloadOutputLayout.GetSubtitleTrackPath(outputBasePath, fileLabel);
            });
        if (outputFiles.Values.Concat(trackFiles.Values).Select(Path.GetFileName)
                .Distinct(StringComparer.OrdinalIgnoreCase).Count() != outputFiles.Count + trackFiles.Count)
        {
            return SubtitleArtifactFailure(
                "download.artifact.subtitle.duplicate-output",
                "Selected subtitle tracks would overwrite the same output file.");
        }

        foreach (var subRip in subRipTexts)
        {
            var srtFile = outputFiles[subRip.TrackId];
            try
            {
                await stateWriter.ClaimTransferFileAsync(
                    taskId,
                    GetSubtitleTrackTransferKey(subRip.TrackId),
                    srtFile,
                    cancellationToken).ConfigureAwait(false);
                await DownloadArtifactWriter.WriteStagedTextAsync(srtFile, subRip.SrtString, cancellationToken)
                    .ConfigureAwait(false);
                var integrity = DownloadFileIntegrity.Check(srtFile);
                if (!integrity.IsUsable)
                {
                    return SubtitleArtifactFailure(
                        "download.artifact.subtitle.invalid",
                        $"Subtitle output validation failed. {integrity.Reason}");
                }

                trackFiles.Add(subRip.TrackId, srtFile);
            }
            catch (IOException e)
            {
                logger.LogErrorMessage("Subtitle download failed.", e);
                return SubtitleArtifactFailure(
                    SubtitleOutputWriteFailureCode,
                    "A requested subtitle could not be written.");
            }
            catch (UnauthorizedAccessException e)
            {
                logger.LogErrorMessage("Subtitle download was denied.", e);
                return SubtitleArtifactFailure(
                    "download.artifact.subtitle.permission",
                    "Permission was denied while writing a requested subtitle.");
            }
        }

        var defaultSubtitleFile = reusable.DefaultFile;
        if (defaultSubtitleFile == null && defaultTrackId is { } sourceId)
        {
            defaultSubtitleFile = DownloadOutputLayout.GetDefaultSubtitlePath(outputBasePath);
            try
            {
                await stateWriter.ClaimTransferFileAsync(
                    taskId,
                    DefaultSubtitleTransferKey,
                    defaultSubtitleFile,
                    cancellationToken).ConfigureAwait(false);
                await DownloadArtifactWriter.WriteStagedFileAsync(defaultSubtitleFile, async (output, token) =>
                {
                    var source = File.OpenRead(trackFiles[sourceId]);
                    await using (source.ConfigureAwait(false))
                    {
                        await source.CopyToAsync(output, token).ConfigureAwait(false);
                    }
                }, cancellationToken).ConfigureAwait(false);
                var integrity = DownloadFileIntegrity.Check(defaultSubtitleFile);
                if (!integrity.IsUsable)
                {
                    return SubtitleArtifactFailure(
                        "download.artifact.subtitle.invalid",
                        $"Default subtitle output validation failed. {integrity.Reason}");
                }
            }
            catch (IOException e)
            {
                logger.LogErrorMessage("Default subtitle write failed.", e);
                return SubtitleArtifactFailure(
                    SubtitleOutputWriteFailureCode,
                    "The default subtitle could not be written.");
            }
            catch (UnauthorizedAccessException e)
            {
                logger.LogErrorMessage("Default subtitle write was denied.", e);
                return SubtitleArtifactFailure(
                    "download.artifact.subtitle.permission",
                    "Permission was denied while writing the default subtitle.");
            }
        }

        return OperationResult.Success(DownloadSubtitleWriteResult.Created(
            trackFiles,
            defaultSubtitleFile));
    }

    private static IReadOnlyCollection<long>? GetRequestedTrackIds(
        DownloadContentSelection content,
        DownloadSubtitleWriteResult reusable,
        IReadOnlyDictionary<string, string> missingPublishedArtifacts)
    {
        if (content.SelectedSubtitleTrackIds is { } selected)
        {
            return selected;
        }

        if (reusable.DefaultFile == null && !missingPublishedArtifacts.ContainsKey(DefaultSubtitleArtifactKey))
        {
            return null;
        }

        var ids = reusable.TrackFiles.Keys.ToHashSet();
        foreach (var key in missingPublishedArtifacts.Keys)
        {
            if (TryGetSubtitleTrackIdFromArtifactKey(key, out var trackId))
            {
                ids.Add(trackId);
            }
        }

        return ids.Count == 0 ? null : ids;
    }

    private static OperationResult<DownloadSubtitleWriteResult> SubtitleArtifactFailure(
        string code,
        string message)
    {
        return OperationResult.Failure<DownloadSubtitleWriteResult>(
            OperationError.Unexpected(code, message));
    }
}
