using DownKyi.Application.Desktop;
using DownKyi.Application.Media;
using DownKyi.Core.BiliApi.Users.Models;
using DownKyi.Services;
using DownKyi.Services.Account;
using DownKyi.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Tests;

public sealed class UserSessionCoordinatorTests
{
    [Fact]
    public async Task LeavingTheIndexStopsAnOldResponseFromRestoringLoggedOutAccountSettings()
    {
        var token = TestContext.Current.CancellationToken;
        using var settings = new TestSettingsStore();
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<UserInfoForNavigation?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new UserSessionCoordinator(TestLoginCookieStore.Empty, settings.Store, _ =>
        {
            requestStarted.SetResult();
            return response.Task;
        });
        var tracked = new TrackedRefresh(coordinator);
        var navigation = new StubNavigationService();
        using var viewModel = new IndexViewModel(
            new TestDesktopInteractionContext(navigation), tracked, settings.Store,
            new SearchService(settings.Store, navigation), NullLogger<IndexViewModel>.Instance);
        var context = new AppNavigationContext(AppNavigationRegion.Main, AppRoute.Index,
            AppRoute.Index, null, new AppNavigationParameters());
        viewModel.OnNavigatedTo(context);
        await requestStarted.Task.WaitAsync(token).ConfigureAwait(true);
        viewModel.OnNavigatedFrom(context);
        settings.Store.Update(current => current with
        {
            User = current.User with { IsLogin = false, Mid = -1, Name = string.Empty }
        });

        response.SetResult(new UserInfoForNavigation { Mid = 42, Name = "former", IsLogin = true });
        await tracked.Finished.Task.WaitAsync(token).ConfigureAwait(true);
        Assert.False(settings.Store.Current.User.IsLogin);
        Assert.Equal(-1, settings.Store.Current.User.Mid);
    }

