using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using DownKyi.ViewModels.Toolbox;

namespace DownKyi.Views.Toolbox;

internal static class DelogoVideoDrop
{
    public static void Attach(Control target, Control highlight)
    {
        DragDrop.SetAllowDrop(target, true);
        void UpdateDrag(object? sender, DragEventArgs e)
        {
            var accepts = target.DataContext is DelogoViewModel { IsDelogoRunning: false }
                          && e.DataTransfer.Contains(DataFormat.File);
            e.DragEffects = accepts ? DragDropEffects.Copy : DragDropEffects.None;
            highlight.IsVisible = accepts;
            e.Handled = true;
        }

        DragDrop.AddDragEnterHandler(target, UpdateDrag);
        DragDrop.AddDragOverHandler(target, UpdateDrag);
        DragDrop.AddDragLeaveHandler(target, (_, _) => highlight.IsVisible = false);
        DragDrop.AddDropHandler(target, (_, e) =>
        {
            highlight.IsVisible = false;
            if (target.DataContext is not DelogoViewModel model || model.IsDelogoRunning)
            {
                e.DragEffects = DragDropEffects.None;
                return;
            }

            var items = e.DataTransfer.TryGetFiles()?.ToArray();
            if (items is not [IStorageFile file] || file.TryGetLocalPath() is not { Length: > 0 } path)
            {
                e.DragEffects = DragDropEffects.None;
                model.ReportInvalidVideoDrop();
                e.Handled = true;
                return;
            }

            e.DragEffects = DragDropEffects.Copy;
            model.OpenDroppedVideo(path);
            e.Handled = true;
        });
    }
}
