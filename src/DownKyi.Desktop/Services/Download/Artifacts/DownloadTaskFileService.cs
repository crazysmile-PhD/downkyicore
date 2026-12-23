using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Diagnostics;
using DownKyi.Application.Downloads;
using DownKyi.Domain.Downloads;
using DownKyi.Domain.Results;
using DownKyi.ViewModels.DownloadManager;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace DownKyi.Services.Download;

internal sealed class DownloadTaskFileService
{
    private readonly ILogger<DownloadTaskFileService> _logger;
    private readonly DownloadTaskStaging? _staging;
    private readonly DownloadTaskStateWriter? _stateWriter;
    private readonly IDownloadHistoryService? _history;

    public DownloadTaskFileService(
        ILogger<DownloadTaskFileService> logger,
        DownloadTaskStaging? staging = null,
        DownloadTaskStateWriter? stateWriter = null,
        IDownloadHistoryService? history = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _staging = staging;
        _stateWriter = stateWriter;
        _history = history;
    }

    public Task<DownloadFileDeletionResult> DeleteGeneratedFilesAsync(
        DownloadingItem downloading,
        DownloadTask task,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(downloading);
        ArgumentNullException.ThrowIfNull(task);
        cancellationToken.ThrowIfCancellationRequested();
        if (downloading.DownloadBase?.Id != task.Id.Value)
        {
            throw new InvalidOperationException("Download task identity changed during deletion.");
        }

        if (_staging != null)
        {
            return Task.FromResult(_staging.CleanupTask(task)
                ? new DownloadFileDeletionResult(1, 0)
                : new DownloadFileDeletionResult(1, 1));
        }

        return Task.FromResult(new DownloadFileDeletionResult(0, 0));
    }

    public Task<DownloadFileDeletionResult> DeleteLegacyStagingAsync(
        DownloadTask task,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        cancellationToken.ThrowIfCancellationRequested();
        if (_staging == null)
        {
            _logger.LogWarningMessage("Legacy transfer staging cleanup is unavailable.");
            return Task.FromResult(new DownloadFileDeletionResult(1, 1));
        }

        return Task.FromResult(_staging.CleanupTask(task)
            ? new DownloadFileDeletionResult(1, 0)
            : new DownloadFileDeletionResult(1, 1));
    }

    public Task<DownloadFileDeletionResult> DeleteUnpublishedArtifactsAsync(
        DownloadExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        if (_staging == null)
        {
            _logger.LogWarningMessage("Task-private staging cleanup is unavailable.");
            return Task.FromResult(new DownloadFileDeletionResult(1, 1));
        }

        return Task.FromResult(_staging.CleanupTask(context.TaskId, context.Input.OutputBasePath, context.Input.StagingToken)
            ? new DownloadFileDeletionResult(1, 0)
            : new DownloadFileDeletionResult(1, 1));
    }

    public async Task<OperationResult> PublishAsync(
        DownloadExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.ValidatedOutput is not { } validated)
        {
            return OperationResult.Failure(new OperationError(
                "download.publish.unvalidated",
                "Only validated download artifacts may be published.",
                OperationErrorKind.Validation));
        }

        var published = CheckPublishedDestinations(context, validated);
        if (!published.IsSuccess || validated.Artifacts.All(artifact => artifact.AlreadyPublished))
        {
            return published;
        }

        foreach (var artifact in validated.PendingArtifacts)
        {
            if (context.PublishedArtifacts.ContainsKey(artifact.Key))
            {
                continue;
            }

            var result = await PublishArtifactAsync(context, artifact.Key, artifact.Path, cancellationToken).ConfigureAwait(true);
            if (!result.IsSuccess)
            {
                return result;
            }
        }

