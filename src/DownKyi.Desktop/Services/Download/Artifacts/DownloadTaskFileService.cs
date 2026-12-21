using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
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
    internal const string InteractivePackageKey = "interactive-package";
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
        string key,
        string stagedFile,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(stagedFile);
        if (_staging == null || _stateWriter == null || context.StagingDirectory == null)
        {
            throw new InvalidOperationException("Task-private staging is required for publication.");
        }

        if (!context.ArtifactsValidated)
        {
            return OperationResult.Failure(new OperationError(
                "download.publish.unvalidated",
                "Only validated download artifacts may be published.",
                OperationErrorKind.Validation));
        }

        var fullSource = Path.GetFullPath(stagedFile);
        var stagingPath = Path.GetFullPath(context.StagingDirectory);
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(Path.GetDirectoryName(fullSource), stagingPath, comparison))
        {
            throw new InvalidOperationException("Only a task-private staged file may be published.");
        }

        var integrity = DownloadFileIntegrity.Check(fullSource);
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
        var publishing = await FingerprintAsync(key, fullSource, cancellationToken).ConfigureAwait(true);
        await _stateWriter.BeginPublishingArtifactAsync(
            context.TaskId, publishing, cancellationToken).ConfigureAwait(true);
        context.EnsureActive(cancellationToken);
        try
        {
            File.Move(fullSource, destination, overwrite: false);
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
        context.PublishedArtifacts[key] = destination;
        return OperationResult.Success();
    }

    public async Task<(DownloadTask Task, bool CanRun)> ReconcilePublishingAsync(
        DownloadTask task,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(task);
        var publishing = task.Output.PublishingArtifact;
        if (publishing == null)
        {
            return (task, true);
        }

        if (_staging == null || _stateWriter == null)
        {
            throw new InvalidOperationException("Task-private staging is required for publication recovery.");
        }

        if (publishing.Key == InteractivePackageKey)
        {
            return await ReconcileInteractivePackageAsync(task, publishing, cancellationToken)
                .ConfigureAwait(true);
        }

        var directory = _staging.GetDirectory(
            task.Id, task.Output.BasePath, task.Output.StagingToken);
        var stagedFile = Path.Combine(directory, publishing.FileName);
        var destination = Path.Combine(
            Path.GetDirectoryName(Path.GetFullPath(task.Output.BasePath))!,
            publishing.FileName);
        var stagedExists = File.Exists(stagedFile);
        var destinationExists = File.Exists(destination);
        if (destinationExists)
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

        if (stagedExists)
        {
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

    public async Task<OperationResult> PublishInteractivePackageAsync(
        DownloadExecutionContext context,
        string stagedDirectory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(stagedDirectory);
        if (_staging == null || _stateWriter == null || context.StagingDirectory == null)
        {
            throw new InvalidOperationException("Task-private staging is required for publication.");
        }
        if (!context.ArtifactsValidated)
        {
            return OperationResult.Failure(new OperationError("download.publish.unvalidated",
                "Only validated download artifacts may be published.", OperationErrorKind.Validation));
        }

        var source = Path.GetFullPath(stagedDirectory);
        var staging = Path.GetFullPath(context.StagingDirectory);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(Path.GetDirectoryName(source), staging, comparison))
        {
            throw new InvalidOperationException("Only a task-private staged directory may be published.");
        }

        var fingerprint = await FingerprintDirectoryAsync(source, cancellationToken).ConfigureAwait(false);
        await _stateWriter.UpdateOutputFileSizeAsync(
            context.TaskId, DownKyi.Core.Utils.Format.FormatFileSize(fingerprint.Length), cancellationToken)
            .ConfigureAwait(true);
        var outputRoot = Path.GetDirectoryName(Path.GetFullPath(context.Input.OutputBasePath))!;
        var destination = Path.Combine(outputRoot, fingerprint.FileName);
        context.EnsureActive(cancellationToken);
        await _stateWriter.BeginPublishingArtifactAsync(context.TaskId, fingerprint, cancellationToken)
            .ConfigureAwait(true);
        context.EnsureActive(cancellationToken);
        try
        {
            Directory.Move(source, destination);
        }
        catch (IOException)
        {
            _logger.LogWarningMessage("Staged interactive package could not be published.");
            return OperationResult.Failure(new OperationError("download.publish.collision",
                "The destination already exists or could not be published.", OperationErrorKind.Conflict));
        }

        await _stateWriter.RecordPublishedArtifactAsync(context.TaskId, fingerprint, destination, CancellationToken.None)
            .ConfigureAwait(true);
        context.PublishedArtifacts[InteractivePackageKey] = destination;
        return OperationResult.Success();
    }

    private async Task<(DownloadTask Task, bool CanRun)> ReconcileInteractivePackageAsync(
        DownloadTask task,
        DownloadPublishingArtifact publishing,
        CancellationToken cancellationToken)
    {
        var directory = _staging!.GetDirectory(task.Id, task.Output.BasePath, task.Output.StagingToken);
        var staged = Path.Combine(directory, publishing.FileName);
        var destination = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(task.Output.BasePath))!, publishing.FileName);
        if (Directory.Exists(destination))
        {
            if (!await MatchesDirectoryFingerprintAsync(destination, publishing, cancellationToken).ConfigureAwait(false))
            {
                return (task, false);
            }
            var published = await _stateWriter!.RecordPublishedArtifactAsync(
                task.Id, publishing, destination, cancellationToken).ConfigureAwait(true);
            return (published, true);
        }
        if (Directory.Exists(staged))
        {
            if (!await MatchesDirectoryFingerprintAsync(staged, publishing, cancellationToken).ConfigureAwait(false))
            {
                return (task, false);
            }
            if (task.Phase == DownloadPhase.Canceled)
            {
                var cleared = await _stateWriter!.ClearPublishingArtifactAsync(task.Id, cancellationToken)
                    .ConfigureAwait(true);
                return (cleared, false);
            }
            return (task, true);
        }
        var missing = await _stateWriter!.ClearPublishingArtifactAsync(task.Id, cancellationToken).ConfigureAwait(true);
        return (missing, true);
    }

    internal static async Task<DownloadPublishingArtifact> FingerprintDirectoryAsync(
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
        foreach (var file in files.OrderBy(path => Path.GetRelativePath(root, path), StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read,
                1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var length = stream.Length;
            var digest = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
            total = checked(total + length);
            entries.Add(new PackageFingerprintEntry(Path.GetRelativePath(root, file).Replace('\\', '/'),
                length, Convert.ToHexString(digest)));
        }
        var content = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entries));
        return new DownloadPublishingArtifact(InteractivePackageKey, Path.GetFileName(root), total,
            Convert.ToHexString(SHA256.HashData(content)));
    }

    private static async Task<bool> MatchesDirectoryFingerprintAsync(
        string directory, DownloadPublishingArtifact expected, CancellationToken cancellationToken)
    {
        var actual = await FingerprintDirectoryAsync(directory, cancellationToken).ConfigureAwait(false);
        return actual.Length == expected.Length && actual.Sha256 == expected.Sha256;
    }

    private sealed record PackageFingerprintEntry(string Path, long Length, string Sha256);

    private static async Task<DownloadPublishingArtifact> FingerprintAsync(
        string key,
        string path,
        CancellationToken cancellationToken)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException("A redirected file cannot be published.");
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var length = stream.Length;
        var digest = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return new DownloadPublishingArtifact(key, Path.GetFileName(path), length,
            Convert.ToHexString(digest));
    }

    private static async Task<bool> MatchesFingerprintAsync(
        string path,
        DownloadPublishingArtifact expected,
        CancellationToken cancellationToken)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            return false;
        }

        var actual = await FingerprintAsync(expected.Key, path, cancellationToken)
            .ConfigureAwait(false);
        return actual.Length == expected.Length && actual.Sha256 == expected.Sha256;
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
