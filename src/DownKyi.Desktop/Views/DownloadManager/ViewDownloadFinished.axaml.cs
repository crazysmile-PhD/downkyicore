using Avalonia.Controls;

namespace DownKyi.Views.DownloadManager;

internal partial class ViewDownloadFinished : UserControl
{
    public ViewDownloadFinished()
    {
        InitializeComponent();
        NameFinishedSort.SelectionChanged += (_, _) =>
        {
            if (DownloadedList.ItemCount > 0) DownloadedList.ScrollIntoView(0);
        };
    }
}
