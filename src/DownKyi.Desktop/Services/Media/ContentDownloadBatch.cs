using System;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DownKyi.Application.Desktop;
using DownKyi.Platform;
using DownKyi.Services.Download;
using DownKyi.Utils;

namespace DownKyi.Services.Media;

internal sealed class ContentDownloadBatch : ObservableObject
{
    private readonly CancellationTokenSource _cancellation;
    private readonly SemaphoreSlim _preparationGate;
    private readonly IUiDispatcher _dispatcher;
    private readonly Action<ContentDownloadBatch> _dismiss;
    private readonly Action<ContentDownloadBatch>? _onUserCancel;
    private readonly Action? _openConfirmation;
    private readonly TaskCompletionSource _suspended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource<AppDialogResult?>? _resume;
    private AppDialog? _waitingDialog;
    private AppDialogRequest? _waitingRequest;
    private string _status;
    private bool _isWaiting;
    private bool _isFinished;
    private bool _started;
    private bool _hasPreparationSlot;
    private bool _hasProgress;
    private int _processedCount;
    private int _totalCount;
    private object? _confirmationContent;
    private bool _isConfirmationSelected;

    public ContentDownloadBatch(
        string title,
        IUiDispatcher dispatcher,
        Action<ContentDownloadBatch> dismiss,
        CancellationTokenSource cancellation,
        SemaphoreSlim preparationGate,
        Action<ContentDownloadBatch>? onUserCancel = null,
        Action? openConfirmation = null)
    {
        Title = title;
        _dispatcher = dispatcher;
        _dismiss = dismiss;
        _cancellation = cancellation;
        _preparationGate = preparationGate;
        _onUserCancel = onUserCancel;
        _openConfirmation = openConfirmation;
        _status = DictionaryResource.GetString("DownloadPreparationQueued", "Queued");
        CancelCommand = new RelayCommand(Cancel, () => !IsFinished);
        ResolveCommand = new RelayCommand(Resume, () => IsWaiting);
        DismissCommand = new RelayCommand(() => _dismiss(this), () => IsFinished);
    }

    public string Title { get; }
    public string DiagnosticId { get; } = Guid.NewGuid().ToString("N");
    public bool UserCancellationRequested { get; private set; }
    public IRelayCommand CancelCommand { get; }
    public IRelayCommand ResolveCommand { get; }
    public IRelayCommand DismissCommand { get; }
    public CancellationToken CancellationToken => _cancellation.Token;
    public Task Suspended => _suspended.Task;
    public AppDialog? WaitingDialog
    {
        get => _waitingDialog;
        private set
        {
            if (SetProperty(ref _waitingDialog, value)) OnPropertyChanged(nameof(CanAcceptContentPlan));
        }
    }

    public AppDialogRequest? WaitingRequest => _waitingRequest;
    public bool CanAcceptContentPlan => WaitingDialog == AppDialog.DownloadContentConflict;
    public object? ConfirmationContent { get => _confirmationContent; private set => SetProperty(ref _confirmationContent, value); }
    public bool IsConfirmationSelected { get => _isConfirmationSelected; set => SetProperty(ref _isConfirmationSelected, value); }

    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public bool HasProgress { get => _hasProgress; private set => SetProperty(ref _hasProgress, value); }
    public int ProcessedCount { get => _processedCount; private set => SetProperty(ref _processedCount, value); }
    public int TotalCount { get => _totalCount; private set => SetProperty(ref _totalCount, value); }

    public bool IsWaiting
    {
        get => _isWaiting;
        private set
        {
            if (SetProperty(ref _isWaiting, value)) ResolveCommand.NotifyCanExecuteChanged();
        }
    }

    public bool IsFinished
    {
        get => _isFinished;
        private set
        {
            if (SetProperty(ref _isFinished, value))
            {
                CancelCommand.NotifyCanExecuteChanged();
                DismissCommand.NotifyCanExecuteChanged();
            }
        }
    }

    internal Task StartAsync(string status) => _dispatcher.InvokeAsync(() =>
    {
        if (IsFinished) return;
        _started = true;
        Status = status;
    });

    internal void ReportProgress(ContentDownloadBatchProgress progress)
    {
        if (!IsFinished && !IsWaiting)
        {
            ProcessedCount = progress.ProcessedCount;
            TotalCount = Math.Max(1, progress.TotalCount);
            HasProgress = true;
            Status = DictionaryResource.Format(
                "DownloadPreparationProgress", "Preparing {0} / {1}",
                progress.ProcessedCount, progress.TotalCount);
        }
    }

    internal Task FinishAsync(string status, bool keepForReview = false) => _dispatcher.InvokeAsync(() =>
    {
        Status = status;
        HasProgress = false;
        ClearWaiting();
        IsFinished = true;
        if (!keepForReview) _dismiss(this);
    });

