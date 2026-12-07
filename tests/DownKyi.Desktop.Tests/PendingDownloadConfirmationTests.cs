using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DownKyi.Application.Desktop;
using DownKyi.Application.Lifetime;
using DownKyi.Application.Media;
using DownKyi.Domain.Downloads;
using DownKyi.Platform;
using DownKyi.Services.Download;
using DownKyi.Services.Media;
using DownKyi.ViewModels.Dialogs;
using DownKyi.Views;
using DownKyi.Views.Dialogs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Desktop.Tests;

public sealed class PendingDownloadConfirmationTests
{
    [AvaloniaFact]
    public Task InlinePlanUsesOriginalDecisionCommandsWithoutOpeningAnotherWindow()
    {
        return WithProductThemeAsync(async () =>
        {
            DesktopTestResources.EnsureDownloadProjectionResources();
            DesktopTestResources.EnsureProductThemeResources();
            var provider = new ServiceCollection()
                .AddTransient<DownloadConfirmationContent>()
                .BuildServiceProvider();
            await using var providerScope = provider.ConfigureAwait(true);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            using var gate = new SemaphoreSlim(1, 1);
            var openedPanel = false;
            var batch = new ContentDownloadBatch("fixture", new AvaloniaUiDispatcher(),
                _ => { }, cancellation, gate, openConfirmation: () => openedPanel = true);
            await batch.EnterPreparationAsync(cancellation.Token).ConfigureAwait(true);
            var waiting = batch.WaitForUserAsync(Request(),
                _ => throw new InvalidOperationException("An inline decision must not open a dialog."),
                cancellation.Token, new DialogContentFactory(provider));
            await batch.Suspended.WaitAsync(cancellation.Token).ConfigureAwait(true);
            var content = Assert.IsType<DownloadConfirmationContent>(batch.ConfirmationContent);
            var viewModel = Assert.IsType<DownloadContentConflictDialogViewModel>(content.DataContext);
            var scroll = new ScrollViewer { Content = content };
            var window = new Window { Width = 528, Height = 120, Content = scroll };
            try
            {
                window.Show();
                window.UpdateLayout();
                Assert.True(batch.IsWaiting);
                Assert.Empty(window.OwnedWindows);
                Assert.Empty(content.GetVisualDescendants().OfType<ScrollViewer>());
                Assert.DoesNotContain(content.GetVisualDescendants().OfType<TextBlock>(),
                    text => text.IsEffectivelyVisible && string.IsNullOrEmpty(text.Text));
                Assert.DoesNotContain(content.GetVisualDescendants().OfType<Expander>(), expander => expander.IsEffectivelyVisible);
                Assert.True(scroll.Extent.Height <= scroll.Viewport.Height,
                    $"Inline confirmation needs {scroll.Extent.Height} pixels but only {scroll.Viewport.Height} are available.");
                Assert.Contains("1080P", string.Join(" ", viewModel.QualitySubstitutionGroups), StringComparison.Ordinal);
                Assert.Contains("720P", string.Join(" ", viewModel.QualitySubstitutionGroups), StringComparison.Ordinal);
                batch.ResolveCommand.Execute(null);
                Assert.True(openedPanel);
                Assert.True(batch.IsWaiting);
                viewModel.UseAvailableContentCommand.Execute(null);
                Assert.False(batch.IsWaiting);
                Assert.Null(batch.ConfirmationContent);
                var result = await waiting.WaitAsync(cancellation.Token).ConfigureAwait(true);
                var decision = Assert.IsType<DownloadContentConflictDecision>(result.Parameters[DownloadContentConflictDialogContract.DecisionParameter]);
                Assert.Equal(DownloadContentConflictAction.UseAvailableContent, decision.Action);
                Assert.True(decision.ApplyToAll);
            }
            finally
            {
                await cancellation.CancelAsync().ConfigureAwait(true);
                if (!waiting.IsCompletedSuccessfully)
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await waiting.ConfigureAwait(true)).ConfigureAwait(true);
                batch.ExitPreparation();
                window.Close();
            }
        });
    }

    [AvaloniaFact]
    public Task CancelingPendingPreparationClearsItsInlineContent()
    {
        return WithProductThemeAsync(async () =>
        {
            DesktopTestResources.EnsureDownloadProjectionResources();
            var provider = new ServiceCollection()
                .AddTransient<DownloadConfirmationContent>()
                .BuildServiceProvider();
            await using var providerScope = provider.ConfigureAwait(true);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            using var gate = new SemaphoreSlim(1, 1);
            var batch = new ContentDownloadBatch("fixture", new AvaloniaUiDispatcher(),
                _ => { }, cancellation, gate);
            await batch.EnterPreparationAsync(cancellation.Token).ConfigureAwait(true);
            var waiting = batch.WaitForUserAsync(Request(),
                _ => throw new InvalidOperationException("An inline decision must not open a dialog."),
                cancellation.Token, new DialogContentFactory(provider));
            await batch.Suspended.WaitAsync(cancellation.Token).ConfigureAwait(true);
            await cancellation.CancelAsync().ConfigureAwait(true);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await waiting.ConfigureAwait(true)).ConfigureAwait(true);
            Assert.False(batch.IsWaiting);
            Assert.Null(batch.ConfirmationContent);
            Assert.Null(batch.WaitingRequest);
        });
    }

    private static AppDialogRequest Request(int itemCount = 1)
    {
        var content = DownloadContentSelection.None with { Video = true };
        return DownloadContentConflictDialogContract.CreateRequest(
            DownloadContentConflictPrompt.QualitySubstitutionBatch(Enumerable.Range(1, itemCount).Select(index =>
                new DownloadContentConflictPromptItem($"P{index}", new DownloadContentConflict(
                    content, new DownloadMediaCapabilities(DownloadMediaOutputModes.VideoOnly), content,
                    new DownloadQualitySubstitutions(new DownloadQualitySubstitution(80, "1080P", 64, "720P"), null)))).ToArray()));
    }

    [AvaloniaFact]
    public Task PanelKeepsLateAndMixedDecisionsUnselectedAndFitsTheMinimumWindow()
    {
        return WithProductThemeAsync(async () =>
        {
            var provider = new ServiceCollection().AddTransient<DownloadConfirmationContent>().BuildServiceProvider();
            await using var providerScope = provider.ConfigureAwait(true);
            using var lifetime = new ApplicationCancellation();
            var scope = new ContentDownloadBatchDialogScope(new DialogContentFactory(provider));
            using var owner = new ContentDownloadBatchOwner(new UnusedProcessor(), lifetime,
                new AvaloniaUiDispatcher(), new Notifications(), scope, NullLogger<ContentDownloadBatchOwner>.Instance);
            await owner.StartAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
            var view = new PendingDownloadConfirmationsView
            {
                Width = 560,
                Margin = new Thickness(16),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                DataContext = owner
            };
            var nextLink = new TextBox { Margin = new Thickness(16, 4) };
            var layout = new Grid { RowDefinitions = new RowDefinitions("48,*") };
            Grid.SetRow(view, 1);
            layout.Children.Add(nextLink);
            layout.Children.Add(view);
            var window = new Window { Width = 800, Height = 550, Content = layout };
            var mixedFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var lateFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var currentFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var anotherFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                window.Show();
                await owner.SubmitAsync("failed", (_, _) => Task.FromResult<ContentDownloadBatchResult?>(
                    new ContentDownloadBatchResult(0, 0, FailedCount: 1)), TestContext.Current.CancellationToken).ConfigureAwait(true);
                await SubmitPlansAsync(owner, scope, "mixed", [Request(), MissingAudioRequest()], mixedFinished).ConfigureAwait(true);
                await WaitForPendingAsync(owner, 1).ConfigureAwait(true);
                Assert.False(view.IsVisible);
                Assert.Contains(owner.Batches, batch => batch.Title == "failed" && batch.IsFinished);
                owner.ToggleConfirmationsCommand.Execute(null);
                window.UpdateLayout();
                var close = view.FindControl<Button>("ClosePendingConfirmationsButton")!;
                Click(window, close);
                Assert.False(owner.IsConfirmationPanelOpen);
                Assert.Single(owner.PendingBatches);
                owner.ToggleConfirmationsCommand.Execute(null);
                window.UpdateLayout();
                var all = view.FindControl<CheckBox>("SelectAllConfirmationPlans")!;
                Assert.False(all.IsEffectivelyVisible);
                Assert.False(view.FindControl<Button>("StartBatchSelectionButton")!.IsVisible);
                Assert.InRange(view.Bounds.Height, 100, 200);
                var application = Avalonia.Application.Current!;
                foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
                {
                    application.RequestedThemeVariant = theme;
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    AssertDecisionFits(window, view, owner.PendingBatches.Single());
                }

                await SubmitPlansAsync(owner, scope, "第二批，這是一個用來檢查兩行標題的較長影片名稱", [Request(3)], currentFinished).ConfigureAwait(true);
                await SubmitPlansAsync(owner, scope, "第三批，這是一個用來檢查兩行標題的較長影片名稱", [Request()], anotherFinished).ConfigureAwait(true);
                await WaitForPendingAsync(owner, 3).ConfigureAwait(true);
                foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
                {
                    application.RequestedThemeVariant = theme;
                    Settle(window);
                    var listScroll = view.FindControl<ScrollViewer>("PendingConfirmationsScroll")!;
                    Assert.True(listScroll.Extent.Height <= listScroll.Viewport.Height + 1,
                        $"Three compact plans need {listScroll.Extent.Height} pixels, viewport is {listScroll.Viewport.Height}.");
                    Assert.InRange(view.Bounds.Height, 300, 460);
                    foreach (var batch in owner.PendingBatches) AssertDecisionFits(window, view, batch);
                }

                var multiPageContent = Assert.IsType<DownloadConfirmationContent>(owner.PendingBatches[1].ConfirmationContent);
                var qualityDetails = multiPageContent.GetVisualDescendants().OfType<ToggleButton>()
                    .Single(toggle => toggle.Name == "QualityDetailsToggle");
                var qualityButton = GetButton(multiPageContent, "UseAvailableContentButton");
                var qualityButtonTop = qualityButton.TranslatePoint(default, window)!.Value.Y;
                Click(window, qualityDetails);
                Assert.True(qualityDetails.IsChecked);
                Assert.Contains(multiPageContent.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "P3" && text.IsEffectivelyVisible);
                Assert.Equal(qualityButtonTop, qualityButton.TranslatePoint(default, window)!.Value.Y, precision: 1);
                Assert.Empty(multiPageContent.GetVisualDescendants().OfType<ScrollViewer>());
                Click(window, qualityDetails);
                Assert.DoesNotContain(multiPageContent.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "P3" && text.IsEffectivelyVisible);

                Click(window, view.FindControl<Button>("StartBatchSelectionButton")!);
                Assert.True(all.IsEffectivelyVisible);
                Assert.All(owner.PendingBatches, batch => Assert.False(GetButton(
                    Assert.IsType<DownloadConfirmationContent>(batch.ConfirmationContent), "UseAvailableContentButton").IsEffectivelyVisible));
                Click(window, all);
                Assert.Equal(3, owner.SelectedConfirmationCount);
                nextLink.Focus();
                await SubmitPlansAsync(owner, scope, "late", [Request()], lateFinished).ConfigureAwait(true);
                await WaitForPendingAsync(owner, 4).ConfigureAwait(true);
                Assert.True(nextLink.IsFocused);
                Assert.Null(all.IsChecked);
                var accept = view.FindControl<Button>("AcceptSelectedConfirmationsButton")!;
                Click(window, accept);
                await WaitForPendingAsync(owner, 2).ConfigureAwait(true);
                Assert.All(owner.PendingBatches, batch => Assert.False(batch.IsConfirmationSelected));
                Assert.False(accept.IsEffectivelyEnabled);
                Click(window, view.FindControl<Button>("CancelBatchSelectionButton")!);
                Assert.False(all.IsEffectivelyVisible);
                var mixed = owner.PendingBatches.Single(batch => batch.Title == "mixed");
                var mixedContent = Assert.IsType<DownloadConfirmationContent>(mixed.ConfirmationContent);
                var mixedViewModel = Assert.IsType<DownloadContentConflictDialogViewModel>(mixedContent.DataContext);
                Assert.Contains("视频", mixedViewModel.UseAvailableContent, StringComparison.Ordinal);
                Settle(window);
                var pendingScroll = view.FindControl<ScrollViewer>("PendingConfirmationsScroll")!;
                pendingScroll.ScrollToEnd();
                Settle(window);
                var mixedAccept = GetButton(mixedContent, "UseAvailableContentButton");
                var buttonTop = mixedAccept.TranslatePoint(default, window)!.Value.Y;
                var viewportTop = pendingScroll.TranslatePoint(default, window)!.Value.Y;
                Assert.InRange(buttonTop, viewportTop, viewportTop + pendingScroll.Bounds.Height - mixedAccept.Bounds.Height + 1);
                Click(window, mixedAccept);
                await WaitForPendingAsync(owner, 1).ConfigureAwait(true);
                Assert.Equal("late", owner.PendingBatches.Single().Title);
                Assert.False(all.IsChecked);
                Click(window, GetButton(Assert.IsType<DownloadConfirmationContent>(owner.PendingBatches.Single().ConfirmationContent),
                    "UseAvailableContentButton"));
                await Task.WhenAll(mixedFinished.Task, lateFinished.Task, currentFinished.Task, anotherFinished.Task)
                    .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken).ConfigureAwait(true);
                window.UpdateLayout();
                Assert.Empty(owner.PendingBatches);
                Assert.True(view.FindControl<TextBlock>("NoPendingConfirmations")!.IsVisible);
                Assert.False(all.IsEnabled);
                Assert.False(accept.IsEffectivelyEnabled);
                Assert.False(owner.IsBatchSelectionMode);
                Assert.False(all.IsEffectivelyVisible);
                Assert.True(owner.IsConfirmationPanelOpen);
                Assert.Empty(window.OwnedWindows);
            }
            finally
            {
                await owner.StopAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
                window.Close();
            }
        });
    }

    [AvaloniaFact]
    public Task DuplicateAndUnavailableDetailsKeepActionsVisibleWithoutNestedScrolling()
    {
        return WithProductThemeAsync(async () =>
        {
            var provider = new ServiceCollection().AddTransient<DownloadConfirmationContent>().BuildServiceProvider();
            await using var providerScope = provider.ConfigureAwait(true);
            var factory = new DialogContentFactory(provider);
            (AppDialogRequest Request, string Button, string Parameter, object Expected)[] cases =
            [
                (DownloadDuplicateBatchDialogContract.CreateRequest(new DownloadDuplicateBatchPrompt(["P1", "P2"], 1)),
                    "RedownloadDuplicateBatchButton", DownloadDuplicateBatchDialogContract.DecisionParameter,
                    DownloadDuplicateBatchAction.RedownloadCompleted),
                (DownloadUnavailableBatchDialogContract.CreateRequest(new DownloadUnavailableBatchPrompt([
                    new DownloadUnavailableBatchPromptItem("P1", "av1", DownloadUnavailableReason.NetworkFailure),
                    new DownloadUnavailableBatchPromptItem("P2", "av2", DownloadUnavailableReason.AccountRequired)])),
                    "SkipUnavailableBatchButton", DownloadUnavailableBatchDialogContract.DecisionParameter,
                    DownloadUnavailableBatchAction.SkipUnavailable)
            ];
            foreach (var (request, buttonName, parameter, expected) in cases)
            {
                var presentation = factory.CreateInline(request.Dialog);
                await using var presentationScope = presentation.ConfigureAwait(true);
                AppDialogResult? result = null;
                presentation.CloseRequested += (_, value) => result = value;
                presentation.Open(request);
                var content = Assert.IsType<DownloadConfirmationContent>(presentation.Content);
                var window = new Window { Width = 528, Height = 260, Content = new ScrollViewer { Content = content } };
                try
                {
                    window.Show();
                    Settle(window);
                    var button = GetButton(content, buttonName);
                    var buttonTop = button.TranslatePoint(default, window)!.Value.Y;
                    var details = Assert.Single(content.GetVisualDescendants().OfType<Expander>());
                    Assert.False(details.IsExpanded);
                    Click(window, Assert.Single(details.GetVisualDescendants().OfType<ToggleButton>()));
                    Assert.True(details.IsExpanded);
                    Assert.Empty(content.GetVisualDescendants().OfType<ScrollViewer>());
                    Assert.Equal(buttonTop, button.TranslatePoint(default, window)!.Value.Y, precision: 1);
                    Assert.True(buttonTop + button.Bounds.Height <= window.ClientSize.Height);
                    Click(window, button);
                    Assert.Equal(expected, Assert.IsType<AppDialogResult>(result).Parameters[parameter]);
                    Assert.Empty(window.OwnedWindows);
                }
                finally { window.Close(); }
            }
        });
    }

    [AvaloniaFact]
    public Task ModalAndInlineHostsShowTheSameDetailsAndDecisionResults()
    {
        return WithProductThemeAsync(async () =>
        {
            var provider = new ServiceCollection()
                .AddTransient<DownloadConfirmationContent>()
                .AddTransient<DownloadContentConflictDialog>()
                .AddTransient<DownloadDuplicateBatchDialog>()
                .AddTransient<DownloadUnavailableBatchDialog>()
                .BuildServiceProvider();
            await using var providerScope = provider.ConfigureAwait(true);
            var factory = new DialogContentFactory(provider);
            (AppDialogRequest Request, string Primary, string Secondary, string Parameter, object Accept, object Skip)[] cases =
            [
                (Request(3), "UseAvailableContentButton", "SkipDownloadPageButton", DownloadContentConflictDialogContract.DecisionParameter,
                    new DownloadContentConflictDecision(DownloadContentConflictAction.UseAvailableContent, true),
                    new DownloadContentConflictDecision(DownloadContentConflictAction.SkipPage, true)),
                (MissingAudioRequest(), "UseAvailableContentButton", "SkipDownloadPageButton", DownloadContentConflictDialogContract.DecisionParameter,
                    new DownloadContentConflictDecision(DownloadContentConflictAction.UseAvailableContent, false),
                    new DownloadContentConflictDecision(DownloadContentConflictAction.SkipPage, false)),
                (DownloadDuplicateBatchDialogContract.CreateRequest(new DownloadDuplicateBatchPrompt(["P1", "P2"], 1)),
                    "RedownloadDuplicateBatchButton", "SkipDuplicateBatchButton", DownloadDuplicateBatchDialogContract.DecisionParameter,
                    DownloadDuplicateBatchAction.RedownloadCompleted, DownloadDuplicateBatchAction.SkipCompleted),
                (DownloadUnavailableBatchDialogContract.CreateRequest(new DownloadUnavailableBatchPrompt([
                    new DownloadUnavailableBatchPromptItem("P1", "av1", DownloadUnavailableReason.NetworkFailure),
                    new DownloadUnavailableBatchPromptItem("P2", "av2", DownloadUnavailableReason.AccountRequired, -101)])),
                    "SkipUnavailableBatchButton", "CancelUnavailableBatchButton", DownloadUnavailableBatchDialogContract.DecisionParameter,
                    DownloadUnavailableBatchAction.SkipUnavailable, DownloadUnavailableBatchAction.CancelBatch)
            ];
            foreach (var (request, primary, secondary, parameter, accept, skip) in cases)
            {
                var (modal, viewModel) = factory.Create(request.Dialog);
                viewModel.OnDialogOpened(request);
                modal.DataContext = viewModel;
                var presentation = factory.CreateInline(request.Dialog);
                await using var presentationScope = presentation.ConfigureAwait(true);
                presentation.Open(request);
                var inline = Assert.IsType<DownloadConfirmationContent>(presentation.Content);
                try
                {
                    foreach (var (view, model) in new[] { (modal, viewModel), (inline, Assert.IsAssignableFrom<BaseDialogViewModel>(inline.DataContext)) })
                    {
                        AppDialogResult? result = null;
                        void OnClose(object? sender, AppDialogResult value) => result = value;
                        model.CloseRequested += OnClose;
                        var window = new Window { Width = 680, Height = 520, Content = view };
                        try
                        {
                            window.Show();
                            Settle(window);
                            foreach (var expander in view.GetVisualDescendants().OfType<Expander>().ToArray()) expander.IsExpanded = true;
                            foreach (var toggle in view.GetVisualDescendants().OfType<ToggleButton>().Where(control => control.Name == "QualityDetailsToggle"))
                                toggle.IsChecked = true;
                            Settle(window);
                            IEnumerable<string> expected = model switch
                            {
                                DownloadContentConflictDialogViewModel conflict => conflict.QualitySubstitutionGroups
                                    .Concat(conflict.QualitySubstitutionItems.SelectMany(item => new[] { item.PageName, item.Description }))
                                    .Append(conflict.ContentChange),
                                DownloadDuplicateBatchDialogViewModel duplicate => duplicate.CompletedItemNames.Append(duplicate.ActiveDuplicateMessage),
                                DownloadUnavailableBatchDialogViewModel unavailable => unavailable.Items.SelectMany(item =>
                                    new[] { item.DisplayName, item.Reason, item.Source, item.TechnicalDetail }),
                                _ => throw new InvalidOperationException("Unexpected confirmation type.")
                            };
                            var texts = view.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible).Select(text => text.Text).ToArray();
                            Assert.All(expected.Where(text => !string.IsNullOrEmpty(text)), text => Assert.Contains(text, texts));
                            Click(window, GetButton(view, primary));
                            Assert.Equal(accept, Assert.IsType<AppDialogResult>(result).Parameters[parameter]);
                            result = null;
                            Click(window, GetButton(view, secondary));
                            Assert.Equal(skip, Assert.IsType<AppDialogResult>(result).Parameters[parameter]);
                        }
                        finally
                        {
                            model.CloseRequested -= OnClose;
                            window.Close();
                        }
                    }
                }
                finally { await AvaloniaDialogService.CompleteViewModelLifecycleAsync(viewModel).ConfigureAwait(true); }
            }
        });
    }

    private static void AssertDecisionFits(Window window, PendingDownloadConfirmationsView view, ContentDownloadBatch batch)
    {
        var content = Assert.IsType<DownloadConfirmationContent>(batch.ConfirmationContent);
        var button = GetButton(content, "UseAvailableContentButton");
        var scroll = view.FindControl<ScrollViewer>("PendingConfirmationsScroll")!;
        var buttonBottom = button.TranslatePoint(new Point(0, button.Bounds.Height), window)!.Value.Y;
        var viewportBottom = scroll.TranslatePoint(new Point(0, scroll.Bounds.Height), window)!.Value.Y;
        Assert.True(button.Bounds.Height >= 40);
        Assert.True(buttonBottom <= viewportBottom + 1, $"Decision button ends at {buttonBottom}, below viewport {viewportBottom}.");
        Assert.True(scroll.Extent.Width <= scroll.Viewport.Width + 1);
        Assert.Empty(content.GetVisualDescendants().OfType<ScrollViewer>());
    }

    private static Button GetButton(Control content, string name) =>
        content.GetVisualDescendants().OfType<Button>().Single(button => button.Name == name);

    private static void Click(Window window, Control control)
    {
        Settle(window);
        Assert.True(control.IsEffectivelyVisible);
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Settle(window);
    }

    private static void Settle(Window window)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static Task SubmitPlansAsync(ContentDownloadBatchOwner owner, ContentDownloadBatchDialogScope scope,
        string title, IReadOnlyList<AppDialogRequest> requests, TaskCompletionSource finished) =>
        owner.SubmitAsync(title, async (_, token) =>
        {
            foreach (var request in requests)
                await scope.ShowAsync(request, _ => throw new InvalidOperationException("Unexpected modal dialog."), token).ConfigureAwait(false);
            finished.TrySetResult();
            return new ContentDownloadBatchResult(1, 0);
        }, TestContext.Current.CancellationToken);

    private static async Task WaitForPendingAsync(ContentDownloadBatchOwner owner, int count)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changes = (INotifyCollectionChanged)owner.PendingBatches;
        void OnChanged(object? sender, NotifyCollectionChangedEventArgs args)
        {
            if (owner.PendingBatches.Count == count) completion.TrySetResult();
        }

        changes.CollectionChanged += OnChanged;
        try
        {
            if (owner.PendingBatches.Count != count)
                await completion.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken).ConfigureAwait(true);
        }
        finally { changes.CollectionChanged -= OnChanged; }
    }

    private static AppDialogRequest MissingAudioRequest()
    {
        var requested = DownloadContentSelection.None with { Video = true, Audio = true };
        return DownloadContentConflictDialogContract.CreateRequest(new DownloadContentConflictPrompt("P2", new DownloadContentConflict(
            requested, new DownloadMediaCapabilities(DownloadMediaOutputModes.VideoOnly), requested with { Audio = false },
            new DownloadQualitySubstitutions(null, null))));
    }

    private static Task WithProductThemeAsync(Func<Task> action) => AvaloniaTestDispatcher.RunAsync(async () =>
    {
        var application = DesktopTestResources.EnsureDownloadProjectionResources();
        DesktopTestResources.EnsureProductThemeResources();
        var previousTheme = application.RequestedThemeVariant;
        var fluent = new FluentTheme();
        application.Styles.Add(fluent);
        try { await action().ConfigureAwait(true); }
        finally
        {
            application.RequestedThemeVariant = previousTheme;
            application.Styles.Remove(fluent);
        }
    });

    private sealed class UnusedProcessor : IContentDownloadBatchProcessor
    {
        public Task<ContentDownloadBatchRequest?> SelectBatchAsync(IReadOnlyList<ContentDownloadItem> selectedItems,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ContentDownloadBatchResult?> ExecuteBatchAsync(ContentDownloadBatchRequest request,
            IProgress<ContentDownloadBatchProgress>? progress, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class Notifications : IUserNotificationService
    {
        public event EventHandler<UserNotificationEventArgs>? NotificationRaised;
        public void Show(string message) => NotificationRaised?.Invoke(this, new UserNotificationEventArgs(message));
    }
}
