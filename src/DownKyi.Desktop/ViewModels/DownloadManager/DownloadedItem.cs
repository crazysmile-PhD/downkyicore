using DownKyi.Application.Downloads;
using DownKyi.Images;
using DownKyi.Models;

namespace DownKyi.ViewModels.DownloadManager;

internal class DownloadedItem : DownloadBaseItem
{
    public Downloaded Downloaded { get; set; } = null!;

    public DownloadHistoryRecord HistoryRecord { get; set; } = null!;

    public string? MaxSpeedDisplay => Downloaded.MaxSpeedDisplay;

    public string FinishedTime => Downloaded.FinishedTime;

    #region 控制按钮

    public VectorImage OpenFolder { get; } = ButtonIcon.Folder;

    public VectorImage OpenVideo { get; } = ButtonIcon.Start;

    public VectorImage RemoveVideo { get; } = ButtonIcon.Trash;

    #endregion
}
