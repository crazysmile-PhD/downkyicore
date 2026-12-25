using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DownKyi.Application.Desktop;
using DownKyi.Application.Diagnostics;
using DownKyi.Application.Settings;
using DownKyi.Commands;
using DownKyi.Core.Utils;
using DownKyi.Domain.Downloads;
using DownKyi.Images;
using DownKyi.Services.Download;
using DownKyi.Utils;
using Microsoft.Extensions.Logging;

namespace DownKyi.ViewModels.Dialogs;

internal sealed class DownloadSetterViewModel : BaseDialogViewModel, IAsyncDisposable
{
    public const string Tag = "DialogDownloadSetter";
    private readonly IUserNotificationService _notifications;
    private readonly IFilePickerService _filePickerService;
    private readonly ISettingsStore _settingsStore;
    private readonly ISubtitleTrackLoader _subtitleTrackLoader;
    private readonly ILogger<DownloadSetterViewModel> _logger;
    private readonly bool _initialDownloadSubtitle;
    private readonly SubtitleLanguagePreference _initialSubtitleLanguagePreference;
    private readonly SubtitleTypePreference _initialSubtitleTypePreference;
    private bool _synchronizingSubtitleTracks;
    private DownloadSettingsDialog.SubtitlePage? _subtitlePage;
    private CancellationTokenSource? _subtitleCancellation;
    private Task? _subtitleLoad;
    private Task? _stopSubtitleLoad;
    private bool _isDialogOpen;
    private bool _isSubtitleLoading;
    private DownloadSettingsDialog.SubtitleTrackDiscoveryStatus _subtitleDiscoveryStatus;
    private bool _isInteractive;

    public bool IsInteractive
    {
        get => _isInteractive;
        private set => SetProperty(ref _isInteractive, value);
    }

    public bool IsSubtitleLoading
    {
        get => _isSubtitleLoading;
        private set
        {
            if (!SetProperty(ref _isSubtitleLoading, value)) return;
            _downloadCommand?.NotifyCanExecuteChanged();
            _retrySubtitleTracksCommand?.NotifyCanExecuteChanged();
        }
    }

    public DownloadSettingsDialog.SubtitleTrackDiscoveryStatus SubtitleDiscoveryStatus
    {
        get => _subtitleDiscoveryStatus;
        private set
        {
            if (!SetProperty(ref _subtitleDiscoveryStatus, value)) return;
            OnPropertyChanged(nameof(HasSubtitleLoadFailed));
            _retrySubtitleTracksCommand?.NotifyCanExecuteChanged();
        }
    }

    public bool HasSubtitleLoadFailed => SubtitleDiscoveryStatus == DownloadSettingsDialog.SubtitleTrackDiscoveryStatus.Failed;

    private const int MaxDirectoryListCount = 20;

    #region 页面属性申明

    private VectorImage _cloudDownloadIcon = null!;

    public VectorImage CloudDownloadIcon
    {
        get => _cloudDownloadIcon;
        set => SetProperty(ref _cloudDownloadIcon, value);
    }

    private VectorImage _folderIcon = null!;

    public VectorImage FolderIcon
    {
        get => _folderIcon;
        set => SetProperty(ref _folderIcon, value);
    }

    public ObservableCollection<string> DirectoryList { get; private set; }

    public ObservableCollection<SubtitleTrackItem> SubtitleTracks { get; } = [];

    public IReadOnlyList<SubtitleLanguagePreferenceItem> SubtitleLanguagePreferences { get; }

    public IReadOnlyList<SubtitleTypePreferenceItem> SubtitleTypePreferences { get; }

    private SubtitleLanguagePreferenceItem _selectedSubtitleLanguagePreference = null!;

    public SubtitleLanguagePreferenceItem SelectedSubtitleLanguagePreference
    {
        get => _selectedSubtitleLanguagePreference;
        set => SetProperty(ref _selectedSubtitleLanguagePreference, value);
    }

    private SubtitleTypePreferenceItem _selectedSubtitleTypePreference = null!;

    public SubtitleTypePreferenceItem SelectedSubtitleTypePreference
    {
        get => _selectedSubtitleTypePreference;
        set => SetProperty(ref _selectedSubtitleTypePreference, value);
    }

    public bool HasSubtitleTracks => SubtitleTracks.Count > 0;


