namespace DownKyi.Application.Lifetime;

public sealed class AsyncOperationGate(SemaphoreSlim semaphore) : IDisposable
{
    private readonly Lock _lifetime = new();
    private readonly SemaphoreSlim _slot = semaphore ?? throw new ArgumentNullException(nameof(semaphore));
    private volatile bool _closed;
    private int _participants;

    public async Task WaitAsync(CancellationToken cancellationToken)
    {
        lock (_lifetime)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            _participants++;
        }

        var acquired = false;
        try
        {
            await _slot.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;
            ObjectDisposedException.ThrowIf(_closed, this);
        }
        catch
        {
            Leave(acquired);
            throw;
        }
    }

    public void Release() => Leave(acquired: true);

    private void Leave(bool acquired)
    {
        lock (_lifetime)
        {
            if (acquired) _slot.Release();
            if (--_participants == 0 && _closed) _slot.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_lifetime)
        {
            if (_closed) return;
            _closed = true;
            if (_participants == 0) _slot.Dispose();
        }
    }
}
