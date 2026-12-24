using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Xaml.Interactivity;


namespace DownKyi.CustomAction;

internal class InfiniteScrollBehavior : Behavior<ListBox>
{
    private bool _isExecuting;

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
        if (_isExecuting || e.Source is not ScrollViewer scrollViewer ||
            scrollViewer.Offset.Y + scrollViewer.Viewport.Height < scrollViewer.Extent.Height - 50 ||
            LoadMoreCommand is not { } command)
            return;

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
