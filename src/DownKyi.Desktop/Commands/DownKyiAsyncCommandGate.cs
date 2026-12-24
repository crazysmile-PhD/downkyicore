using System;
using System.ComponentModel;
using System.Threading;
using Avalonia.Threading;

namespace DownKyi.Commands;

internal sealed class DownKyiAsyncCommandGate(Dispatcher? dispatcher = null) : INotifyPropertyChanged
{
    private int _isExecuting;

    internal Dispatcher? Dispatcher { get; } = dispatcher;

    public event EventHandler? IsExecutingChanged;

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsExecuting => Volatile.Read(ref _isExecuting) != 0;

    internal bool TryEnter()
    {
        if (Interlocked.CompareExchange(ref _isExecuting, 1, 0) != 0)
        {
            return false;
        }

        IsExecutingChanged?.Invoke(this, EventArgs.Empty);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExecuting)));
        return true;
    }

    internal void Exit()
    {
        if (Interlocked.Exchange(ref _isExecuting, 0) == 0)
        {
            return;
        }

        IsExecutingChanged?.Invoke(this, EventArgs.Empty);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExecuting)));
    }
}
