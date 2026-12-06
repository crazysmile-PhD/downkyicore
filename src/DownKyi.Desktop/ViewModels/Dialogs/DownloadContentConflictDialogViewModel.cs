using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using DownKyi.Application.Desktop;
using DownKyi.Application.Diagnostics;
using DownKyi.Core.BiliApi.BiliUtils;
using DownKyi.Services.Download;
using DownKyi.Services.Media;
using DownKyi.Utils;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.ViewModels.Dialogs;

internal sealed record DownloadQualitySubstitutionItemViewModel(
    string PageName,
    string Description);

internal sealed class DownloadContentConflictDialogViewModel : BaseDialogViewModel
{
    private DownloadContentConflictPrompt? _prompt;
    private bool _hasQualitySubstitution;
    private bool _hasSingleQualitySubstitution;
    private bool _isQualitySubstitutionBatch;
    private bool _showApplyToAll = true;
    private string _applyToAllText = string.Empty;
    private string _affectedItemsHeader = string.Empty;
    private string _message = string.Empty;
    private string _qualitySubstitution = string.Empty;
    private IReadOnlyList<string> _qualitySubstitutionGroups = [];
    private IReadOnlyList<DownloadQualitySubstitutionItemViewModel> _qualitySubstitutionItems = [];
    private string _settingsHint = string.Empty;
    private string _skipPageText = string.Empty;
    private string _useAvailableContent = string.Empty;
    private bool _applyToAll;
    private Quality? _selectedVideoQuality;
    private Quality? _selectedAudioQuality;
    private DownloadQualityPreview? _qualityPreview;
    private CancellationTokenSource? _previewCancellation;
    private bool _isPreviewLoading;
    private bool _hasPreviewError;
    private bool _dialogClosed;
    private readonly ILogger<DownloadContentConflictDialogViewModel> _logger;

    public DownloadContentConflictDialogViewModel() : this(NullLogger<DownloadContentConflictDialogViewModel>.Instance)
    {
    }

    public DownloadContentConflictDialogViewModel(ILogger<DownloadContentConflictDialogViewModel> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        Title = DictionaryResource.GetString("DownloadContentConflictTitle");
        UseAvailableContentCommand = new RelayCommand(() =>
            Close(DownloadContentConflictAction.UseAvailableContent), () => CanConfirm);
        SkipPageCommand = new RelayCommand(() =>
            Close(DownloadContentConflictAction.SkipPage), () => CanConfirm);
        CancelDownloadCommand = new RelayCommand(() =>
            Close(DownloadContentConflictAction.CancelBatch));
        RefreshPreviewCommand = new AsyncRelayCommand(RefreshPreviewAsync);
    }

    public string Message
    {
        get => _message;
        private set => SetProperty(ref _message, value);
    }

    public string UseAvailableContent
    {
        get => _useAvailableContent;
        private set => SetProperty(ref _useAvailableContent, value);
    }

    public bool HasQualitySubstitution
    {
        get => _hasQualitySubstitution;
        private set => SetProperty(ref _hasQualitySubstitution, value);
    }

    public bool HasSingleQualitySubstitution
    {
        get => _hasSingleQualitySubstitution;
        private set => SetProperty(ref _hasSingleQualitySubstitution, value);
    }

    public bool IsQualitySubstitutionBatch
    {
        get => _isQualitySubstitutionBatch;
        private set => SetProperty(ref _isQualitySubstitutionBatch, value);
    }

    public bool ShowApplyToAll
    {
        get => _showApplyToAll;
        private set => SetProperty(ref _showApplyToAll, value);
    }

    public string QualitySubstitution
    {
        get => _qualitySubstitution;
        private set => SetProperty(ref _qualitySubstitution, value);
    }

    public bool ApplyToAll
    {
        get => _applyToAll;
        set => SetProperty(ref _applyToAll, value);
    }

    public string ApplyToAllText
    {
        get => _applyToAllText;
        private set => SetProperty(ref _applyToAllText, value);
    }

    public string AffectedItemsHeader
    {
        get => _affectedItemsHeader;
        private set => SetProperty(ref _affectedItemsHeader, value);
    }

    public IReadOnlyList<string> QualitySubstitutionGroups
    {
        get => _qualitySubstitutionGroups;
        private set => SetProperty(ref _qualitySubstitutionGroups, value);
    }

    public IReadOnlyList<DownloadQualitySubstitutionItemViewModel> QualitySubstitutionItems
    {
        get => _qualitySubstitutionItems;
        private set => SetProperty(ref _qualitySubstitutionItems, value);
    }

    public string SettingsHint
    {
        get => _settingsHint;
        private set => SetProperty(ref _settingsHint, value);
    }

