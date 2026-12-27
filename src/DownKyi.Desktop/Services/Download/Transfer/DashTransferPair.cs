using System;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Core.BiliApi.VideoStream.Models;
using DownKyi.Domain.Downloads;
using DownKyi.Domain.Results;

namespace DownKyi.Services.Download;

internal sealed class DashTransferPair(
    int workerLimit,
    long audioBytes,
    long videoBytes,
    Func<Task<OperationResult<PlayUrl>>> refreshPlayback) : IDisposable
{
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _persistGate = new(1, 1);
    private readonly AdaptiveDownloadSession _session = new(workerLimit, TimeProvider.System, paired: true);
    private readonly Lazy<Task<OperationResult<PlayUrl>>> _refresh = new(refreshPlayback);
    private DownloadProgress _audio = new(0, 0, audioBytes > 0 ? audioBytes : null);
    private DownloadProgress _video = new(0, 0, videoBytes > 0 ? videoBytes : null);
    private PendingProgress? _pending;

    public Task<OperationResult<PlayUrl>> RefreshAsync() => _refresh.Value;

    public DownloadTransferRequest Bind(DownloadTransferRequest request, bool isAudio) =>
        request with
        {
            AdaptiveSession = _session,
            ResumeLengthHint = null,
            PublishProgress = progress =>
            {
                lock (_gate)
                {
                    if (isAudio) _audio = progress;
                    else _video = progress;

                    var received = _audio.DownloadedBytes.GetValueOrDefault() + _video.DownloadedBytes.GetValueOrDefault();
                    var total = _audio.TotalBytes + _video.TotalBytes;
                    var percentage = total > 0 ? 100d * received / total.Value : 0;
                    var combined = DownloadProgressUiUpdater.CreateProgress(
                        percentage, received, total, ActiveSpeed(_audio) + ActiveSpeed(_video));
                    _pending = new PendingProgress(combined, request.PersistProgressAsync);
                    request.PublishProgress(combined);
                }
            },
            PersistProgressAsync = (_, token) => PersistAsync(token)
        };

    public async Task PersistAsync(CancellationToken cancellationToken)
    {
        await _persistGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            PendingProgress? next;
            lock (_gate) next = _pending;
            if (next == null) return;

            await next.WriteAsync(next.Progress, cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                if (ReferenceEquals(next, _pending)) _pending = null;
            }
        }
        finally
        {
            _persistGate.Release();
        }
    }

    public void Dispose() => _persistGate.Dispose();

    private static long ActiveSpeed(DownloadProgress progress) =>
        progress.Percentage >= 100 ? 0 : progress.BytesPerSecond;

    private sealed record PendingProgress(
        DownloadProgress Progress,
        Func<DownloadProgress, CancellationToken, Task> WriteAsync);
}
