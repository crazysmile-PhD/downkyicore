using DownKyi.Application.Desktop;
using DownKyi.Domain.Downloads;
using DownKyi.Models;
using DownKyi.Services.Download;
using DownKyi.ViewModels.DownloadManager;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Tests;

public sealed class DownloadBatchCommandTests
{
    [Fact]
    public void FailureDetailsAreExpandedOnlyWhenRequestedByTheUser()
    {
        using var viewModel = new DownloadingViewModel(
            new TestDesktopInteractionContext(),
            new DownloadListState(),
            new BlockingCoordinator(),
            NullLogger<DownloadingViewModel>.Instance);
        var item = new DownloadingItem
        {
            Failure = new DownloadFailure("download.transfer.http-403", "下载失败", true),
            Downloading = new Downloading { DownloadStatus = DownloadStatus.DownloadFailed }
        };

        Assert.False(item.IsFailureDetailsExpanded);

        viewModel.ToggleFailureDetailsCommand.Execute(item);
        Assert.True(item.IsFailureDetailsExpanded);

        viewModel.ToggleFailureDetailsCommand.Execute(item);
        Assert.False(item.IsFailureDetailsExpanded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SingleTaskToggleRejectsRepeatedClicksWhileKeepingDeleteAvailable(bool resume)
    {
        var coordinator = new BlockingCoordinator();
        using var viewModel = new DownloadingViewModel(
            new TestDesktopInteractionContext(),
            new DownloadListState(),
            coordinator,
            NullLogger<DownloadingViewModel>.Instance);
        var item = new DownloadingItem
        {
            Downloading = new Downloading { DownloadStatus = resume ? DownloadStatus.Pause : DownloadStatus.Downloading }
        };

        var toggle = viewModel.ToggleDownloadingCommand;
        var available = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        toggle.CanExecuteChanged += (_, _) =>
        {
            if (toggle.CanExecute(item)) available.TrySetResult();
        };
        toggle.Execute(null);
        Assert.True(toggle.CanExecute(item));
        toggle.Execute(item);
        Assert.False(toggle.CanExecute(item));
        Assert.True(viewModel.DeleteCommand.CanExecute(item));
        toggle.Execute(item);

        Assert.Same(item, Assert.Single(coordinator.Toggled));
        coordinator.AllowCompletion.TrySetResult();
        await available.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(toggle.CanExecute(item));
        Assert.Single(coordinator.Toggled);
    }

    [Fact]
    public void PauseResumePauseClicksAreAllForwardedWhileEarlierBatchesRun()
    {
        var coordinator = new BlockingCoordinator();
        using var viewModel = new DownloadingViewModel(
            new TestDesktopInteractionContext(),
            new DownloadListState(),
            coordinator,
            NullLogger<DownloadingViewModel>.Instance);

        viewModel.PauseAllDownloadingCommand.Execute(null);
        viewModel.ContinueAllDownloadingCommand.Execute(null);
        viewModel.PauseAllDownloadingCommand.Execute(null);

        Assert.Equal(["pause", "resume", "pause"], coordinator.Operations);
        coordinator.AllowCompletion.TrySetResult();
    }

    private sealed class BlockingCoordinator : IDownloadManagerCoordinator
    {
        public List<string> Operations { get; } = [];
        public List<DownloadingItem> Toggled { get; } = [];

        public TaskCompletionSource AllowCompletion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task PauseAllAsync(CancellationToken cancellationToken = default)
        {
            Operations.Add("pause");
            return AllowCompletion.Task;
        }

        public Task ResumeAllAsync(CancellationToken cancellationToken = default)
        {
            Operations.Add("resume");
            return AllowCompletion.Task;
        }

        public Task ToggleAsync(
            DownloadingItem item,
            CancellationToken cancellationToken = default)
        {
            Toggled.Add(item);
            return AllowCompletion.Task;
        }

        public Task DeleteAsync(
            DownloadingItem item,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DeleteAllAsync(
            IEnumerable<DownloadingItem> items,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task ClearDownloadedAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task LoadDownloadedCountAsync() => Task.CompletedTask;

        public Task LoadDownloadedHistoryAsync() => Task.CompletedTask;

        public Task LoadMoreDownloadedHistoryAsync() => Task.CompletedTask;

        public Task RemoveDownloadedAsync(
            DownloadedItem item,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<DownloadArtifactOpenResult> OpenVideoAsync(
            DownloadedItem item,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(DownloadArtifactOpenResult.Opened);

        public Task<DownloadArtifactOpenResult> OpenFolderAsync(
            DownloadedItem item,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(DownloadArtifactOpenResult.Opened);
    }
}
