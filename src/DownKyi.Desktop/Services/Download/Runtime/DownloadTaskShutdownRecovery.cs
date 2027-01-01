using System;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Downloads;

namespace DownKyi.Services.Download;

internal sealed class DownloadTaskShutdownRecovery
{
    private readonly IDownloadTaskLookup _tasks;
    private readonly DownloadTaskStateWriter _stateWriter;

    public DownloadTaskShutdownRecovery(
        IDownloadTaskLookup tasks,
        DownloadTaskStateWriter stateWriter)
    {
        _tasks = tasks ?? throw new ArgumentNullException(nameof(tasks));
        _stateWriter = stateWriter ?? throw new ArgumentNullException(nameof(stateWriter));
    }

    public async Task PersistAsync()
    {
        var ids = await _tasks.GetInterruptedIdsAsync(CancellationToken.None).ConfigureAwait(false);
        foreach (var id in ids)
        {
            await _stateWriter.RecoverInterruptedAsync(id, CancellationToken.None).ConfigureAwait(false);
        }
    }
}