    internal async Task<AppDialogResult> WaitForUserAsync(AppDialogRequest request,
        Func<CancellationToken, Task<AppDialogResult>> showDialog, CancellationToken cancellationToken,
        IInlineDialogContentFactory? contentFactory = null)
    {
        var resume = new TaskCompletionSource<AppDialogResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        IInlineDialogContent? presentation = null;
        void OnCloseRequested(object? sender, AppDialogResult result) => TryResolve(request, result);
        try
        {
            await _dispatcher.InvokeAsync(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                _resume = resume;
                _waitingRequest = request;
                IsConfirmationSelected = false;
                WaitingDialog = request.Dialog;
                if (contentFactory != null)
                {
                    presentation = contentFactory.CreateInline(request.Dialog);
                    presentation.CloseRequested += OnCloseRequested;
                    presentation.Open(request);
                    ConfirmationContent = presentation.Content;
                }

                HasProgress = false;
                IsWaiting = true;
                Status = request.Dialog switch
                {
                    AppDialog.DownloadDuplicateBatch => DictionaryResource.GetString("DownloadDuplicateBatchTitle", "Repeat downloads"),
                    AppDialog.DownloadUnavailableBatch => DictionaryResource.GetString("DownloadUnavailableBatchTitle", "Some videos could not be prepared"),
                    AppDialog.DownloadContentConflict => DictionaryResource.GetString("DownloadContentConflictTitle", "Download selection requires confirmation"),
                    _ => DictionaryResource.GetString("DownloadPreparationWaiting", "Needs attention")
                };
            }).ConfigureAwait(false);
            ExitPreparation();
            _suspended.TrySetResult();
            var result = await resume.Task.WaitAsync(cancellationToken).ConfigureAwait(false)
                ?? await showDialog(cancellationToken).ConfigureAwait(false);
            await EnterPreparationAsync(cancellationToken).ConfigureAwait(false);
            return result;
        }
        finally
        {
            Task? closeTask = null;
            await _dispatcher.InvokeAsync(() =>
            {
                if (presentation != null)
                {
                    presentation.CloseRequested -= OnCloseRequested;
                    closeTask = presentation.DisposeAsync().AsTask();
                }

                if (ReferenceEquals(_waitingRequest, request)) ClearWaiting();
            }).ConfigureAwait(false);
            if (closeTask != null) await closeTask.ConfigureAwait(false);
        }
    }

    internal async Task EnterPreparationAsync(CancellationToken cancellationToken)
    {
        await _preparationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        _hasPreparationSlot = true;
    }

    internal void ExitPreparation()
    {
        if (!_hasPreparationSlot) return;
        _hasPreparationSlot = false;
        _preparationGate.Release();
    }

    private void Resume()
    {
        if (ConfirmationContent != null)
        {
            _openConfirmation?.Invoke();
            return;
        }

        if (_waitingRequest is { } request) TryResolve(request, null);
    }

    private void Cancel()
    {
        UserCancellationRequested = true;
        _onUserCancel?.Invoke(this);
        _cancellation.Cancel();
        if (!_started)
        {
            Status = DictionaryResource.GetString("TipAddDownloadingCanceled", "Canceled");
            IsFinished = true;
            _dismiss(this);
        }
    }

    internal void ApplyToWaiting(AppDialog dialog, AppDialogRequest? expectedRequest = null)
    {
        if (!IsWaiting || WaitingDialog != dialog || _resume == null) return;
        if (expectedRequest != null && !ReferenceEquals(_waitingRequest, expectedRequest)) return;
        var parameters = dialog switch
        {
            AppDialog.DownloadContentConflict => DownloadContentConflictDialogContract.Encode(
                new DownloadContentConflictDecision(DownloadContentConflictAction.UseAvailableContent,
                    _waitingRequest?.Parameters?.TryGetValue(DownloadContentConflictDialogContract.PromptParameter, out var prompt) == true
                    && prompt is DownloadContentConflictPrompt { Mode: DownloadContentConflictPromptMode.QualitySubstitutionBatch })),
            AppDialog.DownloadDuplicateBatch => DownloadDuplicateBatchDialogContract.Encode(DownloadDuplicateBatchAction.SkipCompleted),
            AppDialog.DownloadUnavailableBatch => DownloadUnavailableBatchDialogContract.Encode(DownloadUnavailableBatchAction.SkipUnavailable),
            _ => null
        };
        if (parameters == null) return;
        if (_waitingRequest is { } request)
            TryResolve(request, new AppDialogResult(AppDialogOutcome.Accepted, parameters));
    }

    private void TryResolve(AppDialogRequest request, AppDialogResult? result)
    {
        if (!IsWaiting || _resume == null || _cancellation.IsCancellationRequested
            || !ReferenceEquals(_waitingRequest, request)) return;
        var resume = _resume;
        ClearWaiting();
        Status = DictionaryResource.GetString("PreparingDownloads", "Preparing downloads");
        resume.TrySetResult(result);
    }

    private void ClearWaiting()
    {
        _resume = null;
        IsConfirmationSelected = false;
        ConfirmationContent = null;
        WaitingDialog = null;
        _waitingRequest = null;
        IsWaiting = false;
    }

    internal void Release() => _cancellation.Dispose();
}