    public string SkipPageText
    {
        get => _skipPageText;
        private set => SetProperty(ref _skipPageText, value);
    }

    public IReadOnlyList<Quality> VideoQualityOptions { get; } = PlaybackQualityCatalog.GetResolutions();

    public IReadOnlyList<Quality> AudioQualityOptions { get; } = PlaybackQualityCatalog.GetAudioPreferences();

    public Quality? SelectedVideoQuality
    {
        get => _selectedVideoQuality;
        set
        {
            if (SetProperty(ref _selectedVideoQuality, value)) RequestPreview();
        }
    }

    public Quality? SelectedAudioQuality
    {
        get => _selectedAudioQuality;
        set
        {
            if (SetProperty(ref _selectedAudioQuality, value)) RequestPreview();
        }
    }

    public bool HasQualityPreview => _prompt?.QualityPreference != null;

    public bool ShowVideoQuality => HasQualityPreview && _prompt!.Items.Any(item => item.Conflict.RequestedContent.Video);

    public bool ShowAudioQuality => HasQualityPreview && _prompt!.Items.Any(item => item.Conflict.RequestedContent.Audio);

    public bool ShowQualitySummary => IsQualitySubstitutionBatch || HasQualityPreview;

    public bool ShowQualityDetails => ShowQualitySummary && ShowQualityResults;

    public bool ShowLegacySubstitution => HasSingleQualitySubstitution && !HasQualityPreview;