    private string _directory = string.Empty;

    public string Directory
    {
        get => _directory;
        set
        {
            SetProperty(ref _directory, value);

            if (string.IsNullOrEmpty(_directory) || !Path.IsPathFullyQualified(_directory))
            {
                DriveName = string.Empty;
                DriveNameFreeSpace = string.Empty;
                return;
            }

            DriveName = Path.GetPathRoot(_directory) ?? _directory;
            try
            {
                DriveNameFreeSpace = Format.FormatFileSize(new DriveInfo(_directory).TotalFreeSpace);
            }
            catch (Exception e) when (e is ArgumentException or DriveNotFoundException
                                      or IOException or UnauthorizedAccessException)
            {
                DriveNameFreeSpace = Format.FormatFileSize(0);
                _logger.LogErrorMessage("Available download disk space could not be read.", e);
            }
        }
    }

    private string _driveName = string.Empty;

    public string DriveName
    {
        get => _driveName;
        set => SetProperty(ref _driveName, value);
    }

    private string _driveNameFreeSpace = string.Empty;

    public string DriveNameFreeSpace
    {
        get => _driveNameFreeSpace;
        set => SetProperty(ref _driveNameFreeSpace, value);
    }

    private bool _downloadAll;

    public bool DownloadAll
    {
        get => _downloadAll;
        set => SetProperty(ref _downloadAll, value);
    }

    private bool _downloadAudio;

    public bool DownloadAudio
    {
        get => _downloadAudio;
        set => SetProperty(ref _downloadAudio, value);
    }

    private bool _downloadVideo;

    public bool DownloadVideo
    {
        get => _downloadVideo;
        set => SetProperty(ref _downloadVideo, value);
    }

    private bool _downloadDanmaku;

    public bool DownloadDanmaku
    {
        get => _downloadDanmaku;
        set => SetProperty(ref _downloadDanmaku, value);
    }

    private bool _downloadSubtitle;

    public bool DownloadSubtitle
    {
        get => _downloadSubtitle;
        set
        {
            if (!SetProperty(ref _downloadSubtitle, value)) return;
            _downloadCommand?.NotifyCanExecuteChanged();
            _retrySubtitleTracksCommand?.NotifyCanExecuteChanged();
            if (value) StartSubtitleTrackLoad();
        }
    }

    private bool _downloadCover;

    public bool DownloadCover
    {
        get => _downloadCover;
        set => SetProperty(ref _downloadCover, value);
    }

    #endregion

    public DownloadSetterViewModel(
        IUserNotificationService notifications,
        IFilePickerService filePickerService,
        ISettingsStore settingsStore,
        ISubtitleTrackLoader subtitleTrackLoader,
        ILogger<DownloadSetterViewModel> logger)
    {
        _notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
        _filePickerService = filePickerService ?? throw new ArgumentNullException(nameof(filePickerService));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _subtitleTrackLoader = subtitleTrackLoader ?? throw new ArgumentNullException(nameof(subtitleTrackLoader));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        #region 属性初始化

        Title = DictionaryResource.GetString("DownloadSetter");

        CloudDownloadIcon = NormalIcon.Current.CloudDownload;

        FolderIcon = NormalIcon.Current.Folder;

        var videoSettings = _settingsStore.Current.Video;
        var videoContent = videoSettings.Content;

        SubtitleLanguagePreferences = SubtitlePreferenceOptions.CreateLanguages();
        SubtitleTypePreferences = SubtitlePreferenceOptions.CreateTypes();
        var hasSubtitlePreference =
            videoContent.PreferredSubtitleLanguage != SubtitleLanguagePreference.Unspecified;
        _selectedSubtitleLanguagePreference = SubtitleLanguagePreferences.First(item =>
            item.Value == SubtitlePreferenceOptions.EffectiveLanguage(
                videoContent.PreferredSubtitleLanguage));
        _selectedSubtitleTypePreference = SubtitleTypePreferences.First(item =>
            item.Value == videoContent.PreferredSubtitleType);
        _initialSubtitleLanguagePreference = _selectedSubtitleLanguagePreference.Value;
        _initialSubtitleTypePreference = _selectedSubtitleTypePreference.Value;

        DownloadAudio = videoContent.DownloadAudio;
        DownloadVideo = videoContent.DownloadVideo;
        DownloadDanmaku = videoContent.DownloadDanmaku;
        DownloadSubtitle = hasSubtitlePreference && videoContent.DownloadSubtitle;
        _initialDownloadSubtitle = DownloadSubtitle;
        DownloadCover = videoContent.DownloadCover;

        UpdateDownloadAll();

        DirectoryList = new ObservableCollection<string>(
            videoSettings.HistoryVideoRootPaths.Distinct().Take(MaxDirectoryListCount));
        SelectDirectory(videoSettings.SaveVideoRootPath, keepPosition: true);

        #endregion
    }

