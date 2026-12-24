using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using DownKyi.Application.Diagnostics;
using Microsoft.Extensions.Logging;

namespace DownKyi.Commands;

internal class DownKyiAsyncDelegateCommand<T> : ICommand
{
    private readonly Func<T?, Task> _execute;
    private readonly Func<T, bool>? _canExecute;
    private readonly ILogger _logger;
    private readonly Func<bool>? _isCancellationExpected;
    private readonly DownKyiAsyncCommandGate _executionGate;
    private readonly Action? _executionRejected;

    public event EventHandler? CanExecuteChanged;

    public DownKyiAsyncDelegateCommand(
        Func<T?, Task> execute,
        ILogger logger,
        Func<T, bool>? canExecute = null,
        Func<bool>? isCancellationExpected = null,
        DownKyiAsyncCommandGate? executionGate = null,
        Action? executionRejected = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _canExecute = canExecute;
        _isCancellationExpected = isCancellationExpected;
        _executionGate = executionGate ?? new DownKyiAsyncCommandGate();
        _executionRejected = executionRejected;
        _executionGate.IsExecutingChanged += OnExecutionGateChanged;
    }

    public bool CanExecute(object? parameter)
    {
        return (!_executionGate.IsExecuting || _executionRejected != null)
            && TryGetExecutableParameter(parameter, out _);
    }

    private bool TryGetExecutableParameter(object? parameter, out T value)
    {
        value = default!;
        if (parameter is T typed)
        {
            value = typed;
        }
        else if (parameter is not null || typeof(T) != typeof(object))
        {
            return false;
        }

        return _canExecute?.Invoke(value) ?? true;
    }

    public void Execute(object? parameter)
    {
        if (_executionGate.Dispatcher is { } dispatcher &&
            (!dispatcher.CheckAccess() || SynchronizationContext.Current == null))
        {
            var pending = parameter;
            dispatcher.Post(() => ExecuteCore(pending));
            return;
        }

        ExecuteCore(parameter);
    }

    private void ExecuteCore(object? parameter)
    {
        if (!TryGetExecutableParameter(parameter, out var value))
        {
            return;
        }

        if (!_executionGate.TryEnter())
        {
            _executionRejected?.Invoke();
            return;
        }

        _ = ExecuteAsync(value);
    }

    public void NotifyCanExecuteChanged()
    {
        CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task ExecuteAsync(T parameter)
    {
        try
        {
            await _execute(parameter).ConfigureAwait(true);
        }
        catch (OperationCanceledException e) when (IsExpectedCancellation(e))
        {
            return;
        }
        catch (OperationCanceledException e)
        {
            _logger.LogErrorMessage("UI command was canceled unexpectedly.", e);
        }
        catch (Exception e) when (e is InvalidOperationException or HttpRequestException
                                 or IOException or TimeoutException)
        {
            _logger.LogErrorMessage("UI command execution failed.", e);
        }
        finally
        {
            _executionGate.Exit();
        }
    }

    private bool IsExpectedCancellation(OperationCanceledException exception)
    {
        return _isCancellationExpected?.Invoke()
            ?? exception.CancellationToken.IsCancellationRequested;
    }

    private void OnExecutionGateChanged(object? sender, EventArgs e)
    {
        NotifyCanExecuteChanged();
    }
}

internal class DownKyiAsyncDelegateCommand : DownKyiAsyncDelegateCommand<object>
{
    public DownKyiAsyncDelegateCommand(
        Func<object?, Task> execute,
        ILogger logger,
        Func<object, bool>? canExecute = null,
        Func<bool>? isCancellationExpected = null,
        DownKyiAsyncCommandGate? executionGate = null,
        Action? executionRejected = null)
        : base(execute, logger, canExecute, isCancellationExpected, executionGate, executionRejected)
    {
    }

    public DownKyiAsyncDelegateCommand(
        Func<Task> execute,
        ILogger logger,
        Func<bool>? canExecute = null,
        Func<bool>? isCancellationExpected = null,
        DownKyiAsyncCommandGate? executionGate = null,
        Action? executionRejected = null)
        : this(_ => execute(), logger,
            canExecute != null ? _ => canExecute() : null,
            isCancellationExpected,
            executionGate,
            executionRejected)
    {
    }
}
