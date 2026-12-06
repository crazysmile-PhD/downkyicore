using DownKyi.Application.Desktop;
using DownKyi.Domain.Downloads;
using DownKyi.Presentation;
using DownKyi.Services.Download;
using DownKyi.ViewModels.Dialogs;

namespace DownKyi.Tests;

public sealed class DownloadContentConflictDialogViewModelTests
{
    [Fact]
    public async Task QualitySelectionWaitsForLatestPreviewBeforeConfirming()
    {
        var first = new TaskCompletionSource<PreparedDownloadPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var page = CreatePreviewPage();
        page = page with
        {
            RefreshQualityAsync = (preference, _) => preference.VideoQuality == 80
                ? first.Task
                : Task.FromResult(page with { VideoQuality = new VideoQuality { Quality = preference.VideoQuality, QualityFormat = "720P" } })
        };
        var viewModel = new DownloadContentConflictDialogViewModel();
        AppDialogResult? result = null;
        viewModel.CloseRequested += (_, value) => result = value;
        viewModel.OnDialogOpened(DownloadContentConflictDialogContract.CreateRequest(CreatePreviewPrompt(page)));

        Assert.True(viewModel.IsPreviewLoading);
        Assert.False(viewModel.UseAvailableContentCommand.CanExecute(null));
        Assert.True(viewModel.CancelDownloadCommand.CanExecute(null));
        viewModel.SelectedVideoQuality = viewModel.VideoQualityOptions.Single(option => option.Id == 64);
        first.SetResult(page with { VideoQuality = new VideoQuality { Quality = 80, QualityFormat = "stale" } });
        await Assert.IsAssignableFrom<Task>(viewModel.RefreshPreviewCommand.ExecutionTask);

        Assert.True(viewModel.UseAvailableContentCommand.CanExecute(null));
        Assert.Single(viewModel.QualitySubstitutionItems);
        viewModel.UseAvailableContentCommand.Execute(null);
        var decision = Assert.IsType<DownloadContentConflictDecision>(
            Assert.IsType<AppDialogResult>(result).Parameters[DownloadContentConflictDialogContract.DecisionParameter]);
        var preview = Assert.IsType<DownloadQualityPreview>(decision.QualityPreview);
        Assert.Equal(64, preview.Preference.VideoQuality);
        Assert.Equal("720P", Assert.Single(preview.Items).VideoQuality);
    }

