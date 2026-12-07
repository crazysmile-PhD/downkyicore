using System;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Desktop;
using DownKyi.Platform;

namespace DownKyi.Services.Media;

internal sealed class ContentDownloadBatchDialogScope(IInlineDialogContentFactory? contentFactory = null) : IBackgroundDialogDeferral
{
    private readonly AsyncLocal<ContentDownloadBatch?> _current = new();

    public ContentDownloadBatch? Current => _current.Value;

    public Task<AppDialogResult> ShowAsync(AppDialogRequest request,
        Func<CancellationToken, Task<AppDialogResult>> showDialog, CancellationToken cancellationToken) =>
        Current?.WaitForUserAsync(request, showDialog, cancellationToken, contentFactory) ?? showDialog(cancellationToken);

    public IDisposable Enter(ContentDownloadBatch batch)
    {
        var previous = _current.Value;
        _current.Value = batch;
        return new Scope(() => _current.Value = previous);
    }

    private sealed class Scope(Action exit) : IDisposable
    {
        public void Dispose() => exit();
    }
}
