using System;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using DownKyi.Core.BiliApi.BiliUtils;
using DownKyi.Core.BiliApi.Zone;
using DownKyi.Models;
using DownKyi.Utils;

namespace DownKyi.ViewModels.DownloadManager
{
    internal class DownloadBaseItem : ObservableObject
    {
        private DownloadBase _downloadBase = new();

        public DownloadBase DownloadBase
        {
            get => _downloadBase;
            set
            {
                ArgumentNullException.ThrowIfNull(value);
                var zoneChanged = _downloadBase.ZoneId != value.ZoneId;
                _downloadBase = value;

                if (zoneChanged || ZoneImage == null)
                {
                    ZoneImage = DictionaryResource.GetIfApplicationInitialized<DrawingImage>(
                        VideoZoneIcon.GetZoneImageKey(value.ZoneId));
                }

                OnPropertyChanged();
                OnPropertyChanged(nameof(Order));
                OnPropertyChanged(nameof(MainTitle));
                OnPropertyChanged(nameof(Name));
                OnPropertyChanged(nameof(Duration));
                OnPropertyChanged(nameof(VideoCodecName));
                OnPropertyChanged(nameof(Resolution));
                OnPropertyChanged(nameof(AudioCodec));
                OnPropertyChanged(nameof(FileSize));
            }
        }

        private DrawingImage? _zoneImage;

        public DrawingImage? ZoneImage
        {
            get => _zoneImage;
            set => SetProperty(ref _zoneImage, value);
        }

        public int Order => DownloadBase.Order;

        public string MainTitle => DownloadBase.MainTitle;

        public string Name => DownloadBase.Name;

        public string Duration => DownloadBase.Duration;

        public string VideoCodecName => DownloadBase.VideoCodecName;

        public Quality Resolution => DownloadBase.Resolution;

        public Quality AudioCodec => DownloadBase.AudioCodec;

        public string? FileSize => DownloadBase.FileSize;
    }
}
