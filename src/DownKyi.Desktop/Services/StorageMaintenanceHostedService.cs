using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Diagnostics;
using DownKyi.Application.Lifetime;
using DownKyi.Application.Time;
using DownKyi.Infrastructure.Storage;
using DownKyi.Infrastructure.Storage.Database;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DownKyi.Services;

internal sealed class StorageMaintenanceHostedService : IHostedService
{
    private readonly ApplicationCancellation _applicationCancellation;
    private readonly ILogger<StorageMaintenanceHostedService> _logger;
    private readonly DatabaseBackupStore _backups;
    private readonly IClock _clock;
    private Task? _maintenanceTask;

    public StorageMaintenanceHostedService(
        ApplicationCancellation applicationCancellation,
        ILogger<StorageMaintenanceHostedService> logger,
        DatabaseBackupStore backups,
        IClock clock)
    {
        _applicationCancellation = applicationCancellation;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _backups = backups;
        _clock = clock;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _maintenanceTask ??= RunMaintenanceAsync(_applicationCancellation.ShutdownToken);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _applicationCancellation.RequestShutdownAsync().ConfigureAwait(false);
        if (_maintenanceTask == null)
        {
            return;
        }

        await _maintenanceTask.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RunMaintenanceAsync(CancellationToken cancellationToken)
    {
        try
        {
            await ApplicationStorage.RunMaintenanceAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogErrorMessage("Storage maintenance failed.", e);
        }

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TimeSpan delay;
                try
                {
                    delay = await _backups.RemoveExpiredAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    _logger.LogErrorMessage("Database backup cleanup failed.", e);
                    delay = TimeSpan.FromHours(1);
                }
                await _clock.DelayAsync(delay, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
    }
}