        return CheckPublishedDestinations(context, validated);
    }

    internal static OperationResult CheckPublishedDestinations(
        DownloadExecutionContext context,
        DownloadActionExecutionSummary validated) =>
        validated.Artifacts.All(artifact => !artifact.AlreadyPublished ||
            context.PublishedArtifacts.TryGetValue(artifact.Key, out var path) && path == artifact.Path) &&
        context.PublishedArtifacts.Values.All(path => context.CheckPublishedFile(path).IsUsable)
            ? OperationResult.Success()
            : OperationResult.Failure(new OperationError(
                "download.validate.published-missing",
                "A published download destination is missing or has changed.",
                OperationErrorKind.Conflict));

    private async Task<OperationResult> PublishArtifactAsync(
        DownloadExecutionContext context,
        string key,
        string stagedFile,
        CancellationToken cancellationToken)
    {
        if (_staging == null || _stateWriter == null || context.StagingDirectory == null)
        {
            throw new InvalidOperationException("Task-private staging is required for publication.");
        }

        var fullSource = Path.GetFullPath(stagedFile);
        var stagingPath = Path.GetFullPath(context.StagingDirectory);
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(Path.GetDirectoryName(fullSource), stagingPath, comparison))
        {
            throw new InvalidOperationException("Only a task-private staged file may be published.");
        }

        var integrity = key == DownloadArtifactIdentity.DanmakuXmlTransferKey
            ? context.CheckDanmakuXml(fullSource, cancellationToken)
            : DownloadFileIntegrity.CheckArtifact(key, fullSource);
        if (!integrity.IsUsable)
        {
            return OperationResult.Failure(new OperationError(
                "download.publish.invalid",
                $"Staged artifact validation failed. {integrity.Reason}",
                OperationErrorKind.Validation));
        }

        var outputRoot = Path.GetDirectoryName(Path.GetFullPath(context.Input.OutputBasePath))!;
        var destination = Path.Combine(outputRoot, Path.GetFileName(fullSource));
        context.EnsureActive(cancellationToken);
        var isPackage = key == DownloadArtifactIdentity.InteractivePackageKey;
        var stamp = DownloadFileStamp.Read(fullSource, isPackage);
        if (stamp == null)
        {
            return OperationResult.Failure(new OperationError(
                "download.publish.invalid",
                "The staged download is missing or redirected.",
                OperationErrorKind.Validation));
        }

        DownloadPublishingArtifact publishing;
        try
        {
            publishing = await FingerprintAsync(key, fullSource, cancellationToken).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return OperationResult.Failure(new OperationError(
                "download.publish.invalid", "The staged download could not be verified.", OperationErrorKind.Conflict));
        }

        if (isPackage)
        {
            await _stateWriter.UpdateOutputFileSizeAsync(
                context.TaskId, DownKyi.Core.Utils.Format.FormatFileSize(publishing.Length), cancellationToken)
                .ConfigureAwait(true);
        }

        if (context.VerifiedPendingArtifact is { } pending && pending.Key == key)
        {
            if (pending != publishing)
            {
                return OperationResult.Failure(new OperationError(
                    "download.publish.reconcile",
                    "The staged file no longer matches the pending publication.",
                    OperationErrorKind.Conflict));
            }
        }
        else
        {
            await _stateWriter.BeginPublishingArtifactAsync(
                context.TaskId, publishing, cancellationToken).ConfigureAwait(true);
        }

        context.EnsureActive(cancellationToken);
        if (DownloadFileStamp.Read(fullSource, isPackage) != stamp || !isPackage && stamp.Value.Length != publishing.Length)
        {
            return OperationResult.Failure(new OperationError(
                "download.publish.reconcile",
                "The staged file changed during publication.",
                OperationErrorKind.Conflict));
        }

        try
        {
            if (isPackage)
            {
                Directory.Move(fullSource, destination);
            }
            else
            {
                File.Move(fullSource, destination, overwrite: false);
            }
        }
        catch (IOException exception)
        {
            _logger.LogWarningMessage(
                $"Staged download could not be published; task={DownloadDiagnosticLogger.ShortId(context.TaskId.Value)}.",
                exception);
            return OperationResult.Failure(new OperationError(
                "download.publish.collision",
                "The destination already exists or could not be published.",
                OperationErrorKind.Conflict));
        }

        await _stateWriter.RecordPublishedArtifactAsync(
            context.TaskId, publishing, destination, CancellationToken.None).ConfigureAwait(true);
        context.RecordPublishedArtifact(key, destination, stamp.Value);
        return OperationResult.Success();
    }

    public Task<(DownloadTask Task, bool CanRun)> ReconcileAtStartupAsync(
        DownloadTask task,
        CancellationToken cancellationToken) =>
        ReconcilePublishingAsync(task, deferStagedVerification: true, cancellationToken);

    public Task<(DownloadTask Task, bool CanRun)> ReconcilePublishingAsync(
        DownloadTask task,
        CancellationToken cancellationToken) =>
        ReconcilePublishingAsync(task, deferStagedVerification: false, cancellationToken);

    private async Task<(DownloadTask Task, bool CanRun)> ReconcilePublishingAsync(
        DownloadTask task,
        bool deferStagedVerification,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(task);
        cancellationToken.ThrowIfCancellationRequested();
        var publishing = task.Output.PublishingArtifact;
        if (publishing == null)
        {
            return (task, true);
        }

        if (_staging == null || _stateWriter == null)
        {
            throw new InvalidOperationException("Task-private staging is required for publication recovery.");
        }

        var directory = _staging.GetDirectory(
            task.Id, task.Output.BasePath, task.Output.StagingToken);
        var stagedFile = Path.Combine(directory, publishing.FileName);
        var destination = Path.Combine(
            Path.GetDirectoryName(Path.GetFullPath(task.Output.BasePath))!,
            publishing.FileName);
        if (Path.Exists(destination))
        {
            if (!await MatchesFingerprintAsync(destination, publishing, cancellationToken).ConfigureAwait(true))
            {
                return (task, false);
            }

            // A previous retry may also have regenerated staging. The journal's
            // matching destination still owns the publication; retain staging until completion.
            var published = await _stateWriter.RecordPublishedArtifactAsync(
                task.Id, publishing, destination, cancellationToken).ConfigureAwait(true);
            return (published, true);
        }

        if (Path.Exists(stagedFile))
        {
            if (deferStagedVerification && task.Phase is DownloadPhase.Queued or DownloadPhase.Downloading or DownloadPhase.Pausing)
            {
                return (task, true);
            }

            if (!await MatchesFingerprintAsync(stagedFile, publishing, cancellationToken)
                .ConfigureAwait(true))
            {
                return (task, false);
            }

            if (task.Phase == DownloadPhase.Canceled)
            {
                var cleared = await _stateWriter.ClearPublishingArtifactAsync(
                    task.Id, cancellationToken).ConfigureAwait(true);
                return (cleared, false);
            }

            return (task, true);
        }

        var missing = await _stateWriter.ClearPublishingArtifactAsync(
            task.Id, cancellationToken).ConfigureAwait(true);
        return (missing, true);
    }

    private static async Task<DownloadPublishingArtifact> FingerprintDirectoryAsync(
        string directory, CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(directory);
        var pending = new Stack<string>();
        var files = new List<string>();
        pending.Push(root);
        while (pending.TryPop(out var current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException("A redirected package directory cannot be published.");
            }
            foreach (var entry in Directory.EnumerateFileSystemEntries(current))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new IOException("A redirected package file cannot be published.");
                }
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
                else files.Add(entry);
            }
        }
        if (files.Count == 0) throw new IOException("An empty package cannot be published.");

        var entries = new List<PackageFingerprintEntry>(files.Count);
        long total = 0;
        files.Sort(StringComparer.Ordinal);
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (length, digest) = await HashFileAsync(file, cancellationToken).ConfigureAwait(false);
            total = checked(total + length);
            entries.Add(new PackageFingerprintEntry(Path.GetRelativePath(root, file).Replace('\\', '/'), length, digest));
        }

        var content = JsonSerializer.SerializeToUtf8Bytes(entries);
        return new DownloadPublishingArtifact(DownloadArtifactIdentity.InteractivePackageKey, Path.GetFileName(root), total,
            Convert.ToHexString(SHA256.HashData(content)));
    }

    private sealed record PackageFingerprintEntry(string Path, long Length, string Sha256);

    private static async Task<DownloadPublishingArtifact> FingerprintAsync(
        string key,
        string path,
        CancellationToken cancellationToken)
    {
        if (key == DownloadArtifactIdentity.InteractivePackageKey)
        {
            return await FingerprintDirectoryAsync(path, cancellationToken).ConfigureAwait(false);
        }

        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException("A redirected file cannot be published.");
        }

        var (length, digest) = await HashFileAsync(path, cancellationToken).ConfigureAwait(false);
        return new DownloadPublishingArtifact(key, Path.GetFileName(path), length, digest);
    }

    private static async Task<(long Length, string Digest)> HashFileAsync(
        string path, CancellationToken cancellationToken)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var length = stream.Length;
        var digest = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return (length, Convert.ToHexString(digest));
    }

    private static async Task<bool> MatchesFingerprintAsync(
        string path,
        DownloadPublishingArtifact expected,
        CancellationToken cancellationToken)
    {
        var isPackage = expected.Key == DownloadArtifactIdentity.InteractivePackageKey;
        try
        {
            if (DownloadFileStamp.Read(path, isPackage) is not { } stamp || !isPackage && stamp.Length != expected.Length)
            {
                return false;
            }

            var actual = await FingerprintAsync(expected.Key, path, cancellationToken).ConfigureAwait(false);
            return actual == expected && DownloadFileStamp.Read(path, isPackage) == stamp;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public Task CleanupStagingAsync(DownloadTask completedTask)
    {
        ArgumentNullException.ThrowIfNull(completedTask);
        if (completedTask.Phase != DownloadPhase.Completed)
        {
            throw new InvalidOperationException("Staging cleanup requires a committed completed task.");
        }

        return CleanupRetiredStagingAsync(completedTask);
    }

    public async Task<DownloadTask> RestartFailedAsync(DownloadTask failedTask, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(failedTask);
        var writer = _stateWriter ?? throw new InvalidOperationException("A task state writer is required to restart a download.");
        var restarted = await writer.RetryAsync(failedTask.Id, cancellationToken).ConfigureAwait(false);
        await CleanupRetiredStagingAsync(failedTask).ConfigureAwait(false);
        return restarted;
    }

    private Task CleanupRetiredStagingAsync(DownloadTask previous) =>
        TryCompleteStagingCleanupAsync(new DownloadStagingCleanup(
            previous.Id, previous.Output.BasePath, previous.Output.StagingToken), CancellationToken.None);

    public async Task RecoverStagingCleanupAsync(CancellationToken cancellationToken)
    {
        if (_history == null)
        {
            return;
        }

        var pending = await _history.GetPendingStagingCleanupAsync(cancellationToken).ConfigureAwait(false);
        foreach (var cleanup in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await TryCompleteStagingCleanupAsync(cleanup, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task TryCompleteStagingCleanupAsync(
        DownloadStagingCleanup cleanup,
        CancellationToken cancellationToken)
    {
        try
        {
            if (_staging == null || !_staging.CleanupTask(
                    cleanup.TaskId, cleanup.OutputBasePath, cleanup.StagingToken))
            {
                _logger.LogWarningMessage("Retired download staging cleanup remains pending.");
                return;
            }

            if (_history == null)
            {
                _logger.LogWarningMessage("Staging cleanup acknowledgement is unavailable; receipt retained.");
                return;
            }

            var result = await _history.CompleteStagingCleanupAsync(cleanup, cancellationToken)
                .ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                _logger.LogWarningMessage("Staging cleanup acknowledgement failed; receipt retained.");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException or SqliteException)
        {
            _logger.LogWarningMessage("Retired download staging cleanup will be retried at startup.", exception);
        }
    }
}

internal readonly record struct DownloadFileDeletionResult(int AttemptedCount, int FailedCount)
{
    public bool Succeeded => FailedCount == 0;
}
