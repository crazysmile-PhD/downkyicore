using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Media;
using DownKyi.Domain.Downloads;
using DownKyi.Domain.Results;
using DownKyi.Images;
using DownKyi.Models;
using DownKyi.Utils;
using DownKyi.ViewModels.DownloadManager;

namespace DownKyi.Services.Download;

internal sealed class DownloadActivityPresenter
{
    private readonly DownloadTaskProjectionStore _projectionStore;
    private readonly DownloadTaskStateWriter _stateWriter;

    public DownloadActivityPresenter(
        DownloadTaskProjectionStore projectionStore,
        DownloadTaskStateWriter stateWriter)
    {
        _projectionStore = projectionStore ?? throw new ArgumentNullException(nameof(projectionStore));
        _stateWriter = stateWriter ?? throw new ArgumentNullException(nameof(stateWriter));
    }

    public void Reset(DownloadExecutionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _projectionStore.UpdatePresentation(context.TaskId, downloading =>
        {
            downloading.DownloadStatusTitle = string.Empty;
            downloading.DownloadContent = string.Empty;
        });
    }

    public Task ShowParsingAsync(
        DownloadExecutionContext context,
        CancellationToken cancellationToken)
    {
        return ShowActivityAsync(
            context,
            contentResourceKey: null,
            titleResourceKey: "Parsing",
            resetProgress: true,
            cancellationToken);
    }

    public Task ShowMuxingAsync(
        DownloadExecutionContext context,
        CancellationToken cancellationToken)
    {
        return ShowActivityAsync(
            context,
            "DownloadingVideo",
            "MixedFlow",
            resetProgress: false,
            cancellationToken);
    }

    public Task ShowConcatenatingAsync(
        DownloadExecutionContext context,
        CancellationToken cancellationToken)
    {
        return ShowActivityAsync(
            context,
            "DownloadingVideo",
            "ConcatVideos",
            resetProgress: false,
            cancellationToken);
    }

