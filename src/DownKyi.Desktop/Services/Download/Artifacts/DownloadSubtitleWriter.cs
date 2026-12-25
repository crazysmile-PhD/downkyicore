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
        DownloadExecutionContext context,
        DownloadSubtitleWriteResult reusable,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(reusable);
        var taskId = context.TaskId;
        var metadata = context.Input.Metadata;
        var content = context.Input.RequestedContent;
        var trackFiles = new Dictionary<long, string>(reusable.TrackFiles);
        var preference = new SubtitleTrackPreference(content.PreferredSubtitleLanguage, content.PreferredSubtitleType);
        var selectedIds = GetRequestedTrackIds(content, preference, reusable, context.MissingPublishedArtifacts);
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
                        preference,
                        reusableIds,
                        context.Player),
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

        var outputFiles = GetOutputFiles(context, fetchResult, reusable);
        if (outputFiles.Values.Concat(trackFiles.Values).Select(Path.GetFileName)
                .Distinct(StringComparer.OrdinalIgnoreCase).Count() != outputFiles.Count + trackFiles.Count)
        {
            return SubtitleArtifactFailure(
                "download.artifact.subtitle.duplicate-output",
                "Selected subtitle tracks would overwrite the same output file.");
        }

        if (outputFiles.Count > 0)
        {
            try
            {
                var owners = await ClaimTrackFilesAsync(context, outputFiles, cancellationToken)
                    .ConfigureAwait(false);

                if (owners.Count != outputFiles.Count)
                {
                    return SubtitleArtifactFailure(
                        "download.artifact.subtitle.duplicate-output",
                        "The subtitle output belongs to another transfer.");
                }

                foreach (var subRip in subRipTexts)
                {
                    var srtFile = outputFiles[subRip.TrackId];
                    await DownloadArtifactWriter.WriteStagedTextAsync(srtFile, subRip.SrtString, cancellationToken)
                        .ConfigureAwait(false);
                    var integrity = DownloadFileIntegrity.Check(srtFile);
                    if (!integrity.IsUsable)
                    {
                        return SubtitleArtifactFailure(
                            "download.artifact.subtitle.invalid",
                            $"Subtitle output validation failed. {integrity.Reason}");
                    }

                    await stateWriter.CompleteTransferFileAsync(taskId, owners[subRip.TrackId], cancellationToken)
                        .ConfigureAwait(false);
                    trackFiles.Add(subRip.TrackId, srtFile);
                }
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
            var defaultKey = context.TransferKeyPrefix + DefaultSubtitleTransferKey;
            defaultSubtitleFile = DownloadOutputLayout.GetDefaultSubtitlePath(context.WorkingBasePath);
            try
            {
                await stateWriter.ClaimTransferFileAsync(
                    taskId,
                    defaultKey,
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

                await stateWriter.CompleteTransferFileAsync(taskId, defaultKey, cancellationToken)
                    .ConfigureAwait(false);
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

    private async Task<Dictionary<long, string>> ClaimTrackFilesAsync(
        DownloadExecutionContext context,
        Dictionary<long, string> files,
        CancellationToken cancellationToken)
    {
        var claims = files.Select(file =>
            new KeyValuePair<string, string>(context.TransferKeyPrefix + GetSubtitleTrackTransferKey(file.Key), file.Value)).ToArray();
        var task = await stateWriter.ClaimTransferFilesAsync(context.TaskId, claims, cancellationToken)
            .ConfigureAwait(false);
        var owners = new Dictionary<long, string>();
        foreach (var (key, file) in task.Plan.TransferFiles)
        {
            if (TryGetSubtitleTrackIdFromTransferKey(key, out var id, context.TransferKeyPrefix)
                && files.TryGetValue(id, out var path) && file == path)
            {
                owners[id] = key;
            }
        }

        return owners;
    }

    private static Dictionary<long, string> GetOutputFiles(
        DownloadExecutionContext context,
        SubtitleFetchResult fetched,
        DownloadSubtitleWriteResult reusable)
    {
        var outputBasePath = context.WorkingBasePath;
        var missingPublishedArtifacts = context.MissingPublishedArtifacts;
        var claims = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, file) in context.Input.TransferFiles)
        {
            if (TryGetSubtitleTrackIdFromTransferKey(key, out var trackId, context.TransferKeyPrefix))
            {
                claims[file] = trackId;
            }
        }

        var duplicateLabels = fetched.Subtitles.Select(subtitle => subtitle.LanDoc)
            .Concat(fetched.ReusedTrackLabels)
            .GroupBy(label => label, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var reservedNames = reusable.TrackFiles.Values.Concat(missingPublishedArtifacts.Values)
            .Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var files = new Dictionary<long, string>();
        foreach (var subtitle in fetched.Subtitles.OrderBy(subtitle => subtitle.TrackId))
        {
            if (missingPublishedArtifacts.TryGetValue(GetSubtitleArtifactKey(subtitle.TrackId), out var original))
            {
                files.Add(subtitle.TrackId, Path.Combine(Path.GetDirectoryName(outputBasePath)!, Path.GetFileName(original)));
                continue;
            }

            var path = DownloadOutputLayout.GetSubtitleTrackPath(outputBasePath, subtitle.LanDoc);
            if (duplicateLabels.Contains(subtitle.LanDoc) || !TryReserve(path, subtitle.TrackId))
            {
                var trackSuffix = $"_{subtitle.TrackId}";
                path = DownloadOutputLayout.GetSubtitleTrackPath(outputBasePath, subtitle.LanDoc, trackSuffix);
                for (var suffix = 1; !TryReserve(path, subtitle.TrackId); suffix++)
                {
                    path = DownloadOutputLayout.GetSubtitleTrackPath(
                        outputBasePath, subtitle.LanDoc, $"{trackSuffix}({suffix})");
                }
            }

            files.Add(subtitle.TrackId, path);
        }

        return files;

        bool TryReserve(string path, long id) =>
            (!claims.TryGetValue(path, out var owner) || owner == id)
            && reservedNames.Add(Path.GetFileName(path));
    }

    private static IReadOnlyCollection<long>? GetRequestedTrackIds(
        DownloadContentSelection content,
        SubtitleTrackPreference preference,
        DownloadSubtitleWriteResult reusable,
        IReadOnlyDictionary<string, string> missingPublishedArtifacts)
    {
        if (content.SelectedSubtitleTrackIds is { } selected)
        {
            return selected;
        }

        if (!preference.IsConfigured && reusable.DefaultFile == null
            && !missingPublishedArtifacts.ContainsKey(DefaultSubtitleArtifactKey))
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
