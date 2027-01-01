using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Avalonia.Xaml.Interactivity;


namespace DownKyi.CustomAction;

internal class InfiniteScrollBehavior : Behavior<ListBox>
{
    private bool _isExecuting;

    public int RemainingItemsThreshold { get; set; }

    public static readonly StyledProperty<ICommand?> LoadMoreCommandProperty =
        AvaloniaProperty.Register<InfiniteScrollBehavior, ICommand?>(
            nameof(LoadMoreCommand));

    public ICommand? LoadMoreCommand
    {
        get => GetValue(LoadMoreCommandProperty);
        set => SetValue(LoadMoreCommandProperty, value);
    }

    protected override void OnAttached()
    {
        base.OnAttached();
        AssociatedObject?.AddHandler(
            ScrollViewer.ScrollChangedEvent,
            HandleScrollChanged);
    }

    protected override void OnDetaching()
    {
        base.OnDetaching();
        AssociatedObject?.RemoveHandler(ScrollViewer.ScrollChangedEvent, HandleScrollChanged);
    }

    private void HandleScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_isExecuting || e.Source is not ScrollViewer scrollViewer || LoadMoreCommand is not { } command) return;

        var remainingHeight = scrollViewer.Extent.Height - scrollViewer.Offset.Y - scrollViewer.Viewport.Height;
        if (RemainingItemsThreshold > 0)
        {
            if (AssociatedObject is not { IsEffectivelyVisible: true, ItemCount: > 0 } list ||
                !list.IsAttachedToVisualTree() || scrollViewer.Viewport.Height <= 0 ||
                (e.OffsetDelta.Y <= 0 && e.ViewportDelta.Y <= 0 && e.ExtentDelta.Y >= 0)) return;

            var itemHeight = scrollViewer.Extent.Height / list.ItemCount;
            if (itemHeight <= 0 || remainingHeight > RemainingItemsThreshold * itemHeight) return;
        }
        else if (remainingHeight > 50) return;

        _isExecuting = true;

        try
        {
            if (command.CanExecute(null))
            {
                command.Execute(null);
            }
        }
        finally
        {
            _isExecuting = false;
        }
    }

}