    public Task ShowDownloadingArtifactAsync(
        DownloadExecutionContext context,
        string contentResourceKey,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentResourceKey);
        return ShowActivityAsync(
            context,
            contentResourceKey,
            "WhileDownloading",
            resetProgress: false,
            cancellationToken);
    }

    public static DownloadFailure CreateRetryableFailure()
    {
        return new DownloadFailure(
            "download.runtime.failed",
            DictionaryResource.GetString("DownloadFailed"),
            true);
    }

    public static DownloadFailure CreateFailure(OperationError? error)
    {
        if (error == null)
        {
            return CreateRetryableFailure();
        }

        var isNotFound = error.Kind == OperationErrorKind.NotFound;
        var canRetry = !isNotFound && error.Code is not ("download.publish.reconcile"
            or "download.media.recreate-task" or "download.resolve.recreate-task" or "download.media.contract"
            or "download.media.durl-audio-only" or "download.cover.convert");
        var resourceKey = error.Code switch
        {
            "download.transfer.tls.untrusted" => "DownloadTlsUntrusted",
            "download.transfer.tls.expired" => "DownloadTlsExpired",
            "download.transfer.tls.not-yet-valid" => "DownloadTlsNotYetValid",
            "download.transfer.tls.hostname" => "DownloadTlsHostnameMismatch",
            "download.transfer.tls.chain" => "DownloadTlsInvalidChain",
            "download.transfer.tls.handshake" => "DownloadTlsHandshakeFailed",
            _ when IsSubtitleFailureCode(error.Code) => "SubtitleDownloadFailed",
            _ => "DownloadFailed"
        };
        var summary = isNotFound ? error.Message : DictionaryResource.GetString(resourceKey);
        return new DownloadFailure(error.Code, summary, canRetry) { Detail = error.UserDetail };
    }

    public static string FormatRefreshFailure(string cause, string refreshCode) =>
        DictionaryResource.Format("DownloadRefreshAfterFailure", "{0} Refreshing the download address also failed ({1}).", cause, refreshCode);

    public static string FormatMuxFailure(FfmpegOperationResult result, string fallback)
    {
        if (result.CompatibilityKind is { } compatibilityKind)
        {
            return FfmpegCompatibilityMessage.Format(compatibilityKind);
        }

        if (result.ProbeError is { } probe)
        {
            var description = probe.Code switch
            {
                -2 => DictionaryResource.GetString("DownloadProbeMissing", probe.Description),
                -1094995529 => DictionaryResource.GetString("DownloadProbeInvalid", probe.Description),
                _ => probe.Description
            };
            return DictionaryResource.Format("DownloadProbeFailure", "FFprobe could not read segment {0}: {1} ({2}).",
                probe.Segment, description, probe.Code);
        }
        var detail = result.FailureReason ?? fallback;
        return result.FailureStage == FfmpegOperationFailureStage.Cover
            ? DictionaryResource.Format("DownloadCoverFfmpegFailure", "FFmpeg cover conversion: {0}", detail)
            : DictionaryResource.Format("DownloadMediaFfmpegFailure", "FFmpeg media processing: {0}", detail);
    }

    public static string FormatFailureDetails(DownloadFailure failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        var guidanceKey = GetFailureDetailsResourceKey(failure.Code);
        var detail = failure.Detail;
        if (string.IsNullOrEmpty(detail))
            detail = DictionaryResource.GetString(guidanceKey);
        else if (failure.Code != "download.transfer.resume-rejected" && guidanceKey != "DownloadFailureGenericDetails")
            detail = $"{detail}\n{DictionaryResource.GetString(guidanceKey)}".TrimEnd();
        var code = IsSafeDiagnosticCode(failure.Code)
            ? failure.Code
            : DictionaryResource.GetString("DownloadFailureUnknownCode");
        return $"{detail}\n\n" +
               $"{DictionaryResource.GetString("DownloadFailureCode")}: {code}";
    }

    private static string GetFailureDetailsResourceKey(string code)
    {
        return code switch
        {
            DownloadTaskStateWriter.LegacyBackendRemovedFailureCode
                or "download.transfer.legacy-cleanup-failed" => "DownloadFailureLegacyDetails",

            "download.runtime.unavailable" => "DownloadFailureRuntimeDetails",

            "download.transfer.tls.untrusted"
                or "download.transfer.tls.expired"
                or "download.transfer.tls.not-yet-valid"
                or "download.transfer.tls.hostname"
                or "download.transfer.tls.chain"
                or "download.transfer.tls.handshake" => "DownloadFailureTlsDetails",

            "download.transfer.http-429"
                or "download.artifact.cover.http-429"
                or "download.artifact.danmaku.http-429"
                or "download.artifact.subtitle.http-429" => "DownloadFailureRateLimitDetails",

            "download.transfer.http-401"
                or "download.transfer.http-client-error" => "DownloadFailureAccessDetails",

            "download.artifact.cover.http-401"
                or "download.artifact.cover.http-403" => "DownloadFailureCoverAccessDetails",

            "download.artifact.danmaku.http-401"
                or "download.artifact.subtitle.http-401"
                or "download.artifact.danmaku.http-403"
                or "download.artifact.subtitle.http-403" => "DownloadFailureArtifactAccessDetails",

            "download.transfer.http-403"
                or "download.transfer.http-404" => "DownloadFailureExpiredAddressDetails",

            "download.playback.selection-unavailable" => "DownloadFailurePlaybackSelectionDetails",

            "download.media.recreate-task"
            or "download.resolve.recreate-task"
            or "download.media.contract"
            or "download.media.durl-audio-only"
            or "download.media.missing"
            or "download.media.descriptor"
            or "download.media.url"
            or "download.media.audio"
            or "download.media.video"
            or "download.media.durl"
            or "download.validate.no-resource"
            or "download.transfer.no-address"
            or "download.finalize.no-output" => "DownloadFailureUnavailableDetails",

            "download.transfer.disk"
            or "download.media.directory"
            or "download.resolve.directory"
            or "download.publish.collision"
            or DownloadArtifactFailure.SubtitleOutputWriteFailureCode
            or "download.transfer.cleanup"
            or "download.transfer.cleanup-failed"
            or "download.transfer.source-change-cleanup"
            or "download.artifact.cover.permission"
            or "download.artifact.danmaku.permission"
            or "download.artifact.subtitle.permission"
            or "download.artifact.nfo.io"
            or "download.artifact.nfo.permission" => "DownloadFailureStorageDetails",

            "download.transfer.invalid-media"
            or "download.media.durl-manifest"
            or "download.validate.media"
            or "download.validate.unpublished-invalid"
            or "download.artifact.cover.invalid"
            or "download.artifact.danmaku.invalid"
            or "download.artifact.subtitle.invalid"
            or "download.artifact.nfo.invalid" => "DownloadFailureInvalidOutputDetails",

            "download.validate.subtitle"
            or "download.artifact.subtitle.parse"
            or "download.artifact.subtitle.duplicate-track"
            or "download.artifact.subtitle.missing-tracks"
            or "download.artifact.subtitle.duplicate-output" => "DownloadFailureSubtitleDetails",

            "download.validate.danmaku"
            or "download.artifact.danmaku.parse"
            or "download.artifact.danmaku.xml"
            or "download.artifact.danmaku.data"
            or "download.artifact.danmaku.io"
            or "download.artifact.danmaku.snapshot-incomplete"
            or "download.artifact.cover.io"
            or "download.artifact.nfo.xml"
            or "download.artifact.unknown" => "DownloadFailureArtifactDetails",

            "download.mux.media-kind"
            or "download.mux.dash"
            or "download.mux.durl-input"
            or "download.mux.durl"
            or "download.mux.concat"
            or "download.cover.process"
            or "download.finalize.unvalidated"
            or "download.publish.unvalidated"
            or "download.publish.invalid" => "DownloadFailureProcessingDetails",

            "download.cover.convert" => "DownloadFailureCoverConversionDetails",

            "download.publish.reconcile" => "DownloadFailurePublicationRecoveryDetails",

            "download.validate.published-missing" => "DownloadFailurePublishedArtifactDetails",
            "download.validate.published-invalid" => "DownloadFailureInvalidPublishedArtifactDetails",

            "download.transfer.network"
            or "download.transfer.slow-source"
            or "download.transfer.timeout"
            or "download.transfer.http-408"
            or "download.transfer.http-server-error"
            or "download.transfer.resume-rejected"
            or "download.transfer.redirect-limit"
            or "download.transfer.redirect-location-missing"
            or DownloadArtifactFailure.SubtitleResponseReadFailureCode
            or "download.artifact.cover.http"
            or "download.artifact.cover.http-408"
            or "download.artifact.cover.http-server-error"
            or "download.artifact.danmaku.http"
            or "download.artifact.danmaku.http-408"
            or "download.artifact.danmaku.http-server-error"
            or "download.artifact.subtitle.http"
            or "download.artifact.subtitle.http-408"
            or "download.artifact.subtitle.http-server-error" => "DownloadFailureNetworkDetails",

            _ => "DownloadFailureGenericDetails"
        };
    }

    private static bool IsSubtitleFailureCode(string code)
    {
        return code is DownloadArtifactFailure.SubtitleResponseReadFailureCode
            or DownloadArtifactFailure.SubtitleOutputWriteFailureCode
            or "download.artifact.subtitle.http"
            or "download.artifact.subtitle.http-401"
            or "download.artifact.subtitle.http-403"
            or "download.artifact.subtitle.http-408"
            or "download.artifact.subtitle.http-429"
            or "download.artifact.subtitle.http-server-error"
            or "download.artifact.subtitle.parse"
            or "download.artifact.subtitle.duplicate-track"
            or "download.artifact.subtitle.missing-tracks"
            or "download.artifact.subtitle.duplicate-output"
            or "download.artifact.subtitle.invalid"
            or "download.artifact.subtitle.permission";
    }

    internal static bool IsSafeDiagnosticCode(string? code)
    {
        if (code is null || code.Length is < 1 or > 100
            || !code.StartsWith("download.", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var character in code)
        {
            if (!char.IsAsciiLetterOrDigit(character)
                && character is not ('.' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    public static string CreateDirectoryError(string path)
    {
        return $"{path}{DictionaryResource.GetString("DirectoryError")}";
    }

    public static string CreateAdmissionError(IOException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return DictionaryResource.GetString(exception is DownloadOutputCollisionException
            ? "DownloadOutputCollision"
            : "DirectoryError");
    }

    public void ShowTransferActivity(
        DownloadExecutionContext context,
        string transferKey,
        bool isAudio,
        string? pairedTransferKey = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        bool IsResuming(string key) => context.Input.TransferFiles.ContainsKey(key) &&
            !context.Input.CompletedTransferKeys.Contains(key, StringComparer.Ordinal);
        var resuming = IsResuming(transferKey) || pairedTransferKey != null && IsResuming(pairedTransferKey);
        _projectionStore.UpdatePresentation(context.TaskId, downloading =>
        {
            downloading.DownloadStatusTitle = DictionaryResource.GetString("WhileDownloading");
            downloading.DownloadContent = DictionaryResource.GetString(pairedTransferKey != null
                ? "DownloadAudioAndVideo" : isAudio ? "DownloadingAudio" : "DownloadingVideo");
            if (!resuming)
            {
                downloading.DownloadingFileSize = string.Empty;
                downloading.Progress = 0;
            }
            downloading.SpeedDisplay = resuming
                ? DictionaryResource.GetString("DownloadPreparingResume", "Preparing to resume…")
                : string.Empty;
        });
    }

    private async Task ShowActivityAsync(
        DownloadExecutionContext context,
        string? contentResourceKey,
        string titleResourceKey,
        bool resetProgress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var title = DictionaryResource.GetString(titleResourceKey);
        var content = contentResourceKey == null
            ? string.Empty
            : DictionaryResource.GetString(contentResourceKey);
        await _stateWriter.UpdateActivityAsync(
            context.TaskId,
            content,
            title,
            cancellationToken).ConfigureAwait(true);
        _projectionStore.UpdatePresentation(context.TaskId, downloading =>
        {
            downloading.SpeedDisplay = string.Empty;
            if (resetProgress && context.Input.TransferFiles.Count > context.Input.CompletedTransferKeys.Count)
            {
                return;
            }
            downloading.DownloadingFileSize = string.Empty;
            if (resetProgress)
            {
                downloading.Progress = 0;
            }
        });
    }
}
