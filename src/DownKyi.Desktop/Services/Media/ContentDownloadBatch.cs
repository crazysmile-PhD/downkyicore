using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DownKyi.Application.Desktop;
using DownKyi.Core.BiliApi.BiliUtils;
using DownKyi.Platform;
using DownKyi.Presentation;
using DownKyi.Services.Download;
using DownKyi.Utils;

namespace DownKyi.Services.Media;

internal sealed record DownloadPreparationVideoOption(VideoQuality Video, string Name);

internal sealed record DownloadPreparationQualityLabels(
    string EmbeddedAudio, string EmbeddedAudioLabel, string SeparateAudioLabel,
    string Audio, string Video, string Separator, string MissingContent)
{
    public static DownloadPreparationQualityLabels Create() => new(
        DictionaryResource.GetString("DownloadEmbeddedAudio"),
        DictionaryResource.GetString("DownloadQualityEmbeddedAudio"),
        DictionaryResource.GetString("DownloadQualitySeparateAudio"),
        DictionaryResource.GetString("DownloadAudio"),
        DictionaryResource.GetString("DownloadVideo"),
        DictionaryResource.GetString("QualitySubstitutionSeparator"),
        DictionaryResource.GetString("DownloadPreparationMissingContent"));
}

internal sealed class ContentDownloadQualityItem : ObservableObject
{
    private readonly DownloadContentConflictPromptItem _item;
    private readonly DownloadPreparationQualityLabels _labels;
    private DownloadPreparationVideoOption? _selectedVideo;
    private Quality? _selectedAudio;

    public ContentDownloadQualityItem(int itemIndex, DownloadContentConflictPromptItem item, DownloadPreparationQualityLabels labels)
    {
        ItemIndex = itemIndex;
        _item = item;
        _labels = labels;
        var videos = item.VideoOptions ?? [];
        var duplicateNames = videos.GroupBy(option => option.QualityFormat, StringComparer.Ordinal)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        VideoOptions = videos.Select(video => new DownloadPreparationVideoOption(video,
            duplicateNames.Contains(video.QualityFormat)
                ? $"{video.QualityFormat} ({(video.IsDurl ? labels.EmbeddedAudioLabel : labels.SeparateAudioLabel)})"
                : video.QualityFormat)).ToArray();
        AudioOptions = item.AudioOptions ?? [];
        _selectedVideo = VideoOptions.FirstOrDefault(option => SameVideo(option.Video, item.SelectedVideo));
        _selectedAudio = AudioOptions.FirstOrDefault(option => option.Id == item.SelectedAudioId);
    }

    public int ItemIndex { get; }
    public string PageName => _item.PageName;
    public IReadOnlyList<DownloadPreparationVideoOption> VideoOptions { get; }
    public IReadOnlyList<Quality> AudioOptions { get; }
    public bool HasVideoOptions => _item.Conflict.AvailableContent.Video && VideoOptions.Count > 0;
    public bool UsesEmbeddedAudio => _item.Conflict.AvailableContent.Video && _item.Conflict.AvailableContent.Audio && SelectedVideo?.Video.IsDurl == true;
    public bool HasAudioOptions => _item.Conflict.AvailableContent.Audio && AudioOptions.Count > 0 && !UsesEmbeddedAudio;
    public string MissingContent
    {
        get
        {
            var requested = _item.Conflict.RequestedContent;
            var available = _item.Conflict.AvailableContent;
            var missing = string.Join(_labels.Separator, new[]
            {
                requested.Audio && !available.Audio ? _labels.Audio : null,
                requested.Video && !available.Video ? _labels.Video : null
            }.Where(value => value != null));
            return missing.Length == 0 ? string.Empty : _labels.MissingContent
                .Replace("{0}", missing, StringComparison.Ordinal);
        }
    }
    public DownloadPreparationVideoOption? SelectedVideo
    {
        get => _selectedVideo;
        set
        {
            if (!SetProperty(ref _selectedVideo, value)) return;
            OnPropertyChanged(nameof(UsesEmbeddedAudio));
            OnPropertyChanged(nameof(HasAudioOptions));
            OnPropertyChanged(nameof(Summary));
        }
    }

    public Quality? SelectedAudio
    {
        get => _selectedAudio;
        set
        {
            if (SetProperty(ref _selectedAudio, value)) OnPropertyChanged(nameof(Summary));
        }
    }

    public string Summary => string.Join(" · ", new[]
    {
        _item.Conflict.AvailableContent.Video ? SelectedVideo?.Name : null,
        UsesEmbeddedAudio ? _labels.EmbeddedAudio :
            _item.Conflict.AvailableContent.Audio ? SelectedAudio?.Name : null
    }.Where(value => !string.IsNullOrWhiteSpace(value)));

    public DownloadQualityChoice ToChoice() => new(
        ItemIndex, SelectedVideo?.Video, SelectedAudio?.Id,
        !SameVideo(SelectedVideo?.Video, _item.SelectedVideo),
        !UsesEmbeddedAudio && SelectedAudio?.Id != _item.SelectedAudioId);