    [Fact]
    public async Task FailedPreviewDisablesConfirmationUntilRetrySucceeds()
    {
        var attempts = 0;
        var page = CreatePreviewPage();
        page = page with
        {
            RefreshQualityAsync = (_, _) => ++attempts == 1
                ? Task.FromException<PreparedDownloadPage>(new IOException("preview failed"))
                : Task.FromResult(page)
        };
        var viewModel = new DownloadContentConflictDialogViewModel();
        viewModel.OnDialogOpened(DownloadContentConflictDialogContract.CreateRequest(CreatePreviewPrompt(page)));
        await Assert.IsAssignableFrom<Task>(viewModel.RefreshPreviewCommand.ExecutionTask);

        Assert.True(viewModel.HasPreviewError);
        Assert.False(viewModel.UseAvailableContentCommand.CanExecute(null));
        Assert.False(viewModel.SkipPageCommand.CanExecute(null));
        Assert.True(viewModel.CancelDownloadCommand.CanExecute(null));
        await viewModel.RefreshPreviewCommand.ExecuteAsync(null);
        Assert.False(viewModel.HasPreviewError);
        Assert.True(viewModel.UseAvailableContentCommand.CanExecute(null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancelReturnsExplicitDecision(bool batch)
    {
        var viewModel = new DownloadContentConflictDialogViewModel();
        AppDialogResult? result = null;
        viewModel.CloseRequested += (_, value) => result = value;
        var prompt = batch ? CreateQualityBatchPrompt() : CreatePrompt();
        viewModel.OnDialogOpened(DownloadContentConflictDialogContract.CreateRequest(prompt));

        viewModel.CancelDownloadCommand.Execute(null);

        var decision = Assert.IsType<DownloadContentConflictDecision>(
            Assert.IsType<AppDialogResult>(result).Parameters[DownloadContentConflictDialogContract.DecisionParameter]);
        Assert.Equal(DownloadContentConflictAction.CancelBatch, decision.Action);
        Assert.Equal(batch, decision.ApplyToAll);
    }

    [Fact]
    public void AvailableChoiceReturnsTypedDecisionWithApplyToAll()
    {
        var viewModel = new DownloadContentConflictDialogViewModel
        {
            ApplyToAll = true
        };
        AppDialogResult? result = null;
        viewModel.CloseRequested += (_, value) => result = value;
        viewModel.OnDialogOpened(DownloadContentConflictDialogContract.CreateRequest(CreatePrompt()));

        viewModel.UseAvailableContentCommand.Execute(null);

        Assert.NotNull(result);
        Assert.Equal(AppDialogOutcome.Accepted, result.Outcome);
        var decision = Assert.IsType<DownloadContentConflictDecision>(
            result.Parameters[DownloadContentConflictDialogContract.DecisionParameter]);
        Assert.Equal(DownloadContentConflictAction.UseAvailableContent, decision.Action);
        Assert.True(decision.ApplyToAll);
    }

    [Fact]
    public void SkipChoiceReturnsTypedSkipDecision()
    {
        var viewModel = new DownloadContentConflictDialogViewModel();
        AppDialogResult? result = null;
        viewModel.CloseRequested += (_, value) => result = value;
        viewModel.OnDialogOpened(DownloadContentConflictDialogContract.CreateRequest(CreatePrompt()));

        viewModel.SkipPageCommand.Execute(null);

        var decision = Assert.IsType<DownloadContentConflictDecision>(
            Assert.IsType<AppDialogResult>(result).Parameters[DownloadContentConflictDialogContract.DecisionParameter]);
        Assert.Equal(DownloadContentConflictAction.SkipPage, decision.Action);
        Assert.False(decision.ApplyToAll);
    }

    [Fact]
    public void DialogRequiresAnExplicitChoice()
    {
        var viewModel = new DownloadContentConflictDialogViewModel();

        Assert.False(viewModel.CanCloseDialog());
    }

    [Fact]
    public void LowerQualityReplacementEnablesExistingDialogPresentation()
    {
        var viewModel = new DownloadContentConflictDialogViewModel();
        var prompt = CreatePrompt(new DownloadQualitySubstitutions(
            new DownloadQualitySubstitution(80, "1080P 高清", 64, "720P 高清"),
            new DownloadQualitySubstitution(30280, "高质量", 30232, "中质量")));

        viewModel.OnDialogOpened(DownloadContentConflictDialogContract.CreateRequest(prompt));

        Assert.True(viewModel.HasQualitySubstitution);
    }

    [Fact]
    public void QualityBatchSummarizesOutcomesAndKeepsEveryAffectedTitle()
    {
        var viewModel = new DownloadContentConflictDialogViewModel();

        viewModel.OnDialogOpened(DownloadContentConflictDialogContract.CreateRequest(
            CreateQualityBatchPrompt()));

        Assert.True(viewModel.IsQualitySubstitutionBatch);
        Assert.False(viewModel.ShowApplyToAll);
        Assert.Equal(
            ["第一批 · 第一集", "第二批 · 第一集", "第三批 · 第一集"],
            viewModel.QualitySubstitutionItems.Select(item => item.PageName).ToArray());
    }

    [Fact]
    public void QualityBatchDecisionAlwaysAppliesToDisplayedItems()
    {
        var viewModel = new DownloadContentConflictDialogViewModel();
        AppDialogResult? result = null;
        viewModel.CloseRequested += (_, value) => result = value;
        viewModel.OnDialogOpened(DownloadContentConflictDialogContract.CreateRequest(
            CreateQualityBatchPrompt()));

        viewModel.SkipPageCommand.Execute(null);

        var decision = Assert.IsType<DownloadContentConflictDecision>(
            Assert.IsType<AppDialogResult>(result).Parameters[DownloadContentConflictDialogContract.DecisionParameter]);
        Assert.Equal(DownloadContentConflictAction.SkipPage, decision.Action);
        Assert.True(decision.ApplyToAll);
    }

    [Fact]
    public async Task NonAcceptedResultFailsClosed()
    {
        var dialogs = new StubDialogService(new AppDialogResult(
            AppDialogOutcome.Canceled,
            new Dictionary<string, object?>()));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DownloadContentConflictDialogContract.ShowAsync(
                dialogs,
                CreatePrompt(),
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AcceptedResultWithoutTypedDecisionFailsClosed()
    {
        var dialogs = new StubDialogService(new AppDialogResult(
            AppDialogOutcome.Accepted,
            new Dictionary<string, object?>()));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DownloadContentConflictDialogContract.ShowAsync(
                dialogs,
                CreatePrompt(),
                TestContext.Current.CancellationToken));
    }

    private static DownloadContentConflictPrompt CreatePrompt(
        DownloadQualitySubstitutions? substitutions = null) => new(
        "page",
        new DownloadContentConflict(
            DownloadContentSelection.All,
            new DownloadMediaCapabilities(DownloadMediaOutputModes.VideoOnly),
            DownloadContentSelection.All with { Audio = false },
            substitutions ?? DownloadQualitySubstitutions.None));

    private static DownloadContentConflictPrompt CreateQualityBatchPrompt()
    {
        static DownloadContentConflictPromptItem CreateItem(
            string pageName,
            int selectedQuality,
            string selectedName) => new(
            pageName,
            new DownloadContentConflict(
                DownloadContentSelection.None with { Video = true },
                new DownloadMediaCapabilities(DownloadMediaOutputModes.VideoOnly),
                DownloadContentSelection.None with { Video = true },
                new DownloadQualitySubstitutions(
                    new DownloadQualitySubstitution(
                        80,
                        "1080P 高清",
                        selectedQuality,
                        selectedName),
                    Audio: null)));

        return DownloadContentConflictPrompt.QualitySubstitutionBatch(
        [
            CreateItem("第一批 · 第一集", 64, "720P 高清"),
            CreateItem("第二批 · 第一集", 64, "720P 高清"),
            CreateItem("第三批 · 第一集", 32, "480P 清晰")
        ]);
    }

    private static PreparedDownloadPage CreatePreviewPage() => new(
        new VideoPage { Name = "page", IsSelected = true },
        new VideoInfoView(),
        new VideoQuality { Quality = 80, QualityFormat = "1080P" },
        "192 kbps",
        new DownloadMediaCapabilities(DownloadMediaOutputModes.AudioVideo | DownloadMediaOutputModes.VideoOnly | DownloadMediaOutputModes.AudioOnly),
        DownloadQualitySubstitutions.None)
    {
        PreferredQuality = new DownloadQualityPreference(80, 30280)
    };

    private static DownloadContentConflictPrompt CreatePreviewPrompt(PreparedDownloadPage page) =>
        DownloadContentConflictPrompt.QualitySubstitutionBatch(
            CreateQualityBatchPrompt().Items,
            [new PreparedDownload([new PreparedDownloadSection(new VideoSection(), [page])])]);

    private sealed class StubDialogService(AppDialogResult result) : IAppDialogService
    {
        public Task<AppDialogResult> ShowAsync(
            AppDialogRequest request,
            CancellationToken cancellationToken = default) => Task.FromResult(result);
    }
}
