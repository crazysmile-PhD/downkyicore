using System.Collections.Generic;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DownKyi.Application.Desktop;
using DownKyi.Application.Media;
using DownKyi.Commands;
using DownKyi.CustomAction;
using DownKyi.Infrastructure.Settings;
using DownKyi.Platform;
using DownKyi.Presentation;
using DownKyi.Services;
using DownKyi.Services.Download;
using DownKyi.Services.Video;
using DownKyi.ViewModels;
using DownKyi.ViewModels.UiState;
using DownKyi.Views;
using Microsoft.Extensions.Logging.Abstractions;
using Interaction = Avalonia.Xaml.Interactivity.Interaction;

namespace DownKyi.Desktop.Tests;

public sealed class VideoDetailCommandStateTests
{
    [AvaloniaFact]
    public async Task ClipboardDuplicateKeepsTheActiveVideoAndDoesNotGrowNavigationHistory()
    {
        EnsureProductLanguageResources();
        var token = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), $"downkyi-video-navigation-{Guid.NewGuid():N}.json");
        try
        {
            using var settings = new SettingsStore(path);
            var loads = new List<Task>();
            using var navigation = new AvaloniaNavigationService(route =>
            {
                Assert.Equal(AppRoute.VideoDetail, route);
                var workflow = new VideoDetailWorkflowCoordinatorStub
                {
                    DetailResult = VideoDetailParseResult.From(new VideoInfoView(),
                        [new VideoSection { VideoPages = [new VideoPage { Cid = 1 }] }])
                };
                var page = new VideoDetailViewModel(new DesktopInteractionContextStub(),
                    new ClipboardServiceStub(), settings, workflow, new VideoDetailDownloadCoordinatorStub(),
                    NullLogger<VideoDetailViewModel>.Instance);
                loads.Add(WaitUntilExecutableAfterDisabled(page.InputCommand));
                return page;
            }, static action => action());
            var search = new SearchService(settings, navigation);
            const string input = "BV17x411w7KC";
            Assert.True(search.BiliInput(input, AppRoute.Index));
            await Assert.Single(loads).WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(true);
            var first = Assert.IsType<VideoDetailViewModel>(navigation.GetActiveView(AppNavigationRegion.Main));
            Assert.NotNull(first.UiState.VideoInfoView);

            Assert.True(search.BiliInput(input, AppRoute.Index, suppressDuplicateVideoNavigation: true));
            Assert.Same(first, navigation.GetActiveView(AppNavigationRegion.Main));
            Assert.False(navigation.CanGoBack(AppNavigationRegion.Main));
            await Assert.Single(loads).ConfigureAwait(true);

            Assert.True(search.BiliInput(input, AppRoute.Index));
            await loads[1].WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(true);
            var manual = navigation.GetActiveView(AppNavigationRegion.Main);
            Assert.NotSame(first, manual);
            Assert.True(search.BiliInput("BV1G1421D7mL", AppRoute.Index, suppressDuplicateVideoNavigation: true));
            await loads[2].WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(true);
            Assert.NotSame(manual, navigation.GetActiveView(AppNavigationRegion.Main));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [AvaloniaFact]
    public async Task SubmittedDownloadReleasesVideoPageForAnotherTask()
    {
        EnsureProductLanguageResources();
        using var settings = new SettingsStore(Path.Combine(
            Path.GetTempPath(), $"downkyi-video-submit-{Guid.NewGuid():N}.json"));
        using var workflow = new VideoDetailWorkflowCoordinatorStub();
        var coordinator = new VideoDetailDownloadCoordinatorStub { Result = DownloadAddResult.Submitted };
        using var viewModel = new VideoDetailViewModel(
            new DesktopInteractionContextStub(), new ClipboardServiceStub(), settings, workflow,
            coordinator, NullLogger<VideoDetailViewModel>.Instance);
        viewModel.UiState.VideoInfoView = new VideoInfoView { Title = "first" };
        viewModel.VideoSections.Add(new VideoSection { VideoPages = [new VideoPage { IsSelected = true }] });

        var first = WaitUntilExecutableAfterDisabled(viewModel.AddToDownloadCommand);
        viewModel.AddToDownloadCommand.Execute(null);
        await first.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.True(viewModel.InputCommand.CanExecute(null));

        var second = WaitUntilExecutableAfterDisabled(viewModel.AddToDownloadCommand);
        viewModel.AddToDownloadCommand.Execute(null);
        await second.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.Equal(2, coordinator.AddRequestCount);
    }

    [AvaloniaFact]
    public void SelectionCommandsOnlyAddOrRemoveRowsWhoseSelectionChanged()
    {
        AssertIncrementalSelectionCommands(64);
        AssertIncrementalSelectionCommands(256);
    }

    private static void AssertIncrementalSelectionCommands(int count)
    {
        var pages = Enumerable.Range(1, count)
            .Select(index => new VideoPage { Cid = index, Name = $"Page {index}" }).ToArray();
        using var fixture = new SelectionFixture(pages);
        var added = new List<VideoPage>();
        var removed = new List<VideoPage>();
        fixture.Grid.SelectionChanged += (_, args) =>
        {
            added.AddRange(args.AddedItems.Cast<VideoPage>());
            removed.AddRange(args.RemovedItems.Cast<VideoPage>());
        };

        fixture.ViewModel.UiState.IsSelectAll = true;
        fixture.ViewModel.SelectAllCommand.Execute(null);

        Assert.Equal(pages, added);
        Assert.Empty(removed);
        Assert.Equal(count, fixture.Grid.SelectedItems.Count);
        Assert.All(pages, page => Assert.True(page.IsSelected));
        Assert.True(fixture.ViewModel.UiState.IsSelectAll);

        added.Clear();
        pages[count / 2].IsSelected = false;

        Assert.Empty(added);
        Assert.Same(pages[count / 2], Assert.Single(removed));
        Assert.Equal(count - 1, fixture.Grid.SelectedItems.Count);
        Assert.False(fixture.ViewModel.UiState.IsSelectAll);

        removed.Clear();
        fixture.ViewModel.ClearSelectionCommand.Execute(null);

        Assert.Empty(added);
        Assert.Equal(count - 1, removed.Count);
        Assert.Empty(fixture.Grid.SelectedItems);
        Assert.All(pages, page => Assert.False(page.IsSelected));
        Assert.False(fixture.ViewModel.UiState.IsSelectAll);
    }

    [AvaloniaFact]
    public void FilteredAndOtherSectionSelectionsSurviveVisibleCommandsAndGridSelection()
    {
        var first = new VideoPage { Cid = 1, Name = "Alpha", IsSelected = true };
        var second = new VideoPage { Cid = 2, Name = "Beta" };
        var third = new VideoPage { Cid = 3, Name = "Gamma", IsSelected = true };
        using var fixture = new SelectionFixture([first, second, third]);
        var other = new VideoPage { Cid = 4, Name = "Other", IsSelected = true };
        var otherSection = new VideoSection { VideoPages = new[] { other } };
        fixture.ViewModel.VideoSections.Add(otherSection);
        var search = new VideoSearchState();
        search.Reset(fixture.ViewModel.VideoSections);

        search.Apply("Beta");
        fixture.ShowPages(fixture.Section.VideoPages);
        Assert.Empty(fixture.Grid.SelectedItems);
        fixture.ViewModel.UiState.IsSelectAll = true;
        fixture.ViewModel.SelectAllCommand.Execute(null);
        Assert.Same(second, Assert.Single(fixture.Grid.SelectedItems.Cast<VideoPage>()));
        Assert.True(first.IsSelected);
        Assert.True(third.IsSelected);
        Assert.True(other.IsSelected);

        fixture.ViewModel.ClearSelectionCommand.Execute(null);
        Assert.False(second.IsSelected);
        Assert.True(first.IsSelected);
        Assert.True(third.IsSelected);
        Assert.True(other.IsSelected);

        search.Apply(string.Empty);
        fixture.ShowPages(fixture.Section.VideoPages);
        Assert.Equal(new[] { first, third }, fixture.Grid.SelectedItems.Cast<VideoPage>());
        fixture.Grid.SelectedItems.Add(second);
        Assert.True(second.IsSelected);
        Assert.True(fixture.ViewModel.UiState.IsSelectAll);
        fixture.Grid.SelectedItems.Remove(first);
        Assert.False(first.IsSelected);
        Assert.True(second.IsSelected);
        Assert.True(third.IsSelected);
        Assert.False(fixture.ViewModel.UiState.IsSelectAll);

        fixture.Section.IsSelected = false;
        otherSection.IsSelected = true;
        fixture.ShowPages(otherSection.VideoPages);
        fixture.ViewModel.ClearSelectionCommand.Execute(null);
        Assert.False(other.IsSelected);
        Assert.True(second.IsSelected);
        Assert.True(third.IsSelected);

        fixture.Section.IsSelected = true;
        otherSection.IsSelected = false;
        fixture.ShowPages(fixture.Section.VideoPages);
        Assert.Equal(new[] { second, third }, fixture.Grid.SelectedItems.Cast<VideoPage>());
        fixture.DetachSelection();
        second.IsSelected = false;
        Assert.Equal(new[] { second, third }, fixture.Grid.SelectedItems.Cast<VideoPage>());
    }

    [AvaloniaFact]
    public void ResizingKeepsVideoSelectionAndActionsAccessible()
    {
        var application = DesktopTestResources.EnsureProductThemeResources();
        var fluentTheme = new FluentTheme();
        var gridStyles = new StyleInclude(new Uri("avares://DownKyi.Desktop.Tests/"))
        {
            Source = new Uri("avares://Avalonia.Controls.DataGrid/Themes/Fluent.xaml")
        };
        application.Styles.Insert(0, fluentTheme);
        application.Styles.Insert(1, gridStyles);
        using var settings = new SettingsStore(Path.Combine(Path.GetTempPath(), $"video-resize-{Guid.NewGuid():N}.json"));
        using var workflow = new VideoDetailWorkflowCoordinatorStub();
        using var viewModel = new VideoDetailViewModel(
            new DesktopInteractionContextStub(), new ClipboardServiceStub(), settings, workflow,
            new VideoDetailDownloadCoordinatorStub(), NullLogger<VideoDetailViewModel>.Instance);
        viewModel.UiState.VideoInfoView = new VideoInfoView
        {
            Title = string.Concat(Enumerable.Repeat("很长的影片标题与布局检查", 8)),
            Description = string.Join(Environment.NewLine, Enumerable.Repeat("长简介仍然可以滚动阅读。", 40)),
            UpName = "作者名称",
            VideoZone = "知识 · 设计",
            CreateTime = "2026-10-23"
        };
        var pages = Enumerable.Range(1, 80).Select(i => new VideoPage { Order = i, Cid = i, Name = $"影片 {i}", Duration = "24:30" }).ToList();
        viewModel.VideoSections.Add(new VideoSection { Title = "第一季", IsSelected = true, VideoPages = pages });
        viewModel.VideoSections.Add(new VideoSection { Title = "第二季", VideoPages = [] });
        viewModel.UiState.DisplayState = VideoDetailDisplayState.Content;
        var view = new ViewVideoDetail { DataContext = viewModel };
        var window = new Window { Content = view, Width = 1440, Height = 900 };
        try
        {
            window.Show();
            window.UpdateLayout();
            var input = view.GetVisualDescendants().OfType<TextBox>().Single(x => x.Name == "DetailInput");
            input.Text = "BV17x411w7KC";
            Assert.True(input.Focus());
            var grid = view.GetVisualDescendants().OfType<DataGrid>().Single();
            grid.SelectedItem = pages[2];
            foreach (var size in new[] { new Size(798, 518), new Size(800, 550), new Size(960, 1000), new Size(1179, 700), new Size(1180, 700), new Size(1920, 1080), new Size(800, 550) })
            {
                window.Width = size.Width;
                window.Height = size.Height;
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.True(input.IsFocused);
                Assert.Equal("BV17x411w7KC", viewModel.UiState.InputText);
                Assert.True(pages[2].IsSelected);
                Assert.True(viewModel.VideoSections[0].IsSelected);
                Assert.True(grid.Bounds.Height >= 130);
                Assert.True(grid.Bounds.Width >= 500);
                Assert.True(input.Bounds.Width >= 250);
                var summary = view.FindControl<VideoDetailSummaryView>("DetailSummary")!;
                var workspace = view.FindControl<Grid>("DetailWorkspace")!;
                Assert.True(summary.Bounds.Right <= workspace.Bounds.Left || summary.Bounds.Bottom <= workspace.Bounds.Top);
                foreach (var control in view.GetVisualDescendants().OfType<Control>().Where(c => c is Button or TextBox))
                {
                    var point = control.TranslatePoint(default, view)!.Value;
                    Assert.InRange(point.X, -0.5, view.Bounds.Width - control.Bounds.Width + 0.5);
                }
                var actions = view.FindControl<VideoDetailActionsView>("DetailActions")!;
                var bottom = actions.TranslatePoint(new Point(0, actions.Bounds.Height), view)!.Value.Y;
                Assert.True(bottom <= view.Bounds.Height);
            }
            viewModel.UiState.DisplayState = VideoDetailDisplayState.Busy;
            window.UpdateLayout();
            var parse = view.GetVisualDescendants().OfType<Button>().Single(x => x.Name == "DetailParseButton");
            Assert.False(parse.IsEffectivelyEnabled);
            viewModel.UiState.DisplayState = VideoDetailDisplayState.Content;
            window.UpdateLayout();
            Assert.True(parse.IsEffectivelyEnabled);
        }
        finally
        {
            window.Close();
            application.Styles.Remove(gridStyles);
            application.Styles.Remove(fluentTheme);
        }
    }

    [AvaloniaFact]
    public async Task InputChangesCommandAvailabilityOnlyAtOperationBoundariesAndClearsOldSectionsOnce()
    {
        EnsureProductLanguageResources();
        using var settings = new SettingsStore(Path.Combine(
            Path.GetTempPath(), $"downkyi-input-state-{Guid.NewGuid():N}.json"));
        using var workflow = new VideoDetailWorkflowCoordinatorStub();
        using var viewModel = new VideoDetailViewModel(
            new DesktopInteractionContextStub(), new ClipboardServiceStub(), settings, workflow,
            new VideoDetailDownloadCoordinatorStub(), NullLogger<VideoDetailViewModel>.Instance);
        var inputAvailability = new List<bool>();
        var addAvailability = new List<bool>();
        var resetCount = 0;
        viewModel.VideoSections.Add(new VideoSection());
        viewModel.VideoSections.CollectionChanged += (_, _) => resetCount++;
        viewModel.InputCommand.CanExecuteChanged += (_, _) => inputAvailability.Add(viewModel.InputCommand.CanExecute(null));
        viewModel.AddToDownloadCommand.CanExecuteChanged += (_, _) => addAvailability.Add(viewModel.AddToDownloadCommand.CanExecute(null));

        var completion = WaitUntilExecutableAfterDisabled(viewModel.InputCommand);
        viewModel.InputCommand.Execute(new BilibiliBvidInput("BV17x411w7KC"));
        await completion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.Equal([false, true], inputAvailability);
        Assert.Equal([false, true], addAvailability);
        Assert.Equal(1, resetCount);
        Assert.Empty(viewModel.VideoSections);
        Assert.Equal(VideoDetailDisplayState.Empty, viewModel.UiState.DisplayState);
        Assert.Equal(VideoDetailOperationStatus.Error, viewModel.UiState.OperationStatus);

        var busyChanges = 0;
        var offThreadChanges = 0;
        viewModel.UiState.InputText = " ";
        viewModel.UiState.IsBusyChanged += () => busyChanges++;
        void CheckThread(object? sender, EventArgs e)
        {
            if (!Dispatcher.UIThread.CheckAccess()) Interlocked.Increment(ref offThreadChanges);
        }

        viewModel.UiState.PropertyChanged += CheckThread;
        viewModel.InputCommand.CanExecuteChanged += CheckThread;
        viewModel.AddToDownloadCommand.CanExecuteChanged += CheckThread;
        completion = WaitUntilExecutableAfterDisabled(viewModel.InputCommand);
        await Task.Run(() => viewModel.InputCommand.Execute(null), TestContext.Current.CancellationToken).ConfigureAwait(true);
        await completion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.Equal(0, offThreadChanges);
        Assert.Equal(0, busyChanges);
        Assert.Equal(1, resetCount);
        Assert.Equal(VideoDetailDisplayState.Idle, viewModel.UiState.DisplayState);
        Assert.False(viewModel.UiState.IsOperationStatusVisible);
    }

    [AvaloniaFact]
    public async Task SharedMediaLoadsAndInvalidInputPreservesTheLoadedSelection()
    {
        EnsureProductLanguageResources();
        using var settings = new SettingsStore(Path.Combine(
            Path.GetTempPath(), $"downkyi-shared-input-{Guid.NewGuid():N}.json"));
        var page = new VideoPage { Bvid = "BV1G1421D7mL" };
        var section = new VideoSection { VideoPages = [page] };
        var info = new VideoInfoView();
        using var workflow = new VideoDetailWorkflowCoordinatorStub
        {
            DetailResult = VideoDetailParseResult.From(info, [section])
        };
        using var viewModel = new VideoDetailViewModel(
            new DesktopInteractionContextStub(), new ClipboardServiceStub(), settings, workflow,
            new VideoDetailDownloadCoordinatorStub(), NullLogger<VideoDetailViewModel>.Instance);
        var completion = WaitUntilExecutableAfterDisabled(viewModel.InputCommand);
        const string address = "https://www.bilibili.com/video/BV1G1421D7mL";
        viewModel.UiState.InputText = "【标题】" + address;
        viewModel.InputCommand.Execute(null);
        await completion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.Equal(address, viewModel.UiState.InputText);
        Assert.Equal(new BilibiliBvidInput(page.Bvid), workflow.CurrentInput);

        completion = WaitUntilExecutableAfterDisabled(viewModel.InputCommand);
        const string invalid = "分享 https://www.bilibili.com.invalid/video/BV1G1421D7mL";
        viewModel.UiState.InputText = invalid;
        viewModel.InputCommand.Execute(null);
        await completion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.Equal(1, workflow.OperationStartCount);
        Assert.Equal(invalid, viewModel.UiState.InputText);
        Assert.Equal(VideoDetailOperationStatus.Error, viewModel.UiState.OperationStatus);
        Assert.Equal(VideoDetailDisplayState.Content, viewModel.UiState.DisplayState);
        Assert.Same(info, viewModel.UiState.VideoInfoView);
        Assert.Same(section, Assert.Single(viewModel.VideoSections));
        Assert.Same(page, viewModel.UiState.SelectedVideoPage);
        Assert.True(page.IsSelected);
    }

    [AvaloniaFact]
    public async Task RefreshKeepsOnlyMatchingPagesAndANewPageRequestReplacesTheSelection()
    {
        EnsureProductLanguageResources();
        using var settings = new SettingsStore(Path.Combine(
            Path.GetTempPath(), $"downkyi-refresh-{Guid.NewGuid():N}.json"));
        using var workflow = new VideoDetailWorkflowCoordinatorStub();
        using var viewModel = new VideoDetailViewModel(
            new DesktopInteractionContextStub(), new ClipboardServiceStub(), settings, workflow,
            new VideoDetailDownloadCoordinatorStub(), NullLogger<VideoDetailViewModel>.Instance);
        const string bvid = "BV17x411w7KC";
        const string address = "https://www.bilibili.com/video/" + bvid;

        async Task LoadAsync(string text, params VideoPage[] pages)
        {
            workflow.DetailResult = VideoDetailParseResult.From(new VideoInfoView(),
                [new VideoSection { IsSelected = true, VideoPages = pages }]);
            var completion = WaitUntilExecutableAfterDisabled(viewModel.InputCommand);
            viewModel.UiState.InputText = text;
            viewModel.InputCommand.Execute(null);
            await completion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        }

        var first = new VideoPage { Bvid = bvid, Cid = 101, Page = 1 };
        var second = new VideoPage { Bvid = bvid, Cid = 102, Page = 2, Name = "Second" };
        await LoadAsync(address, first, second).ConfigureAwait(true);
        Assert.True(first.IsSelected);
        second.IsSelected = true;
        workflow.ApplySearch("Second");
        Assert.Same(second, Assert.Single(viewModel.VideoSections[0].VideoPages));
        await LoadAsync("garbage").ConfigureAwait(true);

        var added = new VideoPage { Bvid = bvid, Cid = 103, Page = 1 };
        var refreshedSecond = new VideoPage { Bvid = bvid, Cid = 102, Page = 2 };
        var refreshedFirst = new VideoPage { Bvid = bvid, Cid = 101, Page = 3 };
        await LoadAsync("【标题】" + address, added, refreshedSecond, refreshedFirst).ConfigureAwait(true);
        Assert.Equal(2, workflow.OperationStartCount);
        Assert.False(added.IsSelected);
        Assert.True(refreshedFirst.IsSelected);
        Assert.True(refreshedSecond.IsSelected);

        var target = new VideoPage { Bvid = bvid, Cid = 102, Page = 2 };
        var other = new VideoPage { Bvid = bvid, Cid = 101, Page = 1 };
        await LoadAsync(address + "?p=2", other, target).ConfigureAwait(true);
        Assert.Same(target, viewModel.UiState.SelectedVideoPage);
        Assert.False(other.IsSelected);
        Assert.True(target.IsSelected);

        var missing = new VideoPage { Bvid = bvid, Cid = 102, Page = 2 };
        await LoadAsync(address + "?p=4", missing).ConfigureAwait(true);
        Assert.False(missing.IsSelected);
        Assert.Null(viewModel.UiState.SelectedVideoPage);

        var different = new VideoPage { Bvid = "BV1G1421D7mL", Cid = 201, Page = 1 };
        await LoadAsync(different.Bvid, missing, different).ConfigureAwait(true);
        Assert.False(missing.IsSelected);
        Assert.True(different.IsSelected);
    }

    [AvaloniaFact]
    public void BusyRecoveryInvalidatesEveryBusyDependentCommand()
    {
        DesktopTestResources.EnsureProductThemeResources();
        var settingsPath = Path.Combine(
            Path.GetTempPath(),
            $"downkyi-video-detail-command-{Guid.NewGuid():N}.json");
        using var settings = new SettingsStore(settingsPath);
        using var workflow = new VideoDetailWorkflowCoordinatorStub();
        using var viewModel = new VideoDetailViewModel(
            new DesktopInteractionContextStub(),
            new ClipboardServiceStub(),
            settings,
            workflow,
            new VideoDetailDownloadCoordinatorStub(),
            NullLogger<VideoDetailViewModel>.Instance);
        var commands = new[]
        {
            viewModel.InputCommand,
            viewModel.AddToDownloadCommand
        };
        var invalidationCounts = commands.ToDictionary(command => command, _ => 0);
        foreach (var command in commands)
        {
            command.CanExecuteChanged += (_, _) => invalidationCounts[command]++;
        }

        foreach (var recoveryState in new[]
        {
            VideoDetailDisplayState.Content,
            VideoDetailDisplayState.Idle,
            VideoDetailDisplayState.Empty
        })
        {
            viewModel.UiState.DisplayState = VideoDetailDisplayState.Busy;

            Assert.All(commands, command => Assert.False(command.CanExecute(null)));

            viewModel.UiState.DisplayState = recoveryState;

            Assert.False(viewModel.UiState.IsBusy);
            Assert.All(commands, command => Assert.True(command.CanExecute(null)));
        }

        Assert.All(commands, command => Assert.Equal(6, invalidationCounts[command]));
    }

    [AvaloniaFact]
    public void BusyToContentUpdatesAvaloniaActionButtons()
    {
        DesktopTestResources.EnsureProductThemeResources();
        var settingsPath = Path.Combine(
            Path.GetTempPath(),
            $"downkyi-video-detail-buttons-{Guid.NewGuid():N}.json");
        using var settings = new SettingsStore(settingsPath);
        using var workflow = new VideoDetailWorkflowCoordinatorStub();
        using var viewModel = new VideoDetailViewModel(
            new DesktopInteractionContextStub(),
            new ClipboardServiceStub(),
            settings,
            workflow,
            new VideoDetailDownloadCoordinatorStub(),
            NullLogger<VideoDetailViewModel>.Instance);
        var view = new VideoDetailActionsView { DataContext = viewModel };
        var window = new Window { Content = view };

        try
        {
            window.Show();
            window.UpdateLayout();
            var buttons = view
                .GetVisualDescendants()
                .OfType<Button>()
                .Where(button => ReferenceEquals(button.Command, viewModel.AddToDownloadCommand))
                .ToArray();
            Assert.Single(buttons);

            viewModel.UiState.DisplayState = VideoDetailDisplayState.Busy;
            window.UpdateLayout();
            Assert.All(buttons, button => Assert.False(button.IsEffectivelyEnabled));

            viewModel.UiState.DisplayState = VideoDetailDisplayState.Content;
            window.UpdateLayout();
            Assert.All(buttons, button => Assert.True(button.IsEffectivelyEnabled));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task NavigatingToDownloadsWhileAddIsPendingKeepsTheOperationAlive()
    {
        EnsureProductLanguageResources();
        using var settings = new SettingsStore(Path.Combine(Path.GetTempPath(), $"download-navigation-{Guid.NewGuid():N}.json"));
        using var workflow = new VideoDetailWorkflowCoordinatorStub();
        var coordinator = new VideoDetailDownloadCoordinatorStub { WaitForRelease = true };
        VideoDetailViewModel? viewModel = null;
        using var navigation = new AvaloniaNavigationService(
            route => route == AppRoute.VideoDetail ? viewModel! : new object(), action => action());
        var interactions = new DesktopInteractionContextStub { Navigation = navigation };
        using var ownedViewModel = viewModel = new VideoDetailViewModel(interactions,
            new ClipboardServiceStub(), settings, workflow, coordinator, NullLogger<VideoDetailViewModel>.Instance);
        navigation.Navigate(new AppNavigationRequest(AppRoute.VideoDetail));
        viewModel.UiState.VideoInfoView = new VideoInfoView();
        var completion = WaitUntilExecutableAfterDisabled(viewModel.AddToDownloadCommand);
        viewModel.AddToDownloadCommand.Execute(null);
        await coordinator.AddRequested.Task.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        viewModel.DownloadManagerCommand.Execute(null);
        Assert.NotSame(viewModel, navigation.GetActiveView(AppNavigationRegion.Main));
        Assert.True(navigation.CanGoBack(AppNavigationRegion.Main));
        coordinator.ReleaseAdd();
        await completion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.Equal(VideoDetailOperationStatus.Success, viewModel.UiState.OperationStatus);
        Assert.Equal(1, coordinator.AddRequestCount);
    }

    [AvaloniaFact]
    public async Task DisposedVideoPageIgnoresLateDownloadCompletion()
    {
        EnsureProductLanguageResources();
        using var settings = new SettingsStore(Path.Combine(
            Path.GetTempPath(), $"downkyi-late-completion-{Guid.NewGuid():N}.json"));
        using var workflow = new VideoDetailWorkflowCoordinatorStub();
        var coordinator = new VideoDetailDownloadCoordinatorStub { WaitForRelease = true };
        var interactions = new DesktopInteractionContextStub();
        using var viewModel = new VideoDetailViewModel(interactions, new ClipboardServiceStub(), settings,
            workflow, coordinator, NullLogger<VideoDetailViewModel>.Instance);
        viewModel.UiState.VideoInfoView = new VideoInfoView();
        var completion = WaitUntilExecutableAfterDisabled(viewModel.AddToDownloadCommand);
        viewModel.AddToDownloadCommand.Execute(null);
        await coordinator.AddRequested.Task.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        viewModel.Dispose();
        var changes = 0;
        viewModel.UiState.PropertyChanged += (_, _) => changes++;
        coordinator.ReleaseAdd();
        await completion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.Equal(0, changes);
        Assert.Empty(interactions.RecordedNotifications.Messages);
    }

    [AvaloniaFact]
    public async Task CanceledDownloadSelectionIsNotReportedAsAServiceFailure()
    {
        EnsureProductLanguageResources();
        var settingsPath = Path.Combine(
            Path.GetTempPath(),
            $"downkyi-video-detail-canceled-add-{Guid.NewGuid():N}.json");
        using var settings = new SettingsStore(settingsPath);
        using var workflow = new VideoDetailWorkflowCoordinatorStub();
        var interactions = new DesktopInteractionContextStub();
        var downloadCoordinator = new VideoDetailDownloadCoordinatorStub
        {
            Result = DownloadAddResult.Stopped(
                DownloadAddOutcome.Canceled,
                DownloadAddStopReason.SelectionCanceled)
        };
        using var viewModel = new VideoDetailViewModel(
            interactions,
            new ClipboardServiceStub(),
            settings,
            workflow,
            downloadCoordinator,
            NullLogger<VideoDetailViewModel>.Instance);
        viewModel.UiState.VideoInfoView = new DownKyi.Presentation.VideoInfoView();
        var completion = WaitUntilExecutableAfterDisabled(viewModel.AddToDownloadCommand);

        viewModel.AddToDownloadCommand.Execute(null);
        await completion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.Equal(VideoDetailOperationStatus.Canceled, viewModel.UiState.OperationStatus);
        Assert.Equal("已取消新增下载任务。", viewModel.UiState.OperationStatusText);
        Assert.Equal(["已取消新增下载任务。"], interactions.RecordedNotifications.Messages);
    }

    [AvaloniaFact]
    public async Task DownloadFailureSettlesRunningStatus()
    {
        EnsureProductLanguageResources();
        var settingsPath = Path.Combine(
            Path.GetTempPath(),
            $"downkyi-video-detail-failed-add-{Guid.NewGuid():N}.json");
        using var settings = new SettingsStore(settingsPath);
        using var workflow = new VideoDetailWorkflowCoordinatorStub();
        var downloadCoordinator = new VideoDetailDownloadCoordinatorStub
        {
            Exception = new HttpRequestException("prepare failed")
        };
        using var viewModel = new VideoDetailViewModel(
            new DesktopInteractionContextStub(),
            new ClipboardServiceStub(),
            settings,
            workflow,
            downloadCoordinator,
            NullLogger<VideoDetailViewModel>.Instance);
        viewModel.UiState.VideoInfoView = new DownKyi.Presentation.VideoInfoView();
        var completion = WaitUntilExecutableAfterDisabled(viewModel.AddToDownloadCommand);

        viewModel.AddToDownloadCommand.Execute(null);
        await completion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.Equal(VideoDetailOperationStatus.Error, viewModel.UiState.OperationStatus);
        Assert.Equal("prepare failed", viewModel.UiState.OperationStatusText);
        Assert.NotEqual(VideoDetailOperationStatus.Running, viewModel.UiState.OperationStatus);
    }

    [AvaloniaFact]
    public async Task UnrelatedCancellationIsNotReportedAsTheCurrentOperationBeingCanceled()
    {
        EnsureProductLanguageResources();
        var settingsPath = Path.Combine(
            Path.GetTempPath(),
            $"downkyi-video-detail-unrelated-cancel-{Guid.NewGuid():N}.json");
        using var settings = new SettingsStore(settingsPath);
        using var workflow = new VideoDetailWorkflowCoordinatorStub();
        using var unrelatedCancellation = new CancellationTokenSource();
        await unrelatedCancellation.CancelAsync().ConfigureAwait(true);
        var downloadCoordinator = new VideoDetailDownloadCoordinatorStub
        {
            Exception = new OperationCanceledException(unrelatedCancellation.Token)
        };
        using var viewModel = new VideoDetailViewModel(
            new DesktopInteractionContextStub(),
            new ClipboardServiceStub(),
            settings,
            workflow,
            downloadCoordinator,
            NullLogger<VideoDetailViewModel>.Instance);
        viewModel.UiState.VideoInfoView = new DownKyi.Presentation.VideoInfoView();
        var completion = WaitUntilExecutableAfterDisabled(viewModel.AddToDownloadCommand);

        viewModel.AddToDownloadCommand.Execute(null);
        await completion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.Equal(VideoDetailOperationStatus.Error, viewModel.UiState.OperationStatus);
        Assert.Equal("操作失败，请查看日志。", viewModel.UiState.OperationStatusText);
    }

    [AvaloniaFact]
    public async Task CancellationAfterSubmissionKeepsTheRecordedCounts()
    {
        EnsureProductLanguageResources();
        var settingsPath = Path.Combine(
            Path.GetTempPath(),
            $"downkyi-video-detail-partial-cancel-{Guid.NewGuid():N}.json");
        using var settings = new SettingsStore(settingsPath);
        using var workflow = new VideoDetailWorkflowCoordinatorStub();
        var interactions = new DesktopInteractionContextStub();
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync().ConfigureAwait(true);
        var result = DownloadAddResult.CanceledWithProgress(1, 0, 0, 0);
        var downloadCoordinator = new VideoDetailDownloadCoordinatorStub
        {
            Exception = new DownloadAddCanceledException(
                result,
                new OperationCanceledException(canceled.Token),
                canceled.Token)
        };
        using var viewModel = new VideoDetailViewModel(
            interactions,
            new ClipboardServiceStub(),
            settings,
            workflow,
            downloadCoordinator,
            NullLogger<VideoDetailViewModel>.Instance);
        viewModel.UiState.VideoInfoView = new DownKyi.Presentation.VideoInfoView();
        var completion = WaitUntilExecutableAfterDisabled(viewModel.AddToDownloadCommand);

        viewModel.AddToDownloadCommand.Execute(null);
        await completion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.Equal(VideoDetailOperationStatus.Canceled, viewModel.UiState.OperationStatus);
        Assert.Contains("成功添加了1项", viewModel.UiState.OperationStatusText, StringComparison.Ordinal);
        Assert.Contains("操作随后取消", viewModel.UiState.OperationStatusText, StringComparison.Ordinal);
        Assert.Equal([viewModel.UiState.OperationStatusText], interactions.RecordedNotifications.Messages);
    }

    [AvaloniaFact]
    public async Task DuplicateOwnerNotificationIsNotOverwrittenWhenNothingNewIsAdded()
    {
        EnsureProductLanguageResources();
        var settingsPath = Path.Combine(
            Path.GetTempPath(),
            $"downkyi-video-detail-duplicate-message-{Guid.NewGuid():N}.json");
        using var settings = new SettingsStore(settingsPath);
        using var workflow = new VideoDetailWorkflowCoordinatorStub();
        var interactions = new DesktopInteractionContextStub();
        var downloadCoordinator = new VideoDetailDownloadCoordinatorStub
        {
            Result = DownloadAddResult.FromCounts(
                addedCount: 0,
                duplicateCount: 1,
                failedCount: 0,
                skippedCount: 0),
            WaitForRelease = true
        };
        using var viewModel = new VideoDetailViewModel(
            interactions,
            new ClipboardServiceStub(),
            settings,
            workflow,
            downloadCoordinator,
            NullLogger<VideoDetailViewModel>.Instance);
        viewModel.UiState.VideoInfoView = new DownKyi.Presentation.VideoInfoView();
        viewModel.VideoSections.Add(new DownKyi.Presentation.VideoSection
        {
            VideoPages =
            [
                new DownKyi.Presentation.VideoPage
                {
                    IsSelected = true,
                    PlaybackAvailability = new DownKyi.Core.BiliApi.VideoStream.Models.PlayUrlAvailability(
                    [
                        new DownKyi.Core.BiliApi.VideoStream.Models.PlayUrlVideoAvailability(
                            80,
                            7,
                            DownKyi.Core.BiliApi.VideoStream.Models.PlayUrlStreamKind.Dash,
                            "1080P")
                    ],
                    [])
                }
            ]
        });
        var completion = WaitUntilExecutable(viewModel.AddToDownloadCommand);

        viewModel.AddToDownloadCommand.Execute(null);
        await downloadCoordinator.AddRequested.Task
            .WaitAsync(TestContext.Current.CancellationToken)
            .ConfigureAwait(true);
        downloadCoordinator.ReleaseAdd();
        await completion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.Equal(
            ["此内容已加入下载队列，无需重复添加。"],
            interactions.RecordedNotifications.Messages);
        Assert.Equal(1, downloadCoordinator.AddRequestCount);
    }

    [AvaloniaFact]
    public async Task MissingDownloadSelectionStillExplainsWhyNothingWasAdded()
    {
        EnsureProductLanguageResources();
        var settingsPath = Path.Combine(
            Path.GetTempPath(),
            $"downkyi-video-detail-empty-selection-{Guid.NewGuid():N}.json");
        using var settings = new SettingsStore(settingsPath);
        using var workflow = new VideoDetailWorkflowCoordinatorStub();
        var interactions = new DesktopInteractionContextStub();
        var downloadCoordinator = new VideoDetailDownloadCoordinatorStub
        {
            Result = DownloadAddResult.Stopped(
                DownloadAddOutcome.Rejected,
                DownloadAddStopReason.NoPagesSelected)
        };
        using var viewModel = new VideoDetailViewModel(
            interactions,
            new ClipboardServiceStub(),
            settings,
            workflow,
            downloadCoordinator,
            NullLogger<VideoDetailViewModel>.Instance);
        viewModel.UiState.VideoInfoView = new DownKyi.Presentation.VideoInfoView();
        viewModel.VideoSections.Add(new DownKyi.Presentation.VideoSection
        {
            VideoPages = [new DownKyi.Presentation.VideoPage { IsSelected = false }]
        });
        var notification = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        interactions.RecordedNotifications.NotificationRaised += (_, _) => notification.TrySetResult();

        viewModel.AddToDownloadCommand.Execute(null);
        await notification.Task.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.Equal(["没有选中项符合下载要求！"], interactions.RecordedNotifications.Messages);
        Assert.Equal(1, downloadCoordinator.AddRequestCount);
    }

    [AvaloniaFact]
    public async Task LegacyParsingSettingsDoNotStartParsingOrDownloading()
    {
        DesktopTestResources.EnsureProductThemeResources();
        var settingsPath = Path.Combine(
            Path.GetTempPath(),
            $"downkyi-video-detail-legacy-parsing-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(
            settingsPath,
            """{"SchemaVersion":1,"Basic":{"IsAutoParseVideo":2,"IsAutoDownloadAll":2,"ParseScope":2}}""",
            TestContext.Current.CancellationToken).ConfigureAwait(true);
        using var settings = new SettingsStore(settingsPath);
        var section = new DownKyi.Presentation.VideoSection
        {
            IsSelected = true,
            VideoPages =
            [
                new DownKyi.Presentation.VideoPage
                {
                    Bvid = "BV1G1421D7mL",
                    IsSelected = true
                }
            ]
        };
        using var workflow = new VideoDetailWorkflowCoordinatorStub
        {
            DetailResult = VideoDetailParseResult.From(
                new DownKyi.Presentation.VideoInfoView(),
                new[] { section })
        };
        var downloadCoordinator = new VideoDetailDownloadCoordinatorStub();
        using var viewModel = new VideoDetailViewModel(
            new DesktopInteractionContextStub(),
            new ClipboardServiceStub(),
            settings,
            workflow,
            downloadCoordinator,
            NullLogger<VideoDetailViewModel>.Instance);
        var completion = WaitUntilExecutableAfterDisabled(viewModel.InputCommand);

        var input = new BilibiliBvidInput("BV1G1421D7mL");
        var navigation = new AppNavigationContext(
            AppNavigationRegion.Main,
            AppRoute.VideoDetail,
            AppRoute.Index,
            new VideoNavigationPayload(input, SuppressDuplicate: true),
            new AppNavigationParameters());
        viewModel.OnNavigatedTo(navigation);
        await completion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.Same(input, workflow.CurrentInput);
        Assert.Equal(input.CanonicalUri.AbsoluteUri, viewModel.UiState.InputText);
        viewModel.OnNavigatedTo(navigation);

        Assert.Equal(VideoDetailDisplayState.Content, viewModel.UiState.DisplayState);
        Assert.False(viewModel.UiState.IsBusy);
        Assert.True(viewModel.InputCommand.CanExecute(null));
        Assert.True(viewModel.AddToDownloadCommand.CanExecute(null));
        Assert.Equal(1, workflow.OperationStartCount);
        Assert.Equal(0, downloadCoordinator.AddRequestCount);
        Assert.False(downloadCoordinator.AddRequested.Task.IsCompleted);

        viewModel.AddToDownloadCommand.Execute(null);
        await downloadCoordinator.AddRequested.Task
            .WaitAsync(TestContext.Current.CancellationToken)
            .ConfigureAwait(true);

        Assert.Equal(1, downloadCoordinator.AddRequestCount);
        Assert.False(downloadCoordinator.LastIsAll);
    }

    [AvaloniaFact]
    public Task FailedInputLeavesBusyAndReEnablesCommands()
    {
        return AssertInputRecoveryAsync(
            new InvalidOperationException("detail failed"),
            VideoDetailDisplayState.Empty);
    }

    [AvaloniaFact]
    public Task CanceledInputLeavesBusyAndReEnablesCommands()
    {
        return AssertInputRecoveryAsync(
            new OperationCanceledException(),
            VideoDetailDisplayState.Idle);
    }

    private static async Task AssertInputRecoveryAsync(
        Exception operationException,
        VideoDetailDisplayState expectedState)
    {
        EnsureProductLanguageResources();
        var settingsPath = Path.Combine(
            Path.GetTempPath(),
            $"downkyi-video-detail-recovery-{Guid.NewGuid():N}.json");
        using var settings = new SettingsStore(settingsPath);
        using var workflow = new VideoDetailWorkflowCoordinatorStub
        {
            DetailException = operationException,
            CancelCurrentOperationBeforeDetailFailure =
                operationException is OperationCanceledException
        };
        using var viewModel = new VideoDetailViewModel(
            new DesktopInteractionContextStub(),
            new ClipboardServiceStub(),
            settings,
            workflow,
            new VideoDetailDownloadCoordinatorStub(),
            NullLogger<VideoDetailViewModel>.Instance);
        var completion = WaitUntilExecutableAfterDisabled(viewModel.InputCommand);
        viewModel.UiState.InputText = "https://www.bilibili.com/video/BV1G1421D7mL";

        viewModel.InputCommand.Execute(null);
        await completion.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.Equal(expectedState, viewModel.UiState.DisplayState);
        Assert.False(viewModel.UiState.IsBusy);
        Assert.True(viewModel.InputCommand.CanExecute(null));
        Assert.True(viewModel.AddToDownloadCommand.CanExecute(null));
        if (operationException is OperationCanceledException)
        {
            Assert.Equal(VideoDetailOperationStatus.Canceled, viewModel.UiState.OperationStatus);
            Assert.Equal("操作已取消。", viewModel.UiState.OperationStatusText);
        }
        else
        {
            Assert.Equal(VideoDetailOperationStatus.Error, viewModel.UiState.OperationStatus);
            Assert.Equal(operationException.Message, viewModel.UiState.OperationStatusText);
        }
    }

    private static void EnsureProductLanguageResources()
    {
        var application = DesktopTestResources.EnsureProductThemeResources();
        if (!application.TryGetResource(
                "TipAlreadyToAddDownloading",
                Avalonia.Styling.ThemeVariant.Default,
                out _))
        {
            application.Resources.MergedDictionaries.Add(
                new Avalonia.Markup.Xaml.Styling.ResourceInclude(
                    new Uri("avares://DownKyi.Desktop.Tests/"))
                {
                    Source = new Uri("avares://DownKyi.Desktop/Languages/zh-CN.axaml")
                });
        }
    }

    private static Task WaitUntilExecutable(DownKyiAsyncDelegateCommand command)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler? handler = null;
        handler = (_, _) =>
        {
            if (!command.CanExecute(null))
            {
                return;
            }

            command.CanExecuteChanged -= handler;
            completion.TrySetResult();
        };
        command.CanExecuteChanged += handler;
        return completion.Task;
    }

    private sealed class SelectionFixture : IDisposable
    {
        private readonly Avalonia.Application _application;
        private readonly FluentTheme _theme = new();
        private readonly StyleInclude _gridStyles = new(new Uri("avares://DownKyi.Desktop.Tests/"))
        {
            Source = new Uri("avares://Avalonia.Controls.DataGrid/Themes/Fluent.xaml")
        };
        private readonly SettingsStore _settings = new(Path.Combine(
            Path.GetTempPath(), $"video-selection-{Guid.NewGuid():N}.json"));
        private readonly VideoDetailWorkflowCoordinatorStub _workflow = new();
        private readonly VideoPageSelectionBehavior _behavior = new();
        private readonly BindingExpressionBase _selectionBinding;
        private readonly Window _window;

        public SelectionFixture(IList<VideoPage> pages)
        {
            _application = DesktopTestResources.EnsureProductThemeResources();
            _application.Styles.Insert(0, _theme);
            _application.Styles.Insert(1, _gridStyles);
            ViewModel = new VideoDetailViewModel(
                new DesktopInteractionContextStub(), new ClipboardServiceStub(), _settings, _workflow,
                new VideoDetailDownloadCoordinatorStub(), NullLogger<VideoDetailViewModel>.Instance);
            Section = new VideoSection { IsSelected = true, VideoPages = pages };
            ViewModel.VideoSections.Add(Section);
            Grid = new DataGrid
            {
                AutoGenerateColumns = false,
                ItemsSource = pages,
                SelectionMode = DataGridSelectionMode.Extended
            };
            Grid.Columns.Add(new DataGridTextColumn { Binding = new Binding(nameof(VideoPage.Name)) });
            _window = new Window { Content = Grid, Width = 480, Height = 240 };
            _window.Show();
            _window.UpdateLayout();
            Interaction.GetBehaviors(Grid).Add(_behavior);
            _selectionBinding = _behavior.Bind(VideoPageSelectionBehavior.IsSelectAllProperty,
                new Binding(nameof(ViewModel.UiState.IsSelectAll))
                {
                    Source = ViewModel.UiState,
                    Mode = BindingMode.TwoWay
                });
        }

        public VideoDetailViewModel ViewModel { get; }
        public VideoSection Section { get; }
        public DataGrid Grid { get; }

        public void ShowPages(IList<VideoPage> pages)
        {
            Grid.ItemsSource = pages;
            _window.UpdateLayout();
        }

        public void DetachSelection() => Interaction.GetBehaviors(Grid).Remove(_behavior);

        public void Dispose()
        {
            _selectionBinding.Dispose();
            DetachSelection();
            _window.Close();
            ViewModel.Dispose();
            _workflow.Dispose();
            _settings.Dispose();
            _application.Styles.Remove(_gridStyles);
            _application.Styles.Remove(_theme);
        }
    }

    private static Task WaitUntilExecutableAfterDisabled(DownKyiAsyncDelegateCommand command)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disabledObserved = false;
        EventHandler? handler = null;
        handler = (_, _) =>
        {
            if (!command.CanExecute(null))
            {
                disabledObserved = true;
                return;
            }

            if (!disabledObserved)
            {
                return;
            }

            command.CanExecuteChanged -= handler;
            completion.TrySetResult();
        };
        command.CanExecuteChanged += handler;
        return completion.Task;
    }

    private sealed class DesktopInteractionContextStub : IDesktopInteractionContext
    {
        public DesktopInteractionContextStub(IAppDialogService? dialogs = null)
        {
            Dialogs = dialogs ?? new DialogServiceStub();
        }

        public NotificationServiceStub RecordedNotifications { get; } = new();

        public IUserNotificationService Notifications => RecordedNotifications;

        public IAppNavigationService Navigation { get; init; } = new NavigationServiceStub();

        public IAppDialogService Dialogs { get; }
    }

    private sealed class ClipboardServiceStub : IClipboardService
    {
        public Task SetTextAsync(string text, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
    }

    private sealed class VideoDetailWorkflowCoordinatorStub : IVideoDetailWorkflowCoordinator
    {
        private readonly VideoSearchState _searchState = new();
        private readonly CancellationTokenSource _operationCancellation = new();
        private int _version;

        public BilibiliMediaInput? CurrentInput { get; private set; } =
            new BilibiliBvidInput("BV17x411w7KC");

        public VideoDetailParseResult DetailResult { get; set; } = VideoDetailParseResult.Empty;

        public Exception? DetailException { get; init; }

        public bool CancelCurrentOperationBeforeDetailFailure { get; init; }

        public int OperationStartCount => Volatile.Read(ref _version);

        public VideoDetailOperation StartOperation()
        {
            return new VideoDetailOperation(
                Interlocked.Increment(ref _version),
                _operationCancellation.Token);
        }

        public bool IsCurrent(VideoDetailOperation operation)
        {
            return operation.Version == Volatile.Read(ref _version);
        }

        public void Cancel()
        {
            _operationCancellation.Cancel();
        }

        public void Reset()
        {
            _searchState.Clear();
        }

        public VideoSelectionSnapshot CaptureSelection() => _searchState.CaptureSelection();

        public void ApplySearch(string? searchText)
        {
            _searchState.Apply(searchText);
        }

        public async Task<VideoDetailParseResult> LoadDetailAsync(
            VideoDetailOperation operation, BilibiliMediaInput input)
        {
            CurrentInput = input;
            if (DetailException != null)
            {
                if (CancelCurrentOperationBeforeDetailFailure)
                {
                    await _operationCancellation.CancelAsync().ConfigureAwait(true);
                    throw new OperationCanceledException(operation.CancellationToken);
                }

                throw DetailException;
            }

            _searchState.Reset(DetailResult.VideoSections);
            return DetailResult;
        }

        public void Dispose()
        {
            _operationCancellation.Dispose();
        }
    }

    private sealed class VideoDetailDownloadCoordinatorStub : IVideoDetailDownloadCoordinator
    {
        private readonly TaskCompletionSource _releaseAdd =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource AddRequested { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int AddRequestCount { get; private set; }

        public bool WaitForRelease { get; init; }

        public bool LastIsAll { get; private set; }

        public DownKyi.Presentation.VideoInfoView? LastVideoInfo { get; private set; }

        public DownloadAddResult Result { get; init; } = DownloadAddResult.FromCounts(
            addedCount: 1,
            duplicateCount: 0,
            failedCount: 0,
            skippedCount: 0);

        public Exception? Exception { get; init; }

        public Action? BeforeReturn { get; init; }

        public async Task<DownloadAddResult> AddAsync(
            BilibiliMediaInput input,
            DownKyi.Presentation.VideoInfoView videoInfoView,
            IList<DownKyi.Presentation.VideoSection> videoSections,
            bool isAll,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AddRequestCount++;
            LastIsAll = isAll;
            LastVideoInfo = videoInfoView;
            AddRequested.TrySetResult();
            if (WaitForRelease)
            {
                await _releaseAdd.Task.WaitAsync(cancellationToken).ConfigureAwait(true);
            }

            BeforeReturn?.Invoke();
            if (Exception != null)
            {
                throw Exception;
            }

            return Result;
        }

        public void ReleaseAdd()
        {
            _releaseAdd.TrySetResult();
        }
    }

    private sealed class NotificationServiceStub : IUserNotificationService
    {
        public event EventHandler<UserNotificationEventArgs>? NotificationRaised;

        public List<string> Messages { get; } = [];

        public void Show(string message)
        {
            Messages.Add(message);
            NotificationRaised?.Invoke(this, new UserNotificationEventArgs(message));
        }
    }

    private sealed class DialogServiceStub(AppDialogResult? result = null) : IAppDialogService
    {
        public Task<AppDialogResult> ShowAsync(
            AppDialogRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return result == null
                ? throw new NotSupportedException()
                : Task.FromResult(result);
        }
    }

    private sealed class NavigationServiceStub : IAppNavigationService
    {
        public event EventHandler<AppNavigationChangedEventArgs>? NavigationChanged
        {
            add { }
            remove { }
        }

        public void Navigate(AppNavigationRequest request)
        {
        }

        public void NavigateRegion(
            AppNavigationRegion region,
            AppRoute route,
            IReadOnlyDictionary<string, object?>? parameters = null)
        {
        }

        public void ClearRegion(AppNavigationRegion region)
        {
        }

        public bool CanGoBack(AppNavigationRegion region)
        {
            return false;
        }

        public void GoBack(AppNavigationRegion region)
        {
        }

        public object? GetActiveView(AppNavigationRegion region)
        {
            return null;
        }
    }
}
