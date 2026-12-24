using System;
using System.ComponentModel;
using DownKyi.Domain.Downloads;
using DownKyi.Images;
using DownKyi.Models;
using DownKyi.Services.Download;
using DownKyi.Utils;
using DownloadStatus = DownKyi.Models.DownloadStatus;

namespace DownKyi.ViewModels.DownloadManager
{
    internal enum DownloadToggleAction
    {
        None,
        Pause,
        Resume,
        Restart
    }

    internal class DownloadingItem : DownloadBaseItem
    {
        private bool _isSelected;
        private bool _isGrouped;

        public bool IsSelected
        {
            get => _isSelected;
            set => SetProperty(ref _isSelected, value);
        }

        public bool IsGrouped
        {
            get => _isGrouped;
            set
            {
                if (SetProperty(ref _isGrouped, value))
                {
                    OnPropertyChanged(nameof(QueueTitle));
                }
            }
        }

        public string QueueTitle => IsGrouped
            ? $"{Order} · {Name}"
            : string.IsNullOrWhiteSpace(MainTitle) || MainTitle == Name
                ? Name
                : $"{MainTitle} · {Name}";

        protected override void OnPropertyChanged(PropertyChangedEventArgs e)
        {
            base.OnPropertyChanged(e);
            if (e.PropertyName is nameof(MainTitle) or nameof(Name) or nameof(Order))
            {
                OnPropertyChanged(nameof(QueueTitle));
            }
        }

        public DownloadingItem()
        {
            RefreshControlPresentation();
        }

        private Downloading _downloading = null!;

        public MovieMetadata? Metadata { get; set; }

        public Downloading Downloading
        {
            get => _downloading;
            set
            {
                ArgumentNullException.ThrowIfNull(value);
                _downloading = value;
                NotifyStatusChanged();
                OnPropertyChanged(nameof(DownloadContent));
                OnPropertyChanged(nameof(DownloadStatusTitle));
                OnPropertyChanged(nameof(Progress));
                OnPropertyChanged(nameof(DownloadingFileSize));
                OnPropertyChanged(nameof(SpeedDisplay));
            }
        }

        internal void NotifyStatusChanged()
        {
            RefreshControlPresentation();
            OnPropertyChanged(nameof(Downloading));
            if (Failure != null)
            {
                if (!HasFailureDetails)
                {
                    IsFailureDetailsExpanded = false;
                }
                OnPropertyChanged(nameof(HasFailureDetails));
            }
        }

        private DownloadFailure? _failure;

        public DownloadFailure? Failure
        {
            get => _failure;
            set
            {
                if (!SetProperty(ref _failure, value))
                {
                    return;
                }

                IsFailureDetailsExpanded = false;
                OnPropertyChanged(nameof(HasFailureDetails));
                OnPropertyChanged(nameof(FailureDetailsText));
            }
        }

        public bool HasFailureDetails =>
            _failure != null && _downloading?.DownloadStatus == DownloadStatus.DownloadFailed;

        private bool _isFailureDetailsExpanded;

        public bool IsFailureDetailsExpanded
        {
            get => _isFailureDetailsExpanded;
            set
            {
                if (SetProperty(ref _isFailureDetailsExpanded, value && HasFailureDetails))
                {
                    OnPropertyChanged(nameof(FailureDetailsToggleText));
                }
            }
        }

        public string FailureDetailsToggleText => DictionaryResource.GetString(
            IsFailureDetailsExpanded ? "HideFailureDetails" : "DownloadFailureDetails");

        public string FailureDetailsText => _failure is null
            ? string.Empty
            : DownloadActivityPresenter.FormatFailureDetails(_failure);

        public string? DownloadContent
        {
            get => Downloading.DownloadContent;
            set
            {
                if (Downloading.DownloadContent == value) return;
                Downloading.DownloadContent = value;
                OnPropertyChanged();
            }
        }

        public string? DownloadStatusTitle
        {
            get => Downloading.DownloadStatusTitle;
            set
            {
                if (Downloading.DownloadStatusTitle == value) return;
                Downloading.DownloadStatusTitle = value;
                OnPropertyChanged();
            }
        }

        public float Progress
        {
            get => Downloading.Progress;
            set
            {
                if (Downloading.Progress == value) return;
                Downloading.Progress = value;
                OnPropertyChanged();
            }
        }

        public string? DownloadingFileSize
        {
            get => Downloading.DownloadingFileSize;
            set
            {
                if (Downloading.DownloadingFileSize == value) return;
                Downloading.DownloadingFileSize = value;
                OnPropertyChanged();
            }
        }

        public string? SpeedDisplay
        {
            get => Downloading.SpeedDisplay;
            set
            {
                if (Downloading.SpeedDisplay == value) return;
                Downloading.SpeedDisplay = value;
                OnPropertyChanged();
            }
        }

        private string _operationTip = string.Empty;
        private VectorImage _startOrPause = null!;

        public string OperationTip => _operationTip;
        public VectorImage StartOrPause => _startOrPause;

        internal DownloadToggleAction ToggleAction => IsToggleVisible ? Control.Action : DownloadToggleAction.None;

        private (DownloadToggleAction Action, VectorImage Icon, string TipKey) Control =>
            _downloading?.DownloadStatus switch
            {
                DownloadStatus.PauseStarted or DownloadStatus.Pause =>
                    (DownloadToggleAction.Resume, ButtonIcon.Start, "StartDownload"),
                DownloadStatus.DownloadFailed =>
                    (DownloadToggleAction.Restart, ButtonIcon.Retry, "RetryDownload"),
                DownloadStatus.NotStarted or DownloadStatus.WaitForDownload or DownloadStatus.Downloading =>
                    (DownloadToggleAction.Pause, ButtonIcon.Pause, "PauseDownload"),
                _ => (DownloadToggleAction.None, ButtonIcon.Pause, "PauseDownload")
            };

        private void RefreshControlPresentation()
        {
            var (_, icon, tipKey) = Control;
            if (SetProperty(ref _startOrPause, icon, nameof(StartOrPause)))
            {
                SetProperty(ref _operationTip, DictionaryResource.GetString(tipKey), nameof(OperationTip));
            }
        }

        public VectorImage Delete { get; } = ButtonIcon.Delete;

        private bool _isToggleVisible = true;

        public bool IsToggleVisible
        {
            get => _isToggleVisible;
            set => SetProperty(ref _isToggleVisible, value);
        }
    }
}
