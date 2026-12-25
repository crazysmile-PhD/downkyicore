using Avalonia.Controls;
using Avalonia.Markup.Xaml.Styling;
using DownKyi.Application.Desktop;
using DownKyi.Application.Lifetime;
using DownKyi.Application.Time;
using DownKyi.Infrastructure.Storage.Database;
using DownKyi.Infrastructure.Time;
using DownKyi.Services;
using DownKyi.Services.Download;
using DownKyi.ViewModels.Dialogs;
using DownKyi.Views.Dialogs;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Desktop.Tests;

public sealed class DatabaseBackupPresentationTests
{
    [Fact]
    public async Task RunningApplicationCleansUpAtTheDeadlineWithoutAnotherStartup()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("downkyi-retention-");
        using var lifetime = new ApplicationCancellation();
        var clock = new MaintenanceClock();
        var store = new DatabaseBackupStore(Path.Combine(root.FullName, "Download.db"), clock);
        var service = new StorageMaintenanceHostedService(lifetime,
            NullLogger<StorageMaintenanceHostedService>.Instance, store, clock);
        try
        {
            await File.WriteAllTextAsync(store.GetMigrationBackupPath(), "snapshot", token).ConfigureAwait(true);
            await store.AcknowledgeAsync(await store.ListAsync(token).ConfigureAwait(true), token).ConfigureAwait(true);
            await service.StartAsync(token).ConfigureAwait(true);
            var delay = await clock.FirstDelay.Task.WaitAsync(token).ConfigureAwait(true);
            Assert.Equal(TimeSpan.FromDays(3), delay);
            Assert.Single(await store.ListAsync(token).ConfigureAwait(true));
            clock.Advance(delay);
            await clock.NextDelay.Task.WaitAsync(token).ConfigureAwait(true);
            Assert.Empty(await store.ListAsync(token).ConfigureAwait(true));
        }
        finally
        {
            await service.StopAsync(token).ConfigureAwait(true);
            root.Delete(recursive: true);
        }
    }

    private sealed class MaintenanceClock : IClock
    {
        private readonly TaskCompletionSource _advance = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<TimeSpan> FirstDelay { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource NextDelay { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DateTimeOffset UtcNow { get; private set; } = DateTimeOffset.UnixEpoch;

        public void Advance(TimeSpan interval)
        {
            UtcNow += interval;
            _advance.SetResult();
        }

        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            if (FirstDelay.TrySetResult(delay)) return _advance.Task.WaitAsync(cancellationToken);
            NextDelay.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    [AvaloniaFact]
    public async Task ForcedShutdownLeavesTheNoticePendingAndDoesNotAuthorizeClearing()
    {
        DesktopTestResources.EnsureDownloadProjectionResources();
        DesktopTestResources.EnsureProductThemeResources();
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("downkyi-notice-");
        using var lifetime = new ApplicationCancellation();
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            var store = new DatabaseBackupStore(Path.Combine(root.FullName, "Download.db"), new SystemClock());
            await File.WriteAllTextAsync(store.GetMigrationBackupPath(), "snapshot", token).ConfigureAwait(true);
            var ui = new BackupUi { Accept = true, OnDecision = shutdown.Cancel };
            var presenter = new DatabaseBackupPresenter(store, ui, ui, ui, lifetime, NullLogger<DatabaseBackupPresenter>.Instance);
            await presenter.ShowPendingAsync(shutdown.Token).ConfigureAwait(true);
            Assert.Null(Assert.Single(await store.ListAsync(token).ConfigureAwait(true)).ExpiresAt);
            Assert.Empty(ui.Opened);
            await presenter.ConfirmClearAsync(token).ConfigureAwait(true);
            Assert.Single(ui.Dialogs);
            Assert.Single(await store.ListAsync(token).ConfigureAwait(true));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task OneNoticeCoversNewBackupsAndClearingRequiresAnExplicitConfirmation()
    {
        var token = TestContext.Current.CancellationToken;
        var application = DesktopTestResources.EnsureProductThemeResources();
        var language = new ResourceInclude(new Uri("avares://DownKyi.Desktop/"))
        {
            Source = new Uri("avares://DownKyi.Desktop/Languages/zh-TW.axaml")
        };
        application.Resources.MergedDictionaries.Add(language);
        using var lifetime = new ApplicationCancellation();
        var root = Directory.CreateTempSubdirectory("downkyi-backup-");
        try
        {
            var database = Path.Combine(root.FullName, "Data.db");
            var store = new DatabaseBackupStore(database, new SystemClock());
            var ui = new BackupUi();
            DatabaseBackupPresenter Presenter() => new(new DatabaseBackupStore(database, new SystemClock()),
                ui, ui, ui, lifetime, NullLogger<DatabaseBackupPresenter>.Instance);
            var presenter = Presenter();
            await presenter.ShowPendingAsync(token).ConfigureAwait(true);
            Assert.Empty(ui.Dialogs);
            var folder = store.GetOrCreateDirectory();
            await File.WriteAllTextAsync(Path.Combine(folder, "Data.db.schema-20261025T230000000Z.bak"), "schema", token).ConfigureAwait(true);
            var migrated = new DatabaseBackupStore(Path.Combine(root.FullName, "Download.db"), new SystemClock()).GetMigrationBackupPath();
            await File.WriteAllTextAsync(migrated, "legacy", token).ConfigureAwait(true);
            await File.WriteAllTextAsync(Path.Combine(folder, "mine.bak"), "user copy", token).ConfigureAwait(true);
            ui.Accept = true;
            await presenter.ShowPendingAsync(token).ConfigureAwait(true);
            var notice = Assert.Single(ui.Dialogs);
            Assert.Equal("已備份原始資料庫", notice.Title);
            Assert.Equal("此備份供進階資料修復使用，程式目前不支援直接還原。\n\n備份將於三天後自動清除，如有需要請自行保存。", notice.Message);
            Assert.Equal("開啟備份資料夾", notice.ConfirmLabel);
            Assert.Equal("知道了", notice.CancelLabel);
            Assert.Equal(folder, Assert.Single(ui.Opened));
            var restarted = Presenter();
            await restarted.ShowPendingAsync(token).ConfigureAwait(true);
            Assert.Single(ui.Dialogs);
            ui.Accept = false;
            await restarted.ConfirmClearAsync(token).ConfigureAwait(true);
            Assert.Equal("清除備份", ui.Dialogs[1].ConfirmLabel);
            Assert.Equal("取消", ui.Dialogs[1].CancelLabel);
            Assert.Equal(2, (await store.ListAsync(token).ConfigureAwait(true)).Count);
            ui.Accept = true;
            await restarted.ConfirmClearAsync(token).ConfigureAwait(true);
            Assert.Empty(await store.ListAsync(token).ConfigureAwait(true));
            Assert.Equal("mine.bak", Path.GetFileName(Assert.Single(Directory.GetFiles(folder))));
            await restarted.ConfirmClearAsync(token).ConfigureAwait(true);
            Assert.Equal(3, ui.Dialogs.Count);
            Assert.Equal("目前沒有可清除的資料庫備份。", ui.Messages.Last());

            ui.Accept = false;
            await File.WriteAllTextAsync(migrated, "later", token).ConfigureAwait(true);
            await restarted.ShowPendingAsync(token).ConfigureAwait(true);
            await Presenter().ShowPendingAsync(token).ConfigureAwait(true);
            Assert.Equal(4, ui.Dialogs.Count);
            Assert.Single(ui.Opened);
            Assert.NotNull(Assert.Single(await store.ListAsync(token).ConfigureAwait(true)).ExpiresAt);
        }
        finally
        {
            application.Resources.MergedDictionaries.Remove(language);
            root.Delete(recursive: true);
        }
    }

    private sealed class BackupUi : IAppDialogService, IPlatformLauncher, IUserNotificationService
    {
        public bool Accept { get; set; }
        public Action? OnDecision { get; init; }
        public List<AlertDialogViewModel> Dialogs { get; } = [];
        public List<string> Opened { get; } = [];
        public List<string> Messages { get; } = [];

        public event EventHandler<UserNotificationEventArgs>? NotificationRaised
        {
            add { }
            remove { }
        }

        public void Show(string message) => Messages.Add(message);

        public Task<AppDialogResult> ShowAsync(AppDialogRequest request, CancellationToken cancellationToken = default)
        {
            Assert.Equal(AppDialog.Alert, request.Dialog);
            var alert = new AlertDialogViewModel();
            alert.OnDialogOpened(request);
            Dialogs.Add(alert);
            var view = new AlertDialog { DataContext = alert };
            var confirm = view.FindControl<Button>("ConfirmAlertButton")!;
            var cancel = view.FindControl<Button>("CancelAlertButton")!;
            Assert.Equal(alert.ConfirmLabel, confirm.Content);
            Assert.Equal(alert.CancelLabel, cancel.Content);
            AppDialogResult? result = null;
            alert.CloseRequested += (_, decision) => result = decision;
            (Accept ? confirm : cancel).Command!.Execute(null);
            OnDecision?.Invoke();
            return Task.FromResult(Assert.IsType<AppDialogResult>(result));
        }

        public Task<bool> OpenFolderAsync(string path, CancellationToken cancellationToken = default)
        {
            Assert.True(Directory.Exists(path));
            Opened.Add(path);
            return Task.FromResult(true);
        }

        public Task<bool> OpenFileAsync(string path, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> OpenUriAsync(Uri uri, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