    private sealed class TrackedRefresh(IUserSessionCoordinator inner) : IUserSessionCoordinator
    {
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<UserSessionSnapshot> RefreshAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await inner.RefreshAsync(cancellationToken).ConfigureAwait(true);
            }
            finally
            {
                Finished.TrySetResult();
            }
        }
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(true, "display-name")]
    [InlineData(false, null)]
    [InlineData(false, "stale-name")]
    public void IndexAccountNavigationUsesSavedLoginStateInsteadOfTheDisplayedName(
        bool loggedIn, string? displayedName)
    {
        using var settings = new TestSettingsStore();
        settings.Store.Update(current => current with
        {
            User = current.User with { IsLogin = loggedIn, Mid = loggedIn ? 42 : -1 }
        });
        var coordinator = new RecordingUserSessionCoordinator();
        var navigation = new StubNavigationService();
        using var viewModel = new IndexViewModel(
            new TestDesktopInteractionContext(navigation),
            coordinator,
            settings.Store,
            new SearchService(settings.Store, navigation),
            NullLogger<IndexViewModel>.Instance)
        {
            UserName = displayedName
        };

        viewModel.LoginCommand.Execute(null);

        var request = Assert.Single(navigation.Requests);
        Assert.Equal(loggedIn ? AppRoute.MySpace : AppRoute.Login, request.Route);
        Assert.Equal(AppRoute.Index, request.Parent);
        Assert.Equal(0, coordinator.RefreshCount);
    }

    [Fact]
    public void ConstructingIndexViewModelDoesNotStartAccountWork()
    {
        using var settings = new TestSettingsStore();
        var coordinator = new RecordingUserSessionCoordinator();
        var navigation = new StubNavigationService();
        var searchService = new SearchService(settings.Store, navigation);
        using var viewModel = new IndexViewModel(
            new TestDesktopInteractionContext(navigation),
            coordinator,
            settings.Store,
            searchService,
            NullLogger<IndexViewModel>.Instance);

        Assert.Equal(0, coordinator.RefreshCount);
    }

    [Fact]
    public void IndexSearchCommandAcceptsNullParameterAndNavigatesBvInput()
    {
        using var settings = new TestSettingsStore();
        var coordinator = new RecordingUserSessionCoordinator();
        var navigation = new StubNavigationService();
        var searchService = new SearchService(settings.Store, navigation);
        using var viewModel = new IndexViewModel(
            new TestDesktopInteractionContext(navigation),
            coordinator,
            settings.Store,
            searchService,
            NullLogger<IndexViewModel>.Instance)
        {
            InputText = "BV1G1421D7mL"
        };

        Assert.True(viewModel.InputCommand.CanExecute(null));
        viewModel.InputCommand.Execute(null);

        var request = Assert.Single(navigation.Requests);
        Assert.Equal(AppRoute.VideoDetail, request.Route);
        Assert.Equal(AppRoute.Index, request.Parent);
        var payload = Assert.IsType<VideoNavigationPayload>(request.Parameter);
        Assert.Equal("BV1G1421D7mL", Assert.IsType<BilibiliBvidInput>(payload.Input).Bvid);
        Assert.Equal(string.Empty, viewModel.InputText);
    }

    [Fact]
    public void UnsupportedIndexSearchPreservesInputAndExplainsWhyNothingHappened()
    {
        using var settings = new TestSettingsStore();
        var coordinator = new RecordingUserSessionCoordinator();
        var navigation = new StubNavigationService();
        var interactions = new TestDesktopInteractionContext(navigation);
        var searchService = new SearchService(settings.Store, navigation);
        string? notification = null;
        interactions.Notifications.NotificationRaised += (_, e) => notification = e.Message;
        using var viewModel = new IndexViewModel(
            interactions,
            coordinator,
            settings.Store,
            searchService,
            NullLogger<IndexViewModel>.Instance)
        {
            InputText = "not-a-bilibili-id"
        };

        viewModel.InputCommand.Execute(null);

        Assert.Empty(navigation.Requests);
        Assert.Equal("not-a-bilibili-id", viewModel.InputText);
        Assert.NotNull(notification);
    }

    [Fact]
    public async Task RefreshPreservesCancellationBeforeNetworkWork()
    {
        using var settings = new TestSettingsStore();
        var coordinator = new UserSessionCoordinator(TestLoginCookieStore.Empty,
            settings.Store,
            new TestBilibiliApiClient());
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => coordinator.RefreshAsync(cancellation.Token));
    }

    [Fact]
    public void MissingUserMapsToLoggedOutSettings()
    {
        var settings = UserSessionCoordinator.MapSettings(null);

        Assert.Equal(-1, settings.Mid);
        Assert.Equal(string.Empty, settings.Name);
        Assert.False(settings.IsLogin);
        Assert.False(settings.IsVip);
    }

    [Fact]
    public void NavigationUserMapsStableWbiKeys()
    {
        var settings = UserSessionCoordinator.MapSettings(new UserInfoForNavigation
        {
            Mid = 42,
            Name = "test-user",
            IsLogin = true,
            VipStatus = 1,
            Wbi = new Wbi
            {
                ImageAddress = "https://i.example.test/path/image-key.png?query=ignored",
                SubAddress = "//i.example.test/path/sub-key.jpg"
            }
        });

        Assert.Equal(42, settings.Mid);
        Assert.Equal("test-user", settings.Name);
        Assert.True(settings.IsLogin);
        Assert.True(settings.IsVip);
        Assert.Equal("image-key", settings.ImgKey);
        Assert.Equal("sub-key", settings.SubKey);
    }

    [Fact]
    public async Task RefreshWithoutValidWbiMetadataPreservesExistingKeys()
    {
        const string imgKey = "7cd084941338484aae1ad9425b84077c";
        const string subKey = "4932caff0ff746eab6f01bf08b70ac45";
        using var settings = new TestSettingsStore();
        settings.Store.Update(current => current with
        {
            User = current.User with { ImgKey = imgKey, SubKey = subKey }
        });
        var coordinator = new UserSessionCoordinator(TestLoginCookieStore.Empty,
            settings.Store,
            _ => Task.FromResult<UserInfoForNavigation?>(new UserInfoForNavigation
            {
                Mid = 42,
                Name = "updated-user",
                IsLogin = true,
                Wbi = null
            }));

        await coordinator.RefreshAsync(TestContext.Current.CancellationToken);

        Assert.Equal("updated-user", settings.Store.Current.User.Name);
        Assert.Equal(imgKey, settings.Store.Current.User.ImgKey);
        Assert.Equal(subKey, settings.Store.Current.User.SubKey);
    }

    private sealed class RecordingUserSessionCoordinator : IUserSessionCoordinator
    {
        public int RefreshCount { get; private set; }

        public Task<UserSessionSnapshot> RefreshAsync(CancellationToken cancellationToken)
        {
            RefreshCount++;
            return Task.FromResult(new UserSessionSnapshot(null, false));
        }
    }

    private sealed class StubNavigationService : IAppNavigationService
    {
        public List<AppNavigationRequest> Requests { get; } = [];

        public event EventHandler<AppNavigationChangedEventArgs>? NavigationChanged
        {
            add { }
            remove { }
        }

        public void Navigate(AppNavigationRequest request)
        {
            Requests.Add(request);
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

        public object? GetActiveView(AppNavigationRegion region)
        {
            return null;
        }

        public bool CanGoBack(AppNavigationRegion region)
        {
            return false;
        }

        public void GoBack(AppNavigationRegion region)
        {
        }
    }
}