    public override void OnDialogOpened(AppDialogRequest request)
    {
        _isDialogOpen = true;
        _stopSubtitleLoad = null;
        _subtitlePage = DownloadSettingsDialog.ReadSubtitlePage(request);
        IsInteractive = _subtitlePage?.IsInteractive == true;
        if (IsInteractive)
        {
            DownloadVideo = true;
            DownloadAudio = true;
            _subtitlePage = null;
            UpdateDownloadAll();
        }
        ApplySubtitleDiscovery(DownloadSettingsDialog.ReadSubtitleDiscovery(request));
        StartSubtitleTrackLoad();
    }

    private void ApplySubtitleDiscovery(DownloadSettingsDialog.SubtitleTrackDiscovery discovery)
    {
        SubtitleDiscoveryStatus = discovery.Status;
        SubtitleTracks.Clear();
        foreach (var track in discovery.Tracks)
        {
            SubtitleTracks.Add(new SubtitleTrackItem(
                track,
                isSelected: false,
                isDefault: false,
                OnSubtitleTrackSelectionChanged));
        }

        OnPropertyChanged(nameof(HasSubtitleTracks));
        SynchronizeSubtitleTracksFromDownloadOption();
        UpdateDownloadAll();
    }

    private RelayCommand? _retrySubtitleTracksCommand;
    public RelayCommand RetrySubtitleTracksCommand => _retrySubtitleTracksCommand ??= new RelayCommand(
        () => StartSubtitleTrackLoad(retry: true), () => _isDialogOpen && DownloadSubtitle && HasSubtitleLoadFailed && !IsSubtitleLoading);

    private void StartSubtitleTrackLoad(bool retry = false)
    {
        if (!_isDialogOpen || !DownloadSubtitle || _subtitlePage == null || IsSubtitleLoading) return;
        if (retry)
        {
            if (!HasSubtitleLoadFailed) return;
        }
        else if (_subtitleLoad != null || SubtitleDiscoveryStatus != DownloadSettingsDialog.SubtitleTrackDiscoveryStatus.NotAttempted)
        {
            return;
        }

        _subtitleCancellation ??= new CancellationTokenSource();
        _subtitleLoad = LoadSubtitleTracksAsync(_subtitlePage, _subtitleCancellation.Token);
    }

