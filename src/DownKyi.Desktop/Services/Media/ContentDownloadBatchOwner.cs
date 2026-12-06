using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using DownKyi.Application.Desktop;
using DownKyi.Application.Diagnostics;
using DownKyi.Application.Lifetime;
using DownKyi.Platform;
using DownKyi.Services.Download;
using DownKyi.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DownKyi.Services.Media;

internal sealed class ContentDownloadBatchOwner : IContentDownloadCoordinator, IDownloadBatchSubmitter, IHostedService, IDisposable
{
    private readonly IContentDownloadBatchProcessor _coordinator;
    private readonly ApplicationCancellation _applicationCancellation;
    private readonly IUiDispatcher _dispatcher;
    private readonly IUserNotificationService _notifications;
    private readonly ContentDownloadBatchDialogScope _dialogScope;
    private readonly ILogger<ContentDownloadBatchOwner> _logger;
    private readonly Channel<BatchRequest> _requests = Channel.CreateUnbounded<BatchRequest>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly List<Task> _running = [];
    private readonly SemaphoreSlim _preparationGate = new(1, 1);
    private readonly object _lifetimeLock = new();
    private CancellationTokenRegistration _shutdownRegistration;
    private Task? _workerTask;
    private int _started;
    private bool _disposed;
    private bool _stopping;

    public ContentDownloadBatchOwner(
        ContentDownloadCoordinator coordinator,
        ApplicationCancellation applicationCancellation,
        IUiDispatcher dispatcher,
        IUserNotificationService notifications,
        ContentDownloadBatchDialogScope dialogScope,
        ILogger<ContentDownloadBatchOwner> logger)
        : this((IContentDownloadBatchProcessor)coordinator, applicationCancellation, dispatcher, notifications, dialogScope, logger)
    {
    }

