using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DownKyi.Application.Desktop;
using DownKyi.Domain.Downloads;
using DownKyi.Infrastructure.Settings;
using DownKyi.Platform;
using DownKyi.Presentation;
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
    public async Task LargeQualityBatchVirtualizesAndKeepsSelectionsAcrossScrolling()
    {
        var application = DesktopTestResources.EnsureProductThemeResources();
        DesktopTestResources.EnsureDownloadProjectionResources();
        var fluent = new FluentTheme();
        application.Styles.Insert(0, fluent);
        var state = new DownloadListState();
        var coordinator = new Coordinator(state);
        using var settings = new SettingsStore(Path.Combine(Path.GetTempPath(), $"quality-large-{Guid.NewGuid():N}.json"));
        DesktopInteractionContext? interactions = null;
        using var navigation = new AvaloniaNavigationService(route => route switch
        {
            AppRoute.Downloading => new DownloadingViewModel(interactions!, state, coordinator, NullLogger<DownloadingViewModel>.Instance),
            AppRoute.DownloadFinished => new DownloadFinishedViewModel(interactions!, state, settings, coordinator, NullLogger<DownloadFinishedViewModel>.Instance),
            _ => throw new InvalidOperationException()
        }, action => action());
        interactions = new DesktopInteractionContext(new Notifications(), navigation, new Dialogs());
        using var viewModel = new DownloadManagerViewModel(interactions, state, coordinator, NullLogger<DownloadManagerViewModel>.Instance);
        using var gate = new SemaphoreSlim(1, 1);
        using var cancellation = new CancellationTokenSource();
        var batch = new ContentDownloadBatch("series", new AvaloniaUiDispatcher(), new QualityNotifications(), _ => { }, cancellation, gate);
        var requested = DownloadContentSelection.None with { Video = true };
        var conflict = new DownloadContentConflict(requested, new DownloadMediaCapabilities(DownloadMediaOutputModes.VideoOnly),
            requested, new DownloadQualitySubstitutions(new DownloadQualitySubstitution(127, "8K", 120, "4K"), null));
        var recommended = new VideoQuality { Quality = 120, QualityFormat = "4K", SelectedVideoCodec = "H.264/AVC" };
        var alternative = new VideoQuality { Quality = 80, QualityFormat = "1080P", SelectedVideoCodec = "H.264/AVC" };
        var prompt = DownloadContentConflictPrompt.QualitySubstitutionBatch(Enumerable.Range(1, 100)
            .Select(index => new DownloadContentConflictPromptItem("episode " + index.ToString(CultureInfo.InvariantCulture), conflict,
                [recommended, alternative], [], recommended)).ToArray());
        var view = new ViewDownloadManager { DataContext = viewModel };
        var window = new Window { Content = view, Width = 800, Height = 720 };
        try
        {
            viewModel.PreparationBatches.Add(batch);
            viewModel.ShowPreparationCommand.Execute(null);
            window.Show();
            await batch.EnterPreparationAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
            var pending = batch.WaitForUserAsync(DownloadContentConflictDialogContract.CreateRequest(prompt),
                _ => throw new InvalidOperationException("Unexpected modal dialog"), TestContext.Current.CancellationToken);
            Settle(window);
            var expander = Assert.Single(view.GetVisualDescendants().OfType<Expander>());
            expander.IsExpanded = true;
            Settle(window);
            var list = Assert.Single(view.GetVisualDescendants().OfType<ListBox>(),
                candidate => candidate.Name == "PreparationQualityItemsList");
            Assert.Equal(100, list.ItemCount);
            Assert.True(list.Bounds.Height <= 300);
            Assert.InRange(list.GetVisualDescendants().OfType<ListBoxItem>().Count(), 1, 99);
            var first = batch.QualityItems[0];
            var firstContainer = Assert.IsType<ListBoxItem>(list.ContainerFromItem(first));
            var selector = Assert.Single(firstContainer.GetVisualDescendants().OfType<ComboBox>(), combo => combo.IsEffectivelyVisible);
            selector.SelectedIndex = 1;
            Settle(window);
            list.ScrollIntoView(batch.QualityItems[^1]);
            Settle(window);
            Assert.NotNull(list.ContainerFromItem(batch.QualityItems[^1]));
            list.ScrollIntoView(first);
            Settle(window);
            var returned = Assert.IsType<ListBoxItem>(list.ContainerFromItem(first));
            var returnedSelector = Assert.Single(returned.GetVisualDescendants().OfType<ComboBox>(), combo => combo.IsEffectivelyVisible);
            Assert.Equal(80, first.SelectedVideo!.Video.Quality);
            Assert.Equal(1, returnedSelector.SelectedIndex);
            batch.ConfirmQualityCommand.Execute(null);
            await pending.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        }
        finally
        {
            batch.CancelCommand.Execute(null);
            batch.ExitPreparation();
            batch.Release();
            window.Close();
            application.Styles.Remove(fluent);
        }
    }

    [AvaloniaFact]
    public async Task MixedMissingAudioAndVideoFallbackRemainVisibleAndEditableInline()
    {
        var application = DesktopTestResources.EnsureProductThemeResources();
        DesktopTestResources.EnsureDownloadProjectionResources();
        var fluent = new FluentTheme();
        application.Styles.Insert(0, fluent);
        var state = new DownloadListState();
        var coordinator = new Coordinator(state);
        using var settings = new SettingsStore(Path.Combine(Path.GetTempPath(), $"quality-inline-{Guid.NewGuid():N}.json"));
        DesktopInteractionContext? interactions = null;
        using var navigation = new AvaloniaNavigationService(route => route switch
        {
            AppRoute.Downloading => new DownloadingViewModel(interactions!, state, coordinator, NullLogger<DownloadingViewModel>.Instance),
            AppRoute.DownloadFinished => new DownloadFinishedViewModel(interactions!, state, settings, coordinator, NullLogger<DownloadFinishedViewModel>.Instance),
            _ => throw new InvalidOperationException()
        }, action => action());
        interactions = new DesktopInteractionContext(new Notifications(), navigation, new Dialogs());
        using var viewModel = new DownloadManagerViewModel(interactions, state, coordinator, NullLogger<DownloadManagerViewModel>.Instance);
        using var gate = new SemaphoreSlim(1, 1);
        using var cancellation = new CancellationTokenSource();
        var batch = new ContentDownloadBatch("episode", new AvaloniaUiDispatcher(), new QualityNotifications(), _ => { },
            cancellation, gate);
        var requested = DownloadContentSelection.None with { Video = true, Audio = true };
        var conflict = new DownloadContentConflict(requested,
            new DownloadMediaCapabilities(DownloadMediaOutputModes.VideoOnly), requested with { Audio = false },
            new DownloadQualitySubstitutions(new DownloadQualitySubstitution(127, "8K", 120, "4K"), null));
        var recommended = new VideoQuality { Quality = 120, QualityFormat = "4K", SelectedVideoCodec = "H.264/AVC" };
        var alternative = new VideoQuality { Quality = 80, QualityFormat = "1080P", SelectedVideoCodec = "H.264/AVC" };
        var prompt = new DownloadContentConflictPrompt(new DownloadContentConflictPromptItem(
            "episode", conflict, [recommended, alternative], [], recommended));
        var view = new ViewDownloadManager { DataContext = viewModel };
        var window = new Window { Content = view, Width = 800, Height = 600 };
        Task<AppDialogResult>? pending = null;
        try
        {
            viewModel.PreparationBatches.Add(batch);
            viewModel.ShowPreparationCommand.Execute(null);
            window.Show();
            await batch.EnterPreparationAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
            pending = batch.WaitForUserAsync(DownloadContentConflictDialogContract.CreateRequest(prompt),
                _ => throw new InvalidOperationException("Unexpected modal dialog"), TestContext.Current.CancellationToken);
            Settle(window);

            Assert.True(batch.IsInlineQualityWaiting);
            var expander = Assert.Single(view.GetVisualDescendants().OfType<Expander>());
            Assert.False(expander.IsExpanded);
            Assert.NotEmpty(batch.SingleMissingContent);
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(),
                text => text.IsEffectivelyVisible && text.Text == batch.SingleMissingContent);
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<Button>(),
                button => ReferenceEquals(button.Command, batch.ResolveCommand) && button.IsEffectivelyVisible);

            expander.IsExpanded = true;
            Settle(window);
            var selector = Assert.Single(view.GetVisualDescendants().OfType<ComboBox>(), combo => combo.IsEffectivelyVisible);
            selector.SelectedIndex = 1;
            Settle(window);
            Assert.Equal(80, Assert.Single(batch.QualityItems).SelectedVideo!.Video.Quality);
            batch.ConfirmQualityCommand.Execute(null);
            var answer = await pending.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
            var decision = Assert.IsType<DownloadContentConflictDecision>(answer.Parameters[DownloadContentConflictDialogContract.DecisionParameter]);
            Assert.Equal(80, Assert.Single(decision.QualityChoices!).Video!.Quality);
        }
        finally
        {
            batch.CancelCommand.Execute(null);
            batch.ExitPreparation();
            batch.Release();
            window.Close();
            application.Styles.Remove(fluent);
        }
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
            Assert.True(state.IsDownloadedHistoryLoaded);
            AssertCounts(view, "0", "1");
            var pending = new DownloadingItem();
            pending.DownloadBase.Id = "new-task";
            pending.DownloadBase.Name = "New download";
            state.AddDownloading(pending);
            Settle(window);
            AssertCounts(view, "1", "1");
            AssertVisibleItem<ViewDownloading>(view, "DownloadingList", pending);

            var finished = Finished("new-task");
            state.AddDownloaded(finished);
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
            foreach (var size in new[] { new Size(798, 518), new Size(960, 1000), new Size(1920, 1080), new Size(800, 550) })
            {
                window.Width = size.Width;
                window.Height = size.Height;
                Settle(window);
                AssertCounts(view, "0", "2");
                AssertVisibleItem<ViewDownloadFinished>(view, "DownloadedList", finished);
            }
            state.HasMoreDownloadedHistory = true;
            Settle(window);
            AssertCounts(view, "0", "2+");
            var loadMore = view.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "NameLoadMoreHistory");
            Assert.True(loadMore.IsEffectivelyVisible);
            loadMore.Command!.Execute(null);
            Settle(window);
            AssertCounts(view, "0", "3");
            Assert.False(loadMore.IsVisible);

            using var preparationGate = new SemaphoreSlim(1, 1);
            var batches = Enumerable.Range(1, 60).Select(i => new ContentDownloadBatch(
                $"Preparation {i}", new AvaloniaUiDispatcher(), new Notifications(), _ => { },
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
        public Task LoadMoreDownloadedHistoryAsync()
        {
            state.AddDownloaded(Finished("next-page"));
            state.HasMoreDownloadedHistory = false;
            return Task.CompletedTask;
        }

        public Task LoadDownloadedHistoryAsync()
        {
            if (!state.IsDownloadedHistoryLoaded) { state.LoadDownloadedHistory([Finished("old-task")]); }
            return Task.CompletedTask;
        }

        public Task PauseAllAsync(IEnumerable<DownloadingItem> items, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ResumeAllAsync(IEnumerable<DownloadingItem> items, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ToggleAsync(DownloadingItem item, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(DownloadingItem item, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAllAsync(IEnumerable<DownloadingItem> items, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ClearDownloadedAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RemoveDownloadedAsync(DownloadedItem item, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DownloadArtifactOpenResult> OpenVideoAsync(DownloadedItem item, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DownloadArtifactOpenResult> OpenFolderAsync(DownloadedItem item, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class QualityNotifications : IUserNotificationService
    {
        public event EventHandler<UserNotificationEventArgs>? NotificationRaised { add { } remove { } }
        public void Show(string message) { }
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