    private static bool SameVideo(VideoQuality? left, VideoQuality? right) =>
        left == null || right == null ? left == right :
        left.Quality == right.Quality && left.IsDurl == right.IsDurl &&
        string.Equals(left.SelectedVideoCodec, right.SelectedVideoCodec, StringComparison.Ordinal);
}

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
    private IReadOnlyList<ContentDownloadQualityItem> _qualityItems = [];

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
        ResolveCommand = new RelayCommand(Resume, () => IsWaiting && !IsInlineQualityWaiting);
        ConfirmQualityCommand = new RelayCommand(() => CompleteQuality(DownloadContentConflictAction.UseAvailableContent), () => IsInlineQualityWaiting);
        SkipQualityCommand = new RelayCommand(() => CompleteQuality(DownloadContentConflictAction.SkipPage), () => IsInlineQualityWaiting);
        DismissCommand = new RelayCommand(() => _dismiss(this), () => IsFinished);
    }

    public string Title { get; }
    public string DiagnosticId { get; } = Guid.NewGuid().ToString("N");
    public bool UserCancellationRequested { get; private set; }
    public IRelayCommand CancelCommand { get; }
    public IRelayCommand ResolveCommand { get; }
    public IRelayCommand DismissCommand { get; }
    public IRelayCommand ConfirmQualityCommand { get; }
    public IRelayCommand SkipQualityCommand { get; }
    public IReadOnlyList<ContentDownloadQualityItem> QualityItems => _qualityItems;
    public string SingleQualitySummary => _qualityItems.Count == 1 ? _qualityItems[0].Summary : string.Empty;
    public string SingleMissingContent => _qualityItems.Count == 1 ? _qualityItems[0].MissingContent : string.Empty;
    public bool IsInlineQualityWaiting => IsWaiting && _qualityItems.Count > 0;
    public bool ShowResolve => IsWaiting && !IsInlineQualityWaiting;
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
            if (!SetProperty(ref _isWaiting, value)) return;
            OnPropertyChanged(nameof(IsInlineQualityWaiting));
            OnPropertyChanged(nameof(ShowResolve));
            ResolveCommand.NotifyCanExecuteChanged();
            ConfirmQualityCommand.NotifyCanExecuteChanged();
            SkipQualityCommand.NotifyCanExecuteChanged();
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
        SetQualityItems([]);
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
            var prompt = request.Dialog == AppDialog.DownloadContentConflict &&
                         request.Parameters?.TryGetValue(DownloadContentConflictDialogContract.PromptParameter, out var value) == true
                ? value as DownloadContentConflictPrompt : null;
            SetQualityItems(prompt is { Mode: DownloadContentConflictPromptMode.QualitySubstitutionBatch }
                || prompt is { Mode: DownloadContentConflictPromptMode.SingleConflict, Conflict.QualitySubstitutions.HasAny: true }
                ? CreateQualityItems(prompt)
                : []);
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
        SetQualityItems([]);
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
        if (dialog == AppDialog.DownloadContentConflict && IsInlineQualityWaiting)
        {
            CompleteQuality(DownloadContentConflictAction.UseAvailableContent);
            return;
        }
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
        SetQualityItems([]);
        Status = DictionaryResource.GetString("PreparingDownloads", "Preparing downloads");
        resume.TrySetResult(new AppDialogResult(AppDialogOutcome.Accepted, parameters));
    }

    internal void Release() => _cancellation.Dispose();

    private void CompleteQuality(DownloadContentConflictAction action)
    {
        if (!IsInlineQualityWaiting || _resume == null) return;
        var result = new AppDialogResult(AppDialogOutcome.Accepted,
            DownloadContentConflictDialogContract.Encode(new DownloadContentConflictDecision(
                action, true, QualityItems.Select(item => item.ToChoice()).ToArray())));
        var resume = _resume;
        _resume = null;
        IsWaiting = false;
        WaitingDialog = null;
        _waitingRequest = null;
        SetQualityItems([]);
        Status = DictionaryResource.GetString("PreparingDownloads", "Preparing downloads");
        resume.TrySetResult(result);
    }

    private void SetQualityItems(IReadOnlyList<ContentDownloadQualityItem> items)
    {
        foreach (var item in _qualityItems) item.PropertyChanged -= OnQualityItemChanged;
        _qualityItems = items;
        foreach (var item in _qualityItems) item.PropertyChanged += OnQualityItemChanged;
        OnPropertyChanged(nameof(QualityItems));
        OnPropertyChanged(nameof(SingleQualitySummary));
        OnPropertyChanged(nameof(SingleMissingContent));
        OnPropertyChanged(nameof(IsInlineQualityWaiting));
        OnPropertyChanged(nameof(ShowResolve));
        ResolveCommand.NotifyCanExecuteChanged();
        ConfirmQualityCommand.NotifyCanExecuteChanged();
        SkipQualityCommand.NotifyCanExecuteChanged();
    }

    private static ContentDownloadQualityItem[] CreateQualityItems(DownloadContentConflictPrompt prompt)
    {
        var labels = DownloadPreparationQualityLabels.Create();
        return prompt.Items.Select((item, index) => new ContentDownloadQualityItem(index, item, labels)).ToArray();
    }

    private void OnQualityItemChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ContentDownloadQualityItem.Summary))
            OnPropertyChanged(nameof(SingleQualitySummary));
    }
}
