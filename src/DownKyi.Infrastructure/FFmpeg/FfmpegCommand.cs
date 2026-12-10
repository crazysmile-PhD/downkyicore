using System.Collections.ObjectModel;
using DownKyi.Application.Media;

namespace DownKyi.Infrastructure.FFmpeg;

internal sealed class FfmpegCommand
{
    public FfmpegCommand(string executable, IEnumerable<string> arguments, string operation, string? workingDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);

        Executable = executable;
        Arguments = new ReadOnlyCollection<string>(arguments.ToArray());
        Operation = operation;
        WorkingDirectory = workingDirectory;
    }

    public string Executable { get; }

    public IReadOnlyList<string> Arguments { get; }

    public string Operation { get; }
    public string? WorkingDirectory { get; }
}

internal sealed class FfmpegProcessResult(
    bool succeeded, int exitCode, string standardOutput, FfmpegDiagnostic diagnostic, bool timedOut, bool processStarted = true)
{
    public FfmpegProcessResult(bool Succeeded, int ExitCode, string StandardOutput, string StandardError,
        bool TimedOut, bool ProcessStarted = true)
        : this(Succeeded, ExitCode, StandardOutput, FfmpegDiagnostic.Capture(StandardError), TimedOut, ProcessStarted) { }

    public bool Succeeded { get; } = succeeded;
    public int ExitCode { get; } = exitCode;
    public string StandardOutput { get; } = standardOutput;
    public string StandardError { get; } = diagnostic.Detail;
    public bool TimedOut { get; } = timedOut;
    public bool ProcessStarted { get; } = processStarted;
    public FfmpegRuntimeCompatibilityException? CompatibilityError { get; } = diagnostic.CompatibilityError;
    public FfmpegOperationFailureKind FailureKind { get; } = succeeded ? FfmpegOperationFailureKind.None
        : !processStarted ? FfmpegOperationFailureKind.ProcessUnavailable
        : timedOut ? FfmpegOperationFailureKind.Timeout : diagnostic.Kind;

    public string FailureDetail => FailureKind switch
    {
        FfmpegOperationFailureKind.Timeout => "FFmpeg timed out.",
        FfmpegOperationFailureKind.ProcessUnavailable => $"FFmpeg could not start. {StandardError}".TrimEnd(),
        _ => StandardError.Length > 0 ? StandardError : $"FFmpeg exited with code {ExitCode}."
    };

    public string FormatFailureDiagnostic(string operation) =>
        $"FFmpeg operation failed. operation={operation}; exit={ExitCode}; timedOut={TimedOut}; " +
        $"failure={FailureKind}; stderr={(StandardError.Length == 0 ? "none" : StandardError)}";
}

internal interface IFfmpegProcessRunner
{
    Task<FfmpegProcessResult> RunAsync(
        FfmpegCommand command,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);

    Task<FfmpegProcessResult> RunWithProgressAsync(
        FfmpegCommand command,
        TimeSpan timeout,
        Action<string> progress,
        CancellationToken cancellationToken = default) =>
        RunAsync(command, timeout, cancellationToken);
}
