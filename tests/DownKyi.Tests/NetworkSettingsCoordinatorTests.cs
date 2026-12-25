using DownKyi.Application.Desktop;
using DownKyi.Application.Lifetime;
using DownKyi.Application.Settings;
using DownKyi.Services.Settings;

namespace DownKyi.Tests;

public sealed class NetworkSettingsCoordinatorTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CorrectedCustomProxyKeepsSelectedModeAfterReload(bool invalidFirst)
    {
        var token = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), $"downkyi-review-network-{Guid.NewGuid():N}.json");
        try
        {
            using var store = new DownKyi.Infrastructure.Settings.SettingsStore(path);
            store.Update(s => s with
            {
                Network = s.Network with { NetworkProxy = NetworkProxy.Custom, CustomNetworkProxy = "http://localhost:8080" }
            });
            var notifications = new RecordingNotificationService();
            var coordinator = new NetworkSettingsCoordinator(store, notifications,
                new StubDialogService(AppDialogOutcome.Canceled), new StubApplicationLifecycle());
            using var vm = new DownKyi.ViewModels.Settings.NetworkViewModel(
                new TestDesktopInteractionContext(), coordinator,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<DownKyi.ViewModels.Settings.NetworkViewModel>.Instance);
            vm.OnNavigatedTo(new AppNavigationContext(AppNavigationRegion.Settings, AppRoute.SettingsNetwork,
                AppRoute.Settings, null, new AppNavigationParameters()));
            Assert.Equal(NetworkProxy.Custom, vm.NetworkProxy);
            if (invalidFirst)
            {
                vm.CustomNetworkProxy = "broken";
                vm.CustomNetworkProxyCommand.Execute(vm.CustomNetworkProxy);
                Assert.Equal(NetworkProxy.Custom, store.Current.Network.NetworkProxy);
                Assert.Equal("http://localhost:8080", store.Current.Network.CustomNetworkProxy);
                Assert.Equal(NetworkProxy.Custom, vm.NetworkProxy);
            }
            const string corrected = "http://localhost:8181";
            vm.CustomNetworkProxy = corrected;
            vm.CustomNetworkProxyCommand.Execute(corrected);
            Assert.Equal(NetworkProxy.Custom, vm.NetworkProxy);
            Assert.Equal(corrected, store.Current.Network.CustomNetworkProxy);
            Assert.Equal(invalidFirst ? 2 : 1, notifications.Messages.Count);
            await store.FlushAsync(token).ConfigureAwait(true);
            using var reopened = new DownKyi.Infrastructure.Settings.SettingsStore(path);
            Assert.Equal(corrected, reopened.Current.Network.CustomNetworkProxy);
            Assert.Equal(NetworkProxy.Custom, reopened.Current.Network.NetworkProxy);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void OptionsAreStableImmutableRanges()
    {
        var options = NetworkSettingsOptions.Default;

        Assert.Equal(Enumerable.Range(1, 10), options.MaxCurrentDownloads);
        Assert.Equal(Enumerable.Range(1, 32), options.Splits);
    }

    [Fact]
    public void ApplyPersistsValidatedSettingsAndReportsTheResult()
    {
        using var settings = new TestSettingsStore();
        var notifications = new RecordingNotificationService();
        var coordinator = CreateCoordinator(settings, notifications: notifications);

        var applied = coordinator.Apply(
            network => network with { MaxCurrentDownloads = 6 },
            network => network.MaxCurrentDownloads == 6,
            showFeedback: true);

        Assert.True(applied);
        Assert.Equal(6, settings.Store.Current.Network.MaxCurrentDownloads);
        Assert.Single(notifications.Messages);
    }

    [Fact]
    public async Task InitializationUpdateSuppressesFeedbackAndRestartPrompt()
    {
        using var settings = new TestSettingsStore();
        var notifications = new RecordingNotificationService();
        var dialogs = new StubDialogService(AppDialogOutcome.Accepted);
        var lifecycle = new StubApplicationLifecycle();
        var coordinator = CreateCoordinator(settings, notifications, dialogs, lifecycle);

        var applied = await coordinator.ApplyWithRestartPromptAsync(
            network => network with { Split = 12 },
            network => network.Split == 12,
            showFeedback: false,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(applied);
        Assert.Empty(notifications.Messages);
        Assert.Equal(0, dialogs.ShowCount);
        Assert.Equal(0, lifecycle.RestartCount);
    }

    [Fact]
    public async Task RejectedValidatedValueDoesNotPromptForRestart()
    {
        using var settings = new TestSettingsStore();
        var notifications = new RecordingNotificationService();
        var dialogs = new StubDialogService(AppDialogOutcome.Accepted);
        var lifecycle = new StubApplicationLifecycle();
        var coordinator = CreateCoordinator(settings, notifications, dialogs, lifecycle);

        var applied = await coordinator.ApplyWithRestartPromptAsync(
            network => network with { MaxCurrentDownloads = 0 },
            network => network.MaxCurrentDownloads == 0,
            showFeedback: true,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(applied);
        Assert.NotEqual(0, settings.Store.Current.Network.MaxCurrentDownloads);
        Assert.Single(notifications.Messages);
        Assert.Equal(0, dialogs.ShowCount);
        Assert.Equal(0, lifecycle.RestartCount);
    }

    [Fact]
    public async Task AcceptedRestartPromptRequestsOneRestart()
    {
        using var settings = new TestSettingsStore();
        var dialogs = new StubDialogService(AppDialogOutcome.Accepted);
        var lifecycle = new StubApplicationLifecycle();
        var coordinator = CreateCoordinator(
            settings,
            dialogs: dialogs,
            lifecycle: lifecycle);

        var applied = await coordinator.ApplyWithRestartPromptAsync(
            network => network with { NetworkProxy = NetworkProxy.System },
            network => network.NetworkProxy == NetworkProxy.System,
            showFeedback: true,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(applied);
        Assert.Equal(1, dialogs.ShowCount);
        Assert.Equal(1, lifecycle.RestartCount);
    }

    private static NetworkSettingsCoordinator CreateCoordinator(
        TestSettingsStore settings,
        RecordingNotificationService? notifications = null,
        StubDialogService? dialogs = null,
        StubApplicationLifecycle? lifecycle = null)
    {
        return new NetworkSettingsCoordinator(
            settings.Store,
            notifications ?? new RecordingNotificationService(),
            dialogs ?? new StubDialogService(AppDialogOutcome.Canceled),
            lifecycle ?? new StubApplicationLifecycle());
    }

    private sealed class RecordingNotificationService : IUserNotificationService
    {
        public event EventHandler<UserNotificationEventArgs>? NotificationRaised;

        public List<string> Messages { get; } = [];

        public void Show(string message)
        {
            Messages.Add(message);
            NotificationRaised?.Invoke(this, new UserNotificationEventArgs(message));
        }
    }

    private sealed class StubDialogService(AppDialogOutcome outcome) : IAppDialogService
    {
        public int ShowCount { get; private set; }

        public Task<AppDialogResult> ShowAsync(
            AppDialogRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ShowCount++;
            return Task.FromResult(new AppDialogResult(
                outcome,
                new Dictionary<string, object?>()));
        }
    }

    private sealed class StubApplicationLifecycle : IApplicationLifecycle
    {
        public int RestartCount { get; private set; }

        public Task RequestShutdownAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public Task ExitAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public Task<bool> RestartAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RestartCount++;
            return Task.FromResult(true);
        }
    }
}
