using DownKyi.Application.Desktop;
using DownKyi.Application.Diagnostics;
using DownKyi.Application.Lifetime;
using DownKyi.Commands;
using DownKyi.Images;
using DownKyi.Infrastructure.Storage.Database;
using DownKyi.Utils;
using Microsoft.Extensions.Logging;

namespace DownKyi.Services.Download;

internal sealed class DatabaseBackupPresenter
{
    private readonly DatabaseBackupStore _backups;
    private readonly AlertService _alerts;
    private readonly IPlatformLauncher _launcher;
    private readonly IUserNotificationService _notifications;
    private readonly ILogger<DatabaseBackupPresenter> _logger;
    private readonly CancellationToken _shutdown;

    public DatabaseBackupPresenter(
        DatabaseBackupStore backups,
        IAppDialogService dialogs,
        IPlatformLauncher launcher,
        IUserNotificationService notifications,
        ApplicationCancellation lifetime,
        ILogger<DatabaseBackupPresenter> logger)
    {
        _backups = backups;
        _alerts = new AlertService(dialogs);
        _launcher = launcher;
        _notifications = notifications;
        _logger = logger;
        _shutdown = lifetime.ShutdownToken;
        var gate = new DownKyiAsyncCommandGate();
        OpenFolderCommand = new DownKyiAsyncDelegateCommand(() => OpenFolderAsync(_shutdown), logger,
            isCancellationExpected: () => _shutdown.IsCancellationRequested, executionGate: gate);
        ClearCommand = new DownKyiAsyncDelegateCommand(() => ConfirmClearAsync(_shutdown), logger,
            isCancellationExpected: () => _shutdown.IsCancellationRequested, executionGate: gate);
    }

    public DownKyiAsyncDelegateCommand OpenFolderCommand { get; }
    public DownKyiAsyncDelegateCommand ClearCommand { get; }

    public async Task ShowPendingAsync(CancellationToken cancellationToken)
    {
        var openFolder = false;
        try
        {
            var backups = await _backups.ListAsync(cancellationToken).ConfigureAwait(true);
            if (!backups.Any(item => item.ExpiresAt == null)) return;
            var outcome = await _alerts.ShowMessage(
                SystemIcon.Current.Info,
                DictionaryResource.GetString("DatabaseBackupCreated"),
                DictionaryResource.GetString("DatabaseBackupNotice"),
                2,
                DictionaryResource.GetString("OpenDatabaseBackupFolder"),
                DictionaryResource.GetString("DatabaseBackupUnderstood"),
                cancellationToken).ConfigureAwait(true);
            if (outcome == AppDialogOutcome.None || cancellationToken.IsCancellationRequested) return;
            openFolder = outcome == AppDialogOutcome.Accepted;
            await _backups.AcknowledgeAsync(backups, cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogErrorMessage("Database backup notice failed.", e);
            _notifications.Show(DictionaryResource.GetString("DatabaseBackupNoticeFailed"));
        }
        if (openFolder && !cancellationToken.IsCancellationRequested)
            await OpenFolderAsync(cancellationToken).ConfigureAwait(true);
    }

    internal async Task OpenFolderAsync(CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await _launcher.OpenFolderAsync(_backups.GetOrCreateDirectory(), cancellationToken).ConfigureAwait(true))
                return;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogErrorMessage("Opening the database backup folder failed.", e);
        }
        _notifications.Show(DictionaryResource.GetString("OpenFolderFailed"));
    }

    internal async Task ConfirmClearAsync(CancellationToken cancellationToken)
    {
        try
        {
            var backups = await _backups.ListAsync(cancellationToken).ConfigureAwait(true);
            var count = backups.Count(item => item.ExpiresAt != null);
            if (count == 0)
            {
                _notifications.Show(DictionaryResource.GetString("NoDatabaseBackups"));
                return;
            }

            var label = DictionaryResource.GetString("ClearDatabaseBackups");
            var outcome = await _alerts.ShowMessage(
                SystemIcon.Current.Warning, label, DictionaryResource.GetString("ClearDatabaseBackupsConfirmation"),
                2, label, cancellationToken: cancellationToken).ConfigureAwait(true);
            if (outcome != AppDialogOutcome.Accepted) return;

            var removed = await _backups.ClearAsync(backups, cancellationToken).ConfigureAwait(true);
            _notifications.Show(DictionaryResource.GetString(removed == count ? "DatabaseBackupsCleared" : "ClearDatabaseBackupsFailed"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogErrorMessage("Clearing database backups failed.", e);
            _notifications.Show(DictionaryResource.GetString("ClearDatabaseBackupsFailed"));
        }
    }
}
