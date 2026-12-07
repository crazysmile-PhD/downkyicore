using System;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace DownKyi.Views;

internal partial class PendingDownloadConfirmationsView : UserControl
{
    public PendingDownloadConfirmationsView()
    {
        InitializeComponent();
    }

    public event EventHandler? CloseRequested;

    internal void FocusCloseButton() => ClosePendingConfirmationsButton.Focus();

    private void OnCloseClick(object? sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);
}
