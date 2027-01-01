using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DownKyi.Application.Desktop;
using DownKyi.Infrastructure.Settings;
using DownKyi.Platform;
using DownKyi.Services.Download;
using DownKyi.Services.Media;
using DownKyi.ViewModels;
using DownKyi.ViewModels.DownloadManager;
using DownKyi.Views;
using DownKyi.Views.DownloadManager;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Desktop.Tests;

public sealed class DownloadNavigationVisibilityTests
{
    [AvaloniaFact]
    public void HiddenAndRapidlyClosedQueuesStopListeningAndRebuildFromCurrentState()
    {
        DesktopTestResources.EnsureProductThemeResources();
        DesktopTestResources.EnsureDownloadProjectionResources();
        var state = new DownloadListState();
        var coordinator = new Coordinator(state);
        DesktopInteractionContext? interactions = null;
        using var navigation = new AvaloniaNavigationService(route => route switch
        {
            AppRoute.Downloading => new DownloadingViewModel(interactions!, state, coordinator, NullLogger<DownloadingViewModel>.Instance),
            _ => throw new InvalidOperationException($"Unexpected route {route}")
        }, action => action());
        interactions = new DesktopInteractionContext(new Notifications(), navigation, new Dialogs());
        using var manager = new DownloadManagerViewModel(interactions, state, coordinator, NullLogger<DownloadManagerViewModel>.Instance);
        var visit = new AppNavigationContext(AppNavigationRegion.Main, AppRoute.DownloadManager, AppRoute.Index, null, new AppNavigationParameters());
        manager.OnNavigatedTo(visit);
        manager.OnNavigatedFrom(visit);
        Dispatcher.UIThread.RunJobs();
        Assert.Null(navigation.GetActiveView(AppNavigationRegion.DownloadManager));

        manager.OnNavigatedTo(visit);
        Dispatcher.UIThread.RunJobs();
        var original = Assert.IsType<DownloadingViewModel>(navigation.GetActiveView(AppNavigationRegion.DownloadManager));
        original.SearchText = "episode";
        manager.OnNavigatedFrom(visit);
        var changes = 0;
        original.PropertyChanged += (_, _) => changes++;
        var item = new DownloadingItem();
        item.DownloadBase.Name = "episode";
        state.AddDownloading(item);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0, changes);
        Assert.Null(navigation.GetActiveView(AppNavigationRegion.DownloadManager));

