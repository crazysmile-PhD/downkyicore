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
    private readonly IUserNotificationService _notifications;
    private readonly Action<ContentDownloadBatch> _dismiss;
    private readonly Action<ContentDownloadBatch>? _onUserCancel;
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

    public ContentDownloadBatch(
        string title,
        IUiDispatcher dispatcher,
        IUserNotificationService notifications,
        Action<ContentDownloadBatch> dismiss,
        CancellationTokenSource cancellation,
        SemaphoreSlim preparationGate,
        Action<ContentDownloadBatch>? onUserCancel = null)
    {
        Title = title;
        _dispatcher = dispatcher;
        _notifications = notifications;
        _dismiss = dismiss;
        _cancellation = cancellation;
        _preparationGate = preparationGate;
        _onUserCancel = onUserCancel;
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
    public AppDialog? WaitingDialog { get => _waitingDialog; private set => SetProperty(ref _waitingDialog, value); }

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
        IsWaiting = false;
        WaitingDialog = null;
        _waitingRequest = null;
        IsFinished = true;
        if (!keepForReview) _dismiss(this);
    });

    internal async Task<AppDialogResult> WaitForUserAsync(AppDialogRequest request,
        Func<CancellationToken, Task<AppDialogResult>> showDialog, CancellationToken cancellationToken)
    {
        var resume = new TaskCompletionSource<AppDialogResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await _dispatcher.InvokeAsync(() =>
        {
            _resume = resume;
            _waitingRequest = request;
            WaitingDialog = request.Dialog;
            HasProgress = false;
            IsWaiting = true;
            Status = request.Dialog switch
            {
                AppDialog.DownloadDuplicateBatch => DictionaryResource.GetString("DownloadDuplicateBatchTitle", "Repeat downloads"),
                AppDialog.DownloadUnavailableBatch => DictionaryResource.GetString("DownloadUnavailableBatchTitle", "Some videos could not be prepared"),
                AppDialog.DownloadContentConflict => DictionaryResource.GetString("DownloadContentConflictTitle", "Download selection requires confirmation"),
                _ => DictionaryResource.GetString("DownloadPreparationWaiting", "Needs attention")
            };
            _notifications.Show(DictionaryResource.GetString(
                "DownloadPreparationNeedsAttention", "A download batch needs attention in Download Manager."));
        }).ConfigureAwait(false);
        ExitPreparation();
        _suspended.TrySetResult();
        var result = await resume.Task.WaitAsync(cancellationToken).ConfigureAwait(false)
            ?? await showDialog(cancellationToken).ConfigureAwait(false);
        await EnterPreparationAsync(cancellationToken).ConfigureAwait(false);
        return result;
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
        IsWaiting = false;
        WaitingDialog = null;
        _waitingRequest = null;
        Status = DictionaryResource.GetString("PreparingDownloads", "Preparing downloads");
        _resume?.TrySetResult(null);
        _resume = null;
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

    internal void ApplyToWaiting(AppDialog dialog)
    {
        if (!IsWaiting || WaitingDialog != dialog || _resume == null) return;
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
        var resume = _resume;
        _resume = null;
        IsWaiting = false;
        WaitingDialog = null;
        _waitingRequest = null;
        Status = DictionaryResource.GetString("PreparingDownloads", "Preparing downloads");
        resume.TrySetResult(new AppDialogResult(AppDialogOutcome.Accepted, parameters));
    }

    internal void Release() => _cancellation.Dispose();
}
