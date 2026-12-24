using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;

namespace DownKyi.Presentation;

internal class VideoSection : ObservableObject
{
    public long Id { get; set; }

    public int? SourcePageCount { get; init; }

    private string _title = string.Empty;

    public string Title
    {
        get => _title;
        set => SetProperty(ref _title, value);
    }

    private bool _isSelected;

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    private IList<VideoPage> _videoPages = new List<VideoPage>();

    public IList<VideoPage> VideoPages
    {
        get => _videoPages;
        internal set => SetProperty(ref _videoPages, value);
    }
}