        manager.OnNavigatedTo(visit);
        Dispatcher.UIThread.RunJobs();
        var restored = Assert.IsType<DownloadingViewModel>(navigation.GetActiveView(AppNavigationRegion.DownloadManager));
        Assert.NotSame(original, restored);
        Assert.Equal("episode", restored.SearchText);
        Assert.Contains(item, restored.QueueRows);
        manager.ShowPreparationCommand.Execute(null);
        Assert.Null(navigation.GetActiveView(AppNavigationRegion.DownloadManager));
    }

    [AvaloniaFact]
    public void QueueAndHistoryRemainVisibleAcrossCompletionNavigationAndResize()
    {
        var application = DesktopTestResources.EnsureProductThemeResources();
        DesktopTestResources.EnsureDownloadProjectionResources();
        var fluent = new FluentTheme();
        application.Styles.Insert(0, fluent);
        var state = new DownloadListState();
        var coordinator = new Coordinator(state);
        using var settings = new SettingsStore(Path.Combine(Path.GetTempPath(), $"download-visibility-{Guid.NewGuid():N}.json"));
        DesktopInteractionContext? interactions = null;
        using var navigation = new AvaloniaNavigationService(route => route switch
        {
            AppRoute.Downloading => new DownloadingViewModel(interactions!, state, coordinator, NullLogger<DownloadingViewModel>.Instance),
            AppRoute.DownloadFinished => new DownloadFinishedViewModel(interactions!, state, settings, coordinator, NullLogger<DownloadFinishedViewModel>.Instance),
            _ => throw new InvalidOperationException($"Unexpected route {route}")
        }, action => action());
        interactions = new DesktopInteractionContext(new Notifications(), navigation, new Dialogs());
        using var viewModel = new DownloadManagerViewModel(interactions, state, coordinator, NullLogger<DownloadManagerViewModel>.Instance);
        var view = new ViewDownloadManager { DataContext = viewModel };
        view.DataTemplates.Add(new FuncDataTemplate<DownloadingViewModel>((vm, _) => new ViewDownloading { DataContext = vm }));
        view.DataTemplates.Add(new FuncDataTemplate<DownloadFinishedViewModel>((vm, _) => new ViewDownloadFinished { DataContext = vm }));
        var window = new Window { Content = view, Width = 800, Height = 550 };
        try
        {
            viewModel.OnNavigatedTo(new AppNavigationContext(AppNavigationRegion.Main, AppRoute.DownloadManager,
                AppRoute.VideoDetail, null, new AppNavigationParameters()));
            window.Show();
            Settle(window);
            Assert.False(state.IsDownloadedHistoryLoaded);
            Assert.Empty(state.Downloaded);
            AssertCounts(view, "0", "1");
            var pending = new DownloadingItem();
            pending.DownloadBase.Id = "new-task";
            pending.DownloadBase.Name = "New download";
            state.AddDownloading(pending);
            Settle(window);
            AssertCounts(view, "1", "1");
            AssertVisibleItem<ViewDownloading>(view, "DownloadingList", pending);

            var finished = Finished("new-task");
            coordinator.Completion = finished;
            Assert.True(state.TryCountUnloadedCompletion());
            Assert.Empty(state.Downloaded);
            state.RemoveDownloading(pending);
            Settle(window);
            AssertCounts(view, "0", "2");
            var tabs = view.FindControl<ListBox>("NameLeftTabHeaders")!;
            var historyTab = Assert.IsType<ListBoxItem>(tabs.ContainerFromIndex(1));
            var blank = historyTab.TranslatePoint(new Point(10, 10), window)!.Value;
            window.MouseDown(blank, MouseButton.Left);
            window.MouseUp(blank, MouseButton.Left);
            Settle(window);
            Assert.Equal(1, viewModel.SelectTabId);
            Assert.True(state.IsDownloadedHistoryLoaded);
            foreach (var size in new[] { new Size(798, 518), new Size(960, 1000), new Size(1920, 1080), new Size(800, 550) })
            {
                window.Width = size.Width;
                window.Height = size.Height;
                Settle(window);
                AssertCounts(view, "0", "2");
                AssertVisibleItem<ViewDownloadFinished>(view, "DownloadedList", finished);
            }
            AssertHistoryPrefetch(window, view, state, coordinator, finished);

            using var preparationGate = new SemaphoreSlim(1, 1);
            var batches = Enumerable.Range(1, 60).Select(i => new ContentDownloadBatch(
                $"Preparation {i}", new AvaloniaUiDispatcher(), _ => { },
                new CancellationTokenSource(), preparationGate)).ToArray();
            try
            {
                foreach (var batch in batches) viewModel.PreparationBatches.Add(batch);
                viewModel.ShowPreparationCommand.Execute(null);
                Settle(window);
                var preparation = view.FindControl<Grid>("PreparationPanel")!;
                var list = view.FindControl<ListBox>("PreparationList")!;
                Assert.True(preparation.IsEffectivelyVisible);
                Assert.False(view.FindControl<ContentControl>("DownloadRegion")!.IsEffectivelyVisible);
                Assert.Equal(60, list.ItemCount);
                Assert.True(list.Bounds.Height > 240);
                list.ScrollIntoView(batches[^1]);
                Settle(window);
                Assert.NotNull(list.ContainerFromItem(batches[^1]));
                tabs.SelectedIndex = 0;
                Settle(window);
                Assert.False(preparation.IsEffectivelyVisible);
                Assert.True(view.FindControl<ContentControl>("DownloadRegion")!.IsEffectivelyVisible);
            }
            finally
            {
                foreach (var batch in batches) batch.Release();
            }
        }
        finally
        {
            window.Close();
            application.Styles.Remove(fluent);
        }
    }

    private static void AssertHistoryPrefetch(
        Window window, ViewDownloadManager view, DownloadListState state, Coordinator coordinator, DownloadedItem selected)
    {
        var list = view.GetVisualDescendants().OfType<ListBox>().Single(list => list.Name == "DownloadedList");
        list.SelectedItem = selected;
        var rowHeight = list.ContainerFromItem(selected)!.Bounds.Height;
        var scroll = Assert.Single(list.GetVisualDescendants().OfType<ScrollViewer>());
        state.AppendDownloadedHistoryPage(HistoryRows(2, DownloadListState.HistoryPageSize - 2));
        state.HasMoreDownloadedHistory = true;
        Settle(window);
        AssertCounts(view, "0", "100+");

        void ScrollToRemaining(int rows)
        {
            scroll.Offset = new Vector(0, scroll.Extent.Height - scroll.Viewport.Height - rows * rowHeight);
            Settle(window);
        }

        ScrollToRemaining(21);
        Assert.Equal(0, coordinator.LoadMoreCalls);
        ScrollToRemaining(20);
        Assert.Equal(1, coordinator.LoadMoreCalls);
        AssertCounts(view, "0", "200+");
        Assert.Same(selected, list.SelectedItem);

        window.Height = 900;
        Settle(window);
        ScrollToRemaining(21);
        Assert.Equal(1, coordinator.LoadMoreCalls);
        ScrollToRemaining(20);
        AssertCounts(view, "0", "300");
        ScrollToRemaining(0);
        Assert.Equal(2, coordinator.LoadMoreCalls);
        Assert.Same(selected, list.SelectedItem);
    }

    private static DownloadedItem[] HistoryRows(int start, int count) =>
        Enumerable.Range(start, count).Select(index => Finished($"page-{index:D3}")).ToArray();

    private static DownloadedItem Finished(string id)
    {
        var item = new DownloadedItem { Downloaded = new DownKyi.Models.Downloaded { FinishedTime = "2026-10-23 12:00:00" } };
        item.DownloadBase.Id = id;
        item.DownloadBase.Name = "Finished download";
        return item;
    }

    private static void AssertVisibleItem<T>(Control root, string listName, object item) where T : Control
    {
        var view = Assert.Single(root.GetVisualDescendants().OfType<T>());
        var list = view.FindControl<ListBox>(listName)!;
        Assert.True(list.IsEffectivelyVisible);
        Assert.Contains(item, list.Items);
        Assert.NotNull(list.ContainerFromItem(item));
        Assert.False(view.FindControl<StackPanel>("DownloadEmptyState")!.IsVisible);
    }

    private static void AssertCounts(Control root, string queue, string history)
    {
        var texts = root.GetVisualDescendants().OfType<TextBlock>().ToArray();
        Assert.Equal(queue, Assert.Single(texts, t => t.Name == "DownloadQueueCount" && t.IsVisible).Text);
        Assert.Equal(history, Assert.Single(texts, t => t.Name == "DownloadHistoryCount" && t.IsVisible).Text);
    }

    private static void Settle(Window window)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private sealed class Coordinator(DownloadListState state) : IDownloadManagerCoordinator
    {
        public DownloadedItem? Completion { get; set; }

        public int LoadMoreCalls { get; private set; }

        public Task LoadMoreDownloadedHistoryAsync()
        {
            LoadMoreCalls++;
            state.AppendDownloadedHistoryPage(HistoryRows(state.Downloaded.Count, DownloadListState.HistoryPageSize));
            state.HasMoreDownloadedHistory = LoadMoreCalls < 2;
            return Task.CompletedTask;
        }

        public Task LoadDownloadedCountAsync()
        {
            state.SetHistoryPreview(1);
            return Task.CompletedTask;
        }

        public Task LoadDownloadedHistoryAsync()
        {
            if (!state.IsDownloadedHistoryLoaded)
                state.ReplaceDownloadedHistoryPage([Finished("old-task"), Completion!], state.CaptureDownloadedIds());
            return Task.CompletedTask;
        }

        public Task PauseAllAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ResumeAllAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ToggleAsync(DownloadingItem item, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(DownloadingItem item, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAllAsync(IEnumerable<DownloadingItem> items, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ClearDownloadedAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RemoveDownloadedAsync(DownloadedItem item, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DownloadArtifactOpenResult> OpenVideoAsync(DownloadedItem item, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DownloadArtifactOpenResult> OpenFolderAsync(DownloadedItem item, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Notifications : IUserNotificationService
    {
        public event EventHandler<UserNotificationEventArgs>? NotificationRaised { add { } remove { } }
        public void Show(string message) => throw new NotSupportedException();
    }

    private sealed class Dialogs : IAppDialogService
    {
        public Task<AppDialogResult> ShowAsync(AppDialogRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