    internal ContentDownloadBatchOwner(
        IContentDownloadBatchProcessor coordinator,
        ApplicationCancellation applicationCancellation,
        IUiDispatcher dispatcher,
        IUserNotificationService notifications,
        ContentDownloadBatchDialogScope dialogScope,
        ILogger<ContentDownloadBatchOwner> logger)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _applicationCancellation = applicationCancellation ?? throw new ArgumentNullException(nameof(applicationCancellation));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
        _dialogScope = dialogScope ?? throw new ArgumentNullException(nameof(dialogScope));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        UseAvailableCommand = new RelayCommand(
            () => ApplyToWaiting(AppDialog.DownloadContentConflict),
            () => HasWaiting(AppDialog.DownloadContentConflict));
        SkipDuplicatesCommand = new RelayCommand(
            () => ApplyToWaiting(AppDialog.DownloadDuplicateBatch),
            () => HasWaiting(AppDialog.DownloadDuplicateBatch));
        SkipUnavailableCommand = new RelayCommand(
            () => ApplyToWaiting(AppDialog.DownloadUnavailableBatch),
            () => HasWaiting(AppDialog.DownloadUnavailableBatch));
        ClearFailuresCommand = new RelayCommand(ClearFailures, () => Batches.Any(batch => batch.IsFinished));
        Batches.CollectionChanged += OnBatchesChanged;
    }

    public ObservableCollection<ContentDownloadBatch> Batches { get; } = [];
    public IRelayCommand UseAvailableCommand { get; }
    public IRelayCommand SkipDuplicatesCommand { get; }
    public IRelayCommand SkipUnavailableCommand { get; }
    public IRelayCommand ClearFailuresCommand { get; }

    private bool HasWaiting(AppDialog dialog) => Batches.Any(batch => batch.IsWaiting && batch.WaitingDialog == dialog);

    private void ApplyToWaiting(AppDialog dialog)
    {
        foreach (var batch in Batches.ToArray()) batch.ApplyToWaiting(dialog);
    }

    private void ClearFailures()
    {
        foreach (var batch in Batches.Where(batch => batch.IsFinished).ToArray()) Batches.Remove(batch);
    }

    private void OnBatchesChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (args.OldItems != null)
            foreach (ContentDownloadBatch batch in args.OldItems) batch.PropertyChanged -= OnBatchChanged;
        if (args.NewItems != null)
            foreach (ContentDownloadBatch batch in args.NewItems) batch.PropertyChanged += OnBatchChanged;
        RefreshCommands();
    }

    private void OnBatchChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ContentDownloadBatch.IsWaiting) or nameof(ContentDownloadBatch.WaitingDialog)
            or nameof(ContentDownloadBatch.IsFinished)) RefreshCommands();
    }

    private void RefreshCommands()
    {
        UseAvailableCommand.NotifyCanExecuteChanged();
        SkipDuplicatesCommand.NotifyCanExecuteChanged();
        SkipUnavailableCommand.NotifyCanExecuteChanged();
        ClearFailuresCommand.NotifyCanExecuteChanged();
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_lifetimeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_stopping) throw new InvalidOperationException("Content download batch owner is stopping.");
            if (Interlocked.CompareExchange(ref _started, 1, 0) == 0)
            {
                _shutdownRegistration = _applicationCancellation.ShutdownToken.Register(
                    static state => ((ChannelWriter<BatchRequest>)state!).TryComplete(), _requests.Writer);
                _workerTask = ProcessQueueAsync();
            }
        }

        return Task.CompletedTask;
    }

    public async Task<ContentDownloadBatchResult?> AddAsync(
        IReadOnlyList<ContentDownloadItem> items,
        bool onlySelected,
        CancellationToken cancellationToken,
        IProgress<ContentDownloadBatchProgress>? progress = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(items);
        cancellationToken.ThrowIfCancellationRequested();
        _applicationCancellation.ShutdownToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _started) == 0)
        {
            throw new InvalidOperationException("Content download batch owner has not started.");
        }

        var selected = (onlySelected ? items.Where(item => item.IsSelected) : items).ToArray();
        if (selected.Length == 0)
        {
            return new ContentDownloadBatchResult(0, 0);
        }

        var request = await _coordinator.SelectBatchAsync(selected, cancellationToken).ConfigureAwait(true);
        if (request == null)
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var displayName = selected[0].DisplayName;
        var title = string.IsNullOrWhiteSpace(displayName)
            ? selected[0].Input.CanonicalUri.ToString()
            : displayName;
        await SubmitAsync(title,
            (batchProgress, token) => _coordinator.ExecuteBatchAsync(request, batchProgress, token),
            cancellationToken).ConfigureAwait(false);
        return new ContentDownloadBatchResult(0, 0, Submitted: true);
    }

    public async Task SubmitAsync(
        string title,
        Func<IProgress<ContentDownloadBatchProgress>, CancellationToken, Task<ContentDownloadBatchResult?>> execute,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(execute);
        cancellationToken.ThrowIfCancellationRequested();
        _applicationCancellation.ShutdownToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _started) == 0)
        {
            throw new InvalidOperationException("Content download batch owner has not started.");
        }

        var batch = CreateBatch(title);
        var visible = false;
        try
        {
            IProgress<ContentDownloadBatchProgress>? batchProgress = null;
            await _dispatcher.InvokeAsync(() =>
            {
                Batches.Add(batch);
                visible = true;
                batchProgress = new Progress<ContentDownloadBatchProgress>(batch.ReportProgress);
            }).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!_requests.Writer.TryWrite(new BatchRequest(execute, batch, batchProgress!)))
            {
                _applicationCancellation.ShutdownToken.ThrowIfCancellationRequested();
                throw new InvalidOperationException("Content download batch owner is no longer accepting work.");
            }
            _logger.LogInformationMessage($"event=download.prepare.submitted; batch={batch.DiagnosticId}");
        }
        catch
        {
            if (visible)
            {
                await _dispatcher.InvokeAsync(() => Batches.Remove(batch)).ConfigureAwait(false);
            }

            batch.Release();
            throw;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Task? workerTask;
        lock (_lifetimeLock)
        {
            _stopping = true;
            workerTask = _workerTask;
        }

        await _applicationCancellation.RequestShutdownAsync().ConfigureAwait(false);
        _requests.Writer.TryComplete();
        if (workerTask != null)
        {
            await workerTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        lock (_lifetimeLock)
        {
            if (_disposed) return;
            _disposed = true;
            _requests.Writer.TryComplete();
            _shutdownRegistration.Dispose();
            if (_started == 0) _preparationGate.Dispose();
        }
    }

    private async Task ProcessQueueAsync()
    {
        try
        {
            await foreach (var request in _requests.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                _running.RemoveAll(static task => task.IsCompletedSuccessfully);
                var operation = RunBatchAsync(request);
                _running.Add(operation);
                var next = await Task.WhenAny(operation, request.Batch.Suspended).ConfigureAwait(false);
                if (next == operation)
                {
                    await operation.ConfigureAwait(false);
                }
            }
        }
        finally
        {
            try
            {
                await Task.WhenAll(_running).ConfigureAwait(false);
            }
            finally
            {
                _preparationGate.Dispose();
            }
        }
    }

    private ContentDownloadBatch CreateBatch(string title) =>
        new(title, _dispatcher, _notifications, batch => Batches.Remove(batch),
            _applicationCancellation.CreateOperationScope(),
            _preparationGate,
            batch => _logger.LogInformationMessage($"event=download.prepare.cancel_requested; batch={batch.DiagnosticId}; reason=user"));

    private async Task RunBatchAsync(BatchRequest request)
    {
        var batch = request.Batch;
        using var operationScope = _logger.BeginOperationScope(batch.DiagnosticId);
        try
        {
            await batch.EnterPreparationAsync(batch.CancellationToken).ConfigureAwait(false);
            batch.CancellationToken.ThrowIfCancellationRequested();
            await batch.StartAsync(DictionaryResource.GetString("PreparingDownloads", "Preparing downloads"))
                .ConfigureAwait(false);
            batch.CancellationToken.ThrowIfCancellationRequested();
            using var scope = _dialogScope.Enter(batch);
            var result = await request.Execute(request.Progress, batch.CancellationToken).ConfigureAwait(false);
            if (result == null)
                _logger.LogInformationMessage($"event=download.prepare.canceled; batch={batch.DiagnosticId}; reason=decision");
            else if (result.Value.FailedCount > 0 || result.Value.NeedsAttention)
                _logger.LogWarningMessage($"event=download.prepare.completed_with_failures; batch={batch.DiagnosticId}; failed={result.Value.FailedCount}");
            var status = result is { } value
                ? ContentDownloadNotificationFormatter.Format(value)
                : DictionaryResource.GetString("TipAddDownloadingCanceled", "Canceled");
            await batch.FinishAsync(status, result is { } completed && (completed.FailedCount > 0 || completed.NeedsAttention))
                .ConfigureAwait(false);
        }
        catch (DownloadAddCanceledException exception) when (batch.CancellationToken.IsCancellationRequested)
        {
            LogCanceled(batch, exception.PartialResult.AddedCount, exception.PartialResult.FailedCount);
            await batch.FinishAsync(DownloadAddNotificationFormatter.Create(exception.PartialResult).Message,
                    exception.PartialResult.FailedCount > 0)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (batch.CancellationToken.IsCancellationRequested)
        {
            LogCanceled(batch, 0, 0);
            await batch.FinishAsync(DictionaryResource.GetString("TipAddDownloadingCanceled", "Canceled"))
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException
                                          and not StackOverflowException
                                          and not AccessViolationException)
        {
            var classified = ContentDownloadPreparationFailureClassifier.TryClassify(
                exception, batch.CancellationToken, out var failure);
            var reason = classified ? failure.Reason : DownloadUnavailableReason.Unknown;
            var detail = reason == DownloadUnavailableReason.Unknown
                ? DictionaryResource.GetString("TipAddDownloadingFailed", "Preparation failed")
                : DictionaryResource.GetString($"DownloadUnavailableReason{reason}", "Preparation failed");
            if (failure.ApiCode is { } code)
            {
                detail += " " + DictionaryResource.Format("DownloadUnavailableApiCode", "Bilibili error code: {0}", code);
            }
            _logger.LogWarningMessage($"event=download.prepare.failed; batch={batch.DiagnosticId}; type={exception.GetType().Name}; reason={reason}; apiCode={failure.ApiCode}", exception);
            await batch.FinishAsync(detail, keepForReview: true).ConfigureAwait(false);
            await _dispatcher.InvokeAsync(() => _notifications.Show(detail)).ConfigureAwait(false);
        }
        finally
        {
            batch.ExitPreparation();
            batch.Release();
        }
    }

    private void LogCanceled(ContentDownloadBatch batch, int added, int failed)
    {
        var reason = batch.UserCancellationRequested ? "user"
            : _applicationCancellation.ShutdownToken.IsCancellationRequested ? "shutdown" : "token";
        _logger.LogInformationMessage($"event=download.prepare.canceled; batch={batch.DiagnosticId}; reason={reason}; added={added}; failed={failed}");
    }

    private sealed record BatchRequest(
        Func<IProgress<ContentDownloadBatchProgress>, CancellationToken, Task<ContentDownloadBatchResult?>> Execute,
        ContentDownloadBatch Batch,
        IProgress<ContentDownloadBatchProgress> Progress);
}