    private async Task LoadSubtitleTracksAsync(DownloadSettingsDialog.SubtitlePage page, CancellationToken cancellationToken)
    {
        IsSubtitleLoading = true;
        SubtitleDiscoveryStatus = DownloadSettingsDialog.SubtitleTrackDiscoveryStatus.NotAttempted;
        try
        {
            var discovery = await _subtitleTrackLoader.LoadAsync(page, cancellationToken).ConfigureAwait(true);
            if (!cancellationToken.IsCancellationRequested && _isDialogOpen) ApplySubtitleDiscovery(discovery);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
        finally
        {
            if (_isDialogOpen) IsSubtitleLoading = false;
        }
    }

    public override async Task OnDialogClosedAsync()
    {
        await StopSubtitleLoadAsync().ConfigureAwait(true);
        await base.OnDialogClosedAsync().ConfigureAwait(true);
    }

    private Task StopSubtitleLoadAsync() => _stopSubtitleLoad ??= StopSubtitleLoadCoreAsync();

    private async Task StopSubtitleLoadCoreAsync()
    {
        _isDialogOpen = false;
        IsSubtitleLoading = false;
        var cancellation = _subtitleCancellation;
        try
        {
            await Task.WhenAll(cancellation?.CancelAsync() ?? Task.CompletedTask, _subtitleLoad ?? Task.CompletedTask).ConfigureAwait(true);
        }
        finally
        {
            cancellation?.Dispose();
            _subtitleCancellation = null;
            _subtitleLoad = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopSubtitleLoadAsync().ConfigureAwait(true);
        GC.SuppressFinalize(this);
    }

    #region 命令申明

    private DownKyiAsyncDelegateCommand? _browseCommand;

    public DownKyiAsyncDelegateCommand BrowseCommand => _browseCommand ??= new DownKyiAsyncDelegateCommand(ExecuteBrowseCommand, _logger);

    private async Task ExecuteBrowseCommand()
    {
        var directory = await SetDirectory().ConfigureAwait(true);

        if (directory == null)
        {
            _notifications.Show(DictionaryResource.GetString("WarningNullDirectory"));
        }
        else
        {
            SelectDirectory(directory);
        }
    }

    private void SelectDirectory(string directory, bool keepPosition = false)
    {
        if (!keepPosition || !DirectoryList.Contains(directory))
        {
            ListHelper.InsertUnique(DirectoryList, directory, 0);
        }

        while (DirectoryList.Count > MaxDirectoryListCount)
        {
            DirectoryList.RemoveAt(DirectoryList.Count - 1);
        }

        Directory = directory;
    }

    private RelayCommand? _downloadAllCommand;

    public RelayCommand DownloadAllCommand => _downloadAllCommand ??= new RelayCommand(ExecuteDownloadAllCommand);

    private void ExecuteDownloadAllCommand()
    {
        if (DownloadAll)
        {
            DownloadAudio = true;
            DownloadVideo = true;
            DownloadDanmaku = true;
            DownloadSubtitle = true;
            DownloadCover = true;
        }
        else
        {
            DownloadAudio = false;
            DownloadVideo = IsInteractive;
            DownloadDanmaku = false;
            DownloadSubtitle = false;
            DownloadCover = false;
        }

        SynchronizeSubtitleTracksFromDownloadOption();
        UpdateDownloadAll();
    }

    private RelayCommand? _contentSelectionChangedCommand;

    public RelayCommand ContentSelectionChangedCommand =>
        _contentSelectionChangedCommand ??= new RelayCommand(ExecuteContentSelectionChangedCommand);

    private void ExecuteContentSelectionChangedCommand()
    {
        UpdateDownloadAll();
    }

    private void SynchronizeSubtitleTracksFromDownloadOption()
    {
        if (!HasSubtitleTracks)
        {
            return;
        }

        _synchronizingSubtitleTracks = true;
        try
        {
            foreach (var track in SubtitleTracks)
            {
                track.IsSelected = false;
            }

            if (DownloadSubtitle)
            {
                var preferredTrackId = SubtitleTrackSelector.SelectPreferredTrack(
                    SubtitleTracks.Select(track => new SubtitleTrackCandidate(
                        track.TrackId,
                        track.Language,
                        track.IsAi ? 1 : 0)),
                    CurrentSubtitlePreference);
                var preferredTrack = SubtitleTracks.FirstOrDefault(track =>
                    track.TrackId == preferredTrackId);
                if (preferredTrack != null)
                {
                    preferredTrack.IsSelected = true;
                    preferredTrack.IsDefault = true;
                }
            }
        }
        finally
        {
            _synchronizingSubtitleTracks = false;
        }
    }

    private void OnSubtitleTrackSelectionChanged(SubtitleTrackItem changedTrack)
    {
        if (_synchronizingSubtitleTracks)
        {
            return;
        }

        _synchronizingSubtitleTracks = true;
        try
        {
            if (changedTrack.IsSelected)
            {
                DownloadSubtitle = true;
                if (!SubtitleTracks.Any(track => track.IsDefault))
                {
                    changedTrack.IsDefault = true;
                }
            }
            else if (!SubtitleTracks.Any(track => track.IsSelected))
            {
                DownloadSubtitle = false;
            }
        }
        finally
        {
            _synchronizingSubtitleTracks = false;
        }

        UpdateDownloadAll();
    }

    private void UpdateDownloadAll()
    {
        DownloadAll = DownloadAudio && DownloadVideo && DownloadDanmaku &&
                      (HasSubtitleTracks ? SubtitleTracks.Any(track => track.IsSelected) : DownloadSubtitle) &&
                      DownloadCover;
    }

    private RelayCommand? _downloadCommand;

    public RelayCommand DownloadCommand => _downloadCommand ??= new RelayCommand(ExecuteDownloadCommand,
        () => !DownloadSubtitle || !IsSubtitleLoading);

    private void ExecuteDownloadCommand()
    {
        if (DownloadSubtitle && IsSubtitleLoading) return;
        if (string.IsNullOrEmpty(Directory))
        {
            return;
        }

        var selectedDirectory = Directory;
        SelectDirectory(selectedDirectory);

        var requestedContent = new DownloadContentSelection(
            DownloadAudio,
            DownloadVideo,
            DownloadDanmaku,
            HasSubtitleTracks ? SubtitleTracks.Any(track => track.IsSelected) : DownloadSubtitle,
            DownloadCover)
        {
            PreferredSubtitleLanguage = HasSubtitleTracks
                ? SubtitleLanguagePreference.Unspecified
                : SelectedSubtitleLanguagePreference.Value,
            PreferredSubtitleType = SelectedSubtitleTypePreference.Value
        };
        var selectedIds = HasSubtitleTracks
            ? SubtitleTracks.Where(track => track.IsSelected).Select(track => track.TrackId).ToArray()
            : null;
        var defaultTrackId = SubtitleTracks.FirstOrDefault(track => track.IsDefault)?.TrackId;
        var enabledSubtitlesInDialog = DownloadSubtitle && !_initialDownloadSubtitle;
        var changedSubtitleLanguage =
            SelectedSubtitleLanguagePreference.Value != _initialSubtitleLanguagePreference;
        VideoContentApplicationSettings SelectedContent(VideoContentApplicationSettings content) =>
            IsInteractive ? content : content with
            {
                DownloadAudio = DownloadAudio,
                DownloadVideo = DownloadVideo,
                DownloadDanmaku = DownloadDanmaku,
                DownloadSubtitle = DownloadSubtitle == _initialDownloadSubtitle
                    ? content.DownloadSubtitle
                    : DownloadSubtitle,
                DownloadCover = DownloadCover,
                PreferredSubtitleLanguage = !changedSubtitleLanguage
                    && (HasSubtitleTracks || !enabledSubtitlesInDialog)
                    ? content.PreferredSubtitleLanguage
                    : SelectedSubtitleLanguagePreference.Value,
                PreferredSubtitleType = SelectedSubtitleTypePreference.Value == _initialSubtitleTypePreference
                    ? content.PreferredSubtitleType
                    : SelectedSubtitleTypePreference.Value
            };

        // Reading the immutable snapshot avoids waiting behind a settings flush on repeat downloads.
        var video = _settingsStore.Current.Video;
        if (video.SaveVideoRootPath != selectedDirectory ||
            video.Content != SelectedContent(video.Content) ||
            !video.HistoryVideoRootPaths.SequenceEqual(DirectoryList))
        {
            var history = DirectoryList.ToImmutableArray();
            _settingsStore.Update(settings => settings with
            {
                Video = settings.Video with
                {
                    SaveVideoRootPath = selectedDirectory,
                    HistoryVideoRootPaths = history,
                    Content = SelectedContent(settings.Video.Content)
                }
            });
        }

        CloseDialog(AppDialogOutcome.Accepted, DownloadSettingsDialog.EncodeResult(
            Directory, requestedContent, selectedIds, defaultTrackId));
    }

    private SubtitleTrackPreference CurrentSubtitlePreference => new(
        SelectedSubtitleLanguagePreference.Value,
        SelectedSubtitleTypePreference.Value);

    #endregion

    private async Task<string?> SetDirectory()
    {
        return await _filePickerService.SelectFolderAsync().ConfigureAwait(true);
    }
}

internal sealed partial class SubtitleTrackItem(
    DownloadSettingsDialog.SubtitleTrack track,
    bool isSelected,
    bool isDefault,
    Action<SubtitleTrackItem>? selectionChanged = null) : ObservableObject
{
    [ObservableProperty]
    private bool _isSelected = isSelected;

    [ObservableProperty]
    private bool _isDefault = isDefault;

    partial void OnIsSelectedChanged(bool value)
    {
        if (!value)
        {
            IsDefault = false;
        }

        selectionChanged?.Invoke(this);
    }

    public long TrackId { get; } = track.TrackId;
    public string Language { get; } = track.Language;
    public string DisplayLanguage { get; } = track.DisplayLanguage;
    public bool IsAi { get; } = track.Type == 1;
}
