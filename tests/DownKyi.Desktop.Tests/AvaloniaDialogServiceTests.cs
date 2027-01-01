using Avalonia.Controls;
using DownKyi.Application.Desktop;
using DownKyi.Application.Lifetime;
using DownKyi.Platform;
using DownKyi.Services.Migration;
using DownKyi.ViewModels.Dialogs;
using DownKyi.Views.Dialogs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Desktop.Tests;

public sealed class AvaloniaDialogServiceTests
{
    [AvaloniaFact]
    public async Task DeferredBatchDecisionReturnsWithoutOpeningDialog()
    {
        var provider = new ServiceCollection().BuildServiceProvider();
        await using var providerScope = provider.ConfigureAwait(true);
        var expected = new AppDialogResult(AppDialogOutcome.Accepted, new Dictionary<string, object?>());
        var service = new AvaloniaDialogService(new DialogContentFactory(provider), new AvaloniaDesktopContext(),
            new CompletedDeferral(expected));
        var result = await service.ShowAsync(new AppDialogRequest(AppDialog.DownloadContentConflict),
            TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.Same(expected, result);
    }

    [AvaloniaFact]
    public async Task SynchronousCloseDuringOpenReturnsWithoutShowingAClosedWindow()
    {
        DesktopTestResources.EnsureDownloadProjectionResources();
        DesktopTestResources.EnsureProductThemeResources();
        var failure = new InvalidOperationException("migration failed");
        var services = new ServiceCollection();
        services.AddSingleton<ILegacyUpgradeCoordinator>(
            new FailedMigrationCoordinator(failure));
        services.AddSingleton<IApplicationLifecycle>(new ApplicationLifecycleStub());
        services.AddSingleton<ILogger<UpgradingDialogViewModel>>(
            NullLogger<UpgradingDialogViewModel>.Instance);
        services.AddTransient<UpgradingDialog>();
        services.AddTransient<UpgradingDialogViewModel>();
        var provider = services.BuildServiceProvider();
        await using var providerScope = provider.ConfigureAwait(true);
        var context = new AvaloniaDesktopContext();
        var owner = new Window();
        context.AttachMainWindow(owner);
        var deferral = new ForwardingDeferral();
        var dialogService = new AvaloniaDialogService(
            new DialogContentFactory(provider),
            context,
            deferral);

        try
        {
            owner.Show();

            var result = await dialogService.ShowAsync(
                new AppDialogRequest(AppDialog.LegacyUpgrade),
                TestContext.Current.CancellationToken).ConfigureAwait(true);

            Assert.Equal(AppDialogOutcome.Rejected, result.Outcome);
            Assert.True(deferral.Called);
            var failureResult = Assert.IsType<LegacyUpgradeResult>(
                result.Parameters[UpgradingDialogViewModel.FailureResultParameter]);
            Assert.Same(failure, failureResult.Failure);
        }
        finally
        {
            owner.Close();
        }
    }

    private sealed class FailedMigrationCoordinator(Exception failure)
        : ILegacyUpgradeCoordinator
    {
        public Task<bool> IsUpgradeRequiredAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<LegacyUpgradeResult> UpgradeAsync(
            IProgress<LegacyUpgradeProgress> progress,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new LegacyUpgradeResult(
                LegacyUpgradeOutcome.Failed,
                "migration failed",
                failure));
        }
    }

    private sealed class CompletedDeferral(AppDialogResult result) : IBackgroundDialogDeferral
    {
        public Task<AppDialogResult> ShowAsync(AppDialogRequest request,
            Func<CancellationToken, Task<AppDialogResult>> showDialog, CancellationToken cancellationToken) =>
            Task.FromResult(result);
    }

    private sealed class ForwardingDeferral : IBackgroundDialogDeferral
    {
        public bool Called { get; private set; }

        public Task<AppDialogResult> ShowAsync(AppDialogRequest request,
            Func<CancellationToken, Task<AppDialogResult>> showDialog, CancellationToken cancellationToken)
        {
            Called = true;
            return showDialog(cancellationToken);
        }
    }

    private sealed class ApplicationLifecycleStub : IApplicationLifecycle
    {
        public Task RequestShutdownAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task ExitAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<bool> RestartAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }
}