    public bool IsPreviewLoading
    {
        get => _isPreviewLoading;
        private set
        {
            if (SetProperty(ref _isPreviewLoading, value))
            {
                OnPropertyChanged(nameof(CanConfirm));
                OnPropertyChanged(nameof(ShowQualityResults));
                OnPropertyChanged(nameof(ShowQualityDetails));
                UseAvailableContentCommand.NotifyCanExecuteChanged();
                SkipPageCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool HasPreviewError
    {
        get => _hasPreviewError;
        private set
        {
            if (SetProperty(ref _hasPreviewError, value))
            {
                OnPropertyChanged(nameof(CanConfirm));
                OnPropertyChanged(nameof(ShowQualityResults));
                OnPropertyChanged(nameof(ShowQualityDetails));
                UseAvailableContentCommand.NotifyCanExecuteChanged();
                SkipPageCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool CanConfirm => !HasQualityPreview || (!IsPreviewLoading && !HasPreviewError && _qualityPreview != null);

    public bool ShowQualityResults => CanConfirm;

    public RelayCommand UseAvailableContentCommand { get; }

    public RelayCommand SkipPageCommand { get; }

    public RelayCommand CancelDownloadCommand { get; }

    public AsyncRelayCommand RefreshPreviewCommand { get; }

    public override async Task OnDialogClosedAsync()
    {
        _dialogClosed = true;
        if (_previewCancellation is { } cancellation)
        {
            await cancellation.CancelAsync().ConfigureAwait(true);
        }
        if (RefreshPreviewCommand.ExecutionTask is { } previewTask)
        {
            await previewTask.ConfigureAwait(true);
        }
    }

    public override bool CanCloseDialog()
    {
        return false;
    }

    public override void OnDialogOpened(AppDialogRequest request)
    {
        var prompt = GetRequiredParameter<DownloadContentConflictPrompt>(
            request,
            DownloadContentConflictDialogContract.PromptParameter);
        if (prompt.Items.Any(item => !item.Conflict.HasAvailableContent))
        {
            throw new InvalidOperationException(
                "A download content conflict prompt requires available content.");
        }

        _prompt = prompt;
        _dialogClosed = false;
        IsQualitySubstitutionBatch = prompt.Mode ==
                                     DownloadContentConflictPromptMode.QualitySubstitutionBatch;
        ShowApplyToAll = !IsQualitySubstitutionBatch;
        HasQualitySubstitution = prompt.Items.Any(item => item.Conflict.QualitySubstitutions.HasAny);
        HasSingleQualitySubstitution = HasQualitySubstitution && !IsQualitySubstitutionBatch;
        OnPropertyChanged(nameof(HasQualityPreview));
        OnPropertyChanged(nameof(ShowQualitySummary));
        OnPropertyChanged(nameof(ShowQualityDetails));
        UseAvailableContentCommand.NotifyCanExecuteChanged();
        SkipPageCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ShowLegacySubstitution));
        OnPropertyChanged(nameof(ShowVideoQuality));
        OnPropertyChanged(nameof(ShowAudioQuality));
        if (prompt.QualityPreference is { } preference)
        {
            _selectedVideoQuality = VideoQualityOptions.FirstOrDefault(option => option.Id == preference.VideoQuality) ?? VideoQualityOptions[0];
            _selectedAudioQuality = AudioQualityOptions.FirstOrDefault(option => option.Id == preference.AudioQuality) ?? AudioQualityOptions[0];
            OnPropertyChanged(nameof(SelectedVideoQuality));
            OnPropertyChanged(nameof(SelectedAudioQuality));
            SettingsHint = DictionaryResource.GetString("DownloadQualitySessionHint");
        }
        if (IsQualitySubstitutionBatch)
        {
            ConfigureQualitySubstitutionBatch(prompt.Items);
            RequestPreview();
            return;
        }

        var item = prompt.Items[0];
        var availableContent = DescribeContent(item.Conflict.AvailableContent);
        Message = DictionaryResource.GetString("DownloadContentConflictMessage")
            .Replace("{0}", item.PageName, StringComparison.Ordinal);
        ApplyToAllText = DictionaryResource.GetString(HasQualitySubstitution
            ? "ApplyToAllQualitySubstitution"
            : "ApplyToAllSameContentConflict");
        QualitySubstitution = DescribeQualitySubstitutions(
            item.Conflict.QualitySubstitutions);
        UseAvailableContent = DictionaryResource.GetString("UseAvailableDownloadContent")
            .Replace("{0}", availableContent, StringComparison.Ordinal);
        SkipPageText = DictionaryResource.GetString("SkipDownloadPage");
        RequestPreview();
    }

    private void Close(DownloadContentConflictAction action)
    {
        if (_prompt == null)
        {
            throw new InvalidOperationException("Download content conflict was not initialized.");
        }

        CloseDialog(
            AppDialogOutcome.Accepted,
            DownloadContentConflictDialogContract.Encode(
                new DownloadContentConflictDecision(
                    action,
                    IsQualitySubstitutionBatch || ApplyToAll,
                    action == DownloadContentConflictAction.CancelBatch ? null : _qualityPreview)));
    }

    private void ConfigureQualitySubstitutionBatch(
        IReadOnlyList<DownloadContentConflictPromptItem> items)
    {
        Title = DictionaryResource.GetString("DownloadQualityBatchTitle");
        Message = DictionaryResource.GetString("DownloadQualityBatchMessage")
            .Replace("{0}", items.Count.ToString(CultureInfo.CurrentCulture), StringComparison.Ordinal);
        if (HasQualityPreview) Message = DictionaryResource.GetString("DownloadQualitySessionMessage");
        QualitySubstitutionItems = items.Select(item =>
                new DownloadQualitySubstitutionItemViewModel(
                    item.PageName,
                    DescribeQualitySubstitutions(item.Conflict.QualitySubstitutions)))
            .ToArray();
        QualitySubstitutionGroups = QualitySubstitutionItems
            .GroupBy(item => item.Description, StringComparer.Ordinal)
            .Select(group => DictionaryResource.GetString("DownloadQualityBatchGroup")
                .Replace("{0}", group.Key, StringComparison.Ordinal)
                .Replace(
                    "{1}",
                    group.Count().ToString(CultureInfo.CurrentCulture),
                    StringComparison.Ordinal))
            .ToArray();
        AffectedItemsHeader = DictionaryResource.GetString("DownloadQualityBatchAffectedItems")
            .Replace("{0}", items.Count.ToString(CultureInfo.CurrentCulture), StringComparison.Ordinal);
        if (!HasQualityPreview) SettingsHint = DictionaryResource.GetString("DownloadQualityBatchSettingsHint");
        UseAvailableContent = DictionaryResource.GetString("UseAvailableQualityBatch")
            .Replace("{0}", items.Count.ToString(CultureInfo.CurrentCulture), StringComparison.Ordinal);
        SkipPageText = HasQualityPreview
            ? DictionaryResource.GetString("SkipMismatchedQuality")
            : DictionaryResource.GetString("SkipQualityBatch")
                .Replace("{0}", items.Count.ToString(CultureInfo.CurrentCulture), StringComparison.Ordinal);
    }

    private void RequestPreview()
    {
        if (_prompt?.QualityPreference == null || _dialogClosed || SelectedVideoQuality == null || SelectedAudioQuality == null) return;
        _qualityPreview = null;
        OnPropertyChanged(nameof(CanConfirm));
        OnPropertyChanged(nameof(ShowQualityResults));
        OnPropertyChanged(nameof(ShowQualityDetails));
        _previewCancellation?.Cancel();
        if (!RefreshPreviewCommand.IsRunning) RefreshPreviewCommand.Execute(null);
    }

    private async Task RefreshPreviewAsync()
    {
        if (_prompt == null || SelectedVideoQuality == null || SelectedAudioQuality == null) return;
        IsPreviewLoading = true;
        HasPreviewError = false;
        try
        {
            while (!_dialogClosed)
            {
                var preference = new DownloadQualityPreference(SelectedVideoQuality.Id, SelectedAudioQuality.Id);
                using var cancellation = new CancellationTokenSource();
                _previewCancellation = cancellation;
                try
                {
                    var preview = await _prompt.PreviewQualityAsync(preference, cancellation.Token).ConfigureAwait(true);
                    if (_dialogClosed) return;
                    if (cancellation.IsCancellationRequested || SelectedVideoQuality.Id != preference.VideoQuality || SelectedAudioQuality.Id != preference.AudioQuality) continue;
                    _qualityPreview = preview;
                    UpdateQualityPreview(preview);
                    OnPropertyChanged(nameof(CanConfirm));
                    OnPropertyChanged(nameof(ShowQualityResults));
                    OnPropertyChanged(nameof(ShowQualityDetails));
                    return;
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    if (_dialogClosed) return;
                }
                catch (Exception exception) when (ContentDownloadPreparationFailureClassifier.TryClassify(exception, cancellation.Token, out _))
                {
                    _logger.LogWarningMessage("Could not refresh download quality preview.", exception);
                    if (_dialogClosed) return;
                    if (cancellation.IsCancellationRequested) continue;
                    HasPreviewError = true;
                    return;
                }
                finally
                {
                    if (ReferenceEquals(_previewCancellation, cancellation)) _previewCancellation = null;
                }
            }
        }
        finally
        {
            if (!_dialogClosed) IsPreviewLoading = false;
        }
    }

    private void UpdateQualityPreview(DownloadQualityPreview preview)
    {
        QualitySubstitutionItems = preview.Items.Select(item => new DownloadQualitySubstitutionItemViewModel(
            item.PageName,
            string.Join(DictionaryResource.GetString("QualitySubstitutionSeparator"),
                new[]
                {
                    string.IsNullOrWhiteSpace(item.VideoQuality) ? null : DictionaryResource.GetString("ActualVideoQuality").Replace("{0}", item.VideoQuality, StringComparison.Ordinal),
                    string.IsNullOrWhiteSpace(item.AudioQuality) ? null : DictionaryResource.GetString("ActualAudioQuality").Replace("{0}", item.AudioQuality, StringComparison.Ordinal)
                }.Where(value => value != null)))).ToArray();
        QualitySubstitutionGroups = QualitySubstitutionItems.GroupBy(item => item.Description, StringComparer.Ordinal)
            .Select(group => DictionaryResource.GetString("DownloadQualityPreviewGroup")
                .Replace("{0}", group.Key, StringComparison.Ordinal)
                .Replace("{1}", group.Count().ToString(CultureInfo.CurrentCulture), StringComparison.Ordinal)).ToArray();
        AffectedItemsHeader = DictionaryResource.GetString("DownloadQualityPreviewItems")
            .Replace("{0}", QualitySubstitutionItems.Count.ToString(CultureInfo.CurrentCulture), StringComparison.Ordinal);
    }

    private static string DescribeContent(DownKyi.Domain.Downloads.DownloadContentSelection content)
    {
        var descriptions = new[]
        {
            content.Audio && content.Video
                ? DictionaryResource.GetString("DownloadAudioAndVideo")
                : content.Audio
                    ? DictionaryResource.GetString("DownloadAudio")
                    : content.Video
                        ? DictionaryResource.GetString("DownloadVideo")
                        : null,
            content.Subtitle ? DictionaryResource.GetString("DownloadSubtitle") : null,
            content.Danmaku ? DictionaryResource.GetString("DownloadDanmaku") : null,
            content.Cover ? DictionaryResource.GetString("DownloadCover") : null
        }.Where(static description => description != null);
        return string.Join(
            DictionaryResource.GetString("QualitySubstitutionSeparator"),
            descriptions);
    }

    private static string DescribeQualitySubstitutions(
        DownloadQualitySubstitutions substitutions)
    {
        ArgumentNullException.ThrowIfNull(substitutions);
        return string.Join(
            DictionaryResource.GetString("QualitySubstitutionSeparator"),
            new[]
            {
                DescribeQualitySubstitution("VideoQualitySubstitution", substitutions.Video),
                DescribeQualitySubstitution("AudioQualitySubstitution", substitutions.Audio)
            }.Where(description => !string.IsNullOrEmpty(description)));
    }

    private static string DescribeQualitySubstitution(
        string resourceKey,
        DownloadQualitySubstitution? substitution)
    {
        return substitution switch
        {
            null => string.Empty,
            _ => DictionaryResource.GetString(resourceKey)
                .Replace("{0}", substitution.RequestedName, StringComparison.Ordinal)
                .Replace("{1}", substitution.SelectedName, StringComparison.Ordinal)
        };
    }
}
