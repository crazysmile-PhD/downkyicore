using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using DownKyi.Application.Desktop;
using DownKyi.Core.BiliApi.Login.Models;
using DownKyi.Infrastructure.Storage;
using DownKyi.Services.Account;
using DownKyi.ViewModels;
using DownKyi.Views;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Desktop.Tests;

public sealed class LoginResponsiveLayoutTests
{
    [AvaloniaFact]
    public async Task ExpiredScanCannotCoverAnUnscannedReplacementCode()
    {
        var app = DesktopTestResources.EnsureProductThemeResources();
        var fluent = new FluentTheme();
        app.Styles.Insert(0, fluent);
        using var coordinator = new ExpirySequence();
        var renderer = new CountingRenderer();
        using var viewModel = new LoginViewModel(new LoginInteractions(), coordinator,
            renderer, NullLogger<LoginViewModel>.Instance);
        var context = new AppNavigationContext(AppNavigationRegion.Main, AppRoute.Login,
            AppRoute.Index, null, new AppNavigationParameters());
        var view = new ViewLogin { DataContext = viewModel };
        var window = new Window { Content = view, Width = 800, Height = 550 };
        window.Show();
        var image = view.FindControl<Image>("NameLoginQrCode")!;
        var scan = view.FindControl<Border>("NameLoginQrCodeStatus")!;
        var message = view.FindControl<TextBlock>("LoginScannedMessage")!;
        var scannedFirst = false;
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LoginViewModel.LoginQrCodeStatus) && viewModel.LoginQrCodeStatus)
                scannedFirst = renderer.RenderCount == 1;
            if (e.PropertyName == nameof(LoginViewModel.LoginQrCode) && renderer.RenderCount == 2)
                second.TrySetResult();
        };
        viewModel.OnNavigatedTo(context);
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(viewModel.LoginQrCode);
            var first = viewModel.LoginQrCode;
            Assert.False(scan.IsVisible);
            Assert.False(message.IsVisible);
            Assert.False(viewModel.LoginQrCodeStatus);
            Assert.Equal(1.0, viewModel.LoginQrCodeOpacity);
            await second.Task.WaitAsync(TimeSpan.FromSeconds(12), TestContext.Current.CancellationToken)
                .ConfigureAwait(true);
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(viewModel.LoginQrCode);
            await coordinator.FreshUnscanned.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)
                .ConfigureAwait(true);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.True(scannedFirst);
            Assert.NotSame(first, viewModel.LoginQrCode);
            Assert.Same(viewModel.LoginQrCode, image.Source);
            Assert.False(scan.IsVisible);
            Assert.False(message.IsVisible);
            Assert.Equal(1, image.Opacity);
            Assert.False(viewModel.LoginQrCodeStatus);
            Assert.Equal(1, viewModel.LoginQrCodeOpacity);
        }
        finally
        {
            viewModel.OnNavigatedFrom(context);
            window.Close();
            app.Styles.Remove(fluent);
        }
        Assert.False(viewModel.LoginQrCodeStatus);
        Assert.Equal(1.0, viewModel.LoginQrCodeOpacity);
    }

    private sealed class LoginInteractions : IDesktopInteractionContext, IUserNotificationService
    {
        public IUserNotificationService Notifications => this;
        public IAppNavigationService Navigation => null!;
        public IAppDialogService Dialogs => null!;
        public event EventHandler<UserNotificationEventArgs>? NotificationRaised;
        public void Show(string message) => NotificationRaised?.Invoke(this, new UserNotificationEventArgs(message));
    }

    private sealed class ExpirySequence : ILoginCoordinator
    {
        public TaskCompletionSource FreshUnscanned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _generation;
        private int _poll;
        public Task<LoginUrlOrigin?> RequestLoginUrlAsync(CancellationToken cancellationToken)
        {
            var id = ++_generation;
            return Task.FromResult<LoginUrlOrigin?>(new LoginUrlOrigin
            {
                Data = new LoginUrl { QrCodeAddress = $"https://example.invalid/q/{id}", QrcodeKey = $"test-{id}" }
            });
        }
        public Task<LoginStatusResult?> GetLoginStatusAsync(string qrcodeKey, CancellationToken cancellationToken)
        {
            var code = ++_poll switch { 1 => 86090, 2 => 86038, _ => 86101 };
            if (_generation == 2 && code == 86101) FreshUnscanned.TrySetResult();
            return Task.FromResult<LoginStatusResult?>(new LoginStatusResult(
                new LoginStatus { Data = new LoginStatusData { Code = code } }, []));
        }
        public Task<bool> SaveLoginCookiesAsync(LoginStatusResult loginStatus, Uri redirectUri,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> CommitLoginCookiesAsync(IReadOnlyList<DownKyiCookie> cookies,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private sealed class CountingRenderer : ILoginQrCodeRenderer
    {
        public int RenderCount { get; private set; }
        public Avalonia.Media.Imaging.Bitmap Render(Uri loginUri)
        {
            RenderCount++;
            return new LoginQrCodeRenderer().Render(loginUri);
        }
    }

    [AvaloniaFact]
    public void ResizingPreservesMaskedInputAndKeepsQrCodeReadableAcrossThemes()
    {
        var application = DesktopTestResources.EnsureProductThemeResources();
        var originalTheme = application.RequestedThemeVariant;
        var fluent = new FluentTheme();
        application.Styles.Insert(0, fluent);
        using var coordinator = new LoginCoordinatorStub();
        using var viewModel = new LoginViewModel(
            new InteractionStub(), coordinator, new LoginQrCodeRenderer(), NullLogger<LoginViewModel>.Instance)
        {
            LoginQrCode = new LoginQrCodeRenderer().Render(new Uri("https://example.invalid/qr-layout-test")),
            LoginQrCodeOpacity = 1
        };
        var view = new ViewLogin { DataContext = viewModel };
        var window = new Window { Content = view, Width = 800, Height = 550 };
        try
        {
            window.Show();
            var input = view.FindControl<TextBox>("BrowserCookieInput")!;
            var login = view.FindControl<Button>("BrowserCookieLoginButton")!;
            var qr = view.FindControl<Image>("NameLoginQrCode")!;
            var paper = view.FindControl<Border>("LoginQrPaper")!;
            var scan = view.FindControl<Border>("NameLoginQrCodeStatus")!;
            input.Text = "synthetic-input-preserved-on-resize";
            Assert.True(input.Focus());
            foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                application.RequestedThemeVariant = theme;
                foreach (var size in new[] { new Size(798, 518), new Size(960, 1000), new Size(999, 760), new Size(1000, 760), new Size(1440, 900), new Size(1920, 1080), new Size(800, 550) })
                {
                    window.Width = size.Width;
                    window.Height = size.Height;
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    foreach (var control in new Control[] { paper, input, login })
                    {
                        var position = control.TranslatePoint(default, view)!.Value;
                        Assert.InRange(position.X, 0, view.Bounds.Width - control.Bounds.Width + 0.5);
                        Assert.InRange(position.Y, 0, view.Bounds.Height - control.Bounds.Height + 0.5);
                    }
                    Assert.Equal(new Size(200, 200), qr.Bounds.Size);
                    Assert.Equal(Colors.White, Assert.IsAssignableFrom<ISolidColorBrush>(paper.Background).Color);
                    Assert.True(paper.Padding.Left >= 16);
                    Assert.True(input.IsFocused);
                    Assert.Equal('●', input.PasswordChar);
                    Assert.Equal("synthetic-input-preserved-on-resize", viewModel.BrowserCookieHeader);
                    Assert.Same(viewModel.BrowserCookieLoginCommand, login.Command);
                    Assert.True(login.IsEffectivelyEnabled);
                    Assert.False(scan.IsVisible);
                }
            }
            viewModel.LoginQrCodeStatus = true;
            viewModel.LoginQrCodeOpacity = 0.3;
            window.UpdateLayout();
            Assert.True(scan.IsVisible);
            Assert.True(view.FindControl<TextBlock>("LoginScannedMessage")!.IsVisible);
            Assert.Equal(0.3, qr.Opacity);
        }
        finally
        {
            window.Close();
            application.RequestedThemeVariant = originalTheme;
            application.Styles.Remove(fluent);
        }
    }

    private sealed class InteractionStub : IDesktopInteractionContext
    {
        public IUserNotificationService Notifications => null!;
        public IAppNavigationService Navigation => null!;
        public IAppDialogService Dialogs => null!;
    }

    private sealed class LoginCoordinatorStub : ILoginCoordinator
    {
        public Task<LoginUrlOrigin?> RequestLoginUrlAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<LoginStatusResult?> GetLoginStatusAsync(string qrcodeKey, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> SaveLoginCookiesAsync(LoginStatusResult loginStatus, Uri redirectUri, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> CommitLoginCookiesAsync(IReadOnlyList<DownKyiCookie> cookies, CancellationToken cancellationToken) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
