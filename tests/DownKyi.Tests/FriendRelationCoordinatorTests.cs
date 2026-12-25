using DownKyi.Application.Desktop;
using DownKyi.Services.Friends;
using DownKyi.ViewModels.Friends;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Tests;

public sealed class FriendRelationCoordinatorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FollowerListReconcilesItsPagerWhenTheLastPageDisappears(bool empty)
    {
        using var settings = new TestSettingsStore();
        var reads = new List<string>();
        var client = new TestBilibiliApiClient
        {
            GetStringAsyncHandler = (request, _) =>
            {
                reads.Add(request.RequestAddress);
                return Task.FromResult(reads.Count switch
                {
                    1 => """{"code":0,"data":{"total":200,"list":[{"mid":100}]}}""",
                    2 when empty => """{"code":0,"data":{"total":0,"list":[]}}""",
                    2 => """{"code":0,"data":{"total":21,"list":[]}}""",
                    3 when !empty => """{"code":0,"data":{"total":21,"list":[{"mid":200}]}}""",
                    _ => throw new InvalidOperationException("The page request was repeated.")
                });
            }
        };
        using var vm = new FollowerViewModel(new TestDesktopInteractionContext(),
            new FriendRelationCoordinator(client), settings.Store, NullLogger<FollowerViewModel>.Instance);
        vm.OnNavigatedTo(new AppNavigationContext(AppNavigationRegion.Main, AppRoute.Follower, AppRoute.Friends,
            null, new AppNavigationParameters(new Dictionary<string, object?> { ["mid"] = 42L, ["isFirst"] = true })));
        Assert.Equal(5, vm.Pager.Count);

        vm.Pager.Current = 5;

        Assert.True(vm.IsEnabled);
        Assert.Equal(empty, vm.NoDataVisibility);
        Assert.Equal(empty ? 0 : 2, vm.Pager.Count);
        Assert.Equal(empty ? 1 : 2, vm.Pager.Current);
        if (!empty)
        {
            Assert.Contains("&pn=2&", reads[2], StringComparison.Ordinal);
            Assert.Equal(200, Assert.Single(vm.Contents).Mid);
        }
    }

    [Fact]
    public async Task PreCanceledRequestsDoNotStartRelationApiWork()
    {
        var coordinator = new FriendRelationCoordinator(new TestBilibiliApiClient());
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => coordinator.LoadFollowingOverviewAsync(42, true, cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => coordinator.LoadFollowingPageAsync(
                42,
                FollowingListKind.All,
                -1,
                1,
                20,
                cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => coordinator.LoadFollowerPageAsync(42, 1, 20, cancellation.Token));
    }
}
