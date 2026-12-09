using System.Collections.ObjectModel;
using DownKyi.Application.Media;
using DownKyi.Infrastructure.Logging;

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

internal sealed record FfmpegProcessResult(
    bool Succeeded,
    int ExitCode,
    string StandardOutput,
    string StandardError,
    bool TimedOut,
    bool ProcessStarted = true)
{
    private static readonly string[] InvalidInputIndicators =
    [
        "Invalid data found when processing input",
        "Error while decoding stream",
        "matches no streams"
    ];
    private static readonly string[] AccessDeniedIndicators = ["Permission denied", "Access is denied"];
    private static readonly string[] IoFailureIndicators =
    [
        "No space left on device", "Disk quota exceeded", "Input/output error", "Read-only file system"
    ];
    private static readonly string[] EncoderUnavailableIndicators =
    [
        "Error while opening encoder", "Encoder initialization failed", "Encoding hardware device setup failed"
    ];

    public static FfmpegProcessResult Timeout(string standardOutput, string standardError)
    {
        return new FfmpegProcessResult(false, -1, standardOutput, standardError, true);
    }

    public FfmpegOperationFailureKind ToOperationFailureKind()
    {
        if (Succeeded)
        {
            return FfmpegOperationFailureKind.None;
        }

        if (!ProcessStarted)
        {
            return FfmpegOperationFailureKind.ProcessUnavailable;
        }

        if (TimedOut)
        {
            return FfmpegOperationFailureKind.Timeout;
        }

        if (ContainsAny(InvalidInputIndicators)) return FfmpegOperationFailureKind.InputInvalid;
        if (ContainsAny(AccessDeniedIndicators)) return FfmpegOperationFailureKind.DestinationAccessDenied;
        if (ContainsAny(IoFailureIndicators)) return FfmpegOperationFailureKind.OutputIoFailure;
        return ContainsAny(EncoderUnavailableIndicators)
            ? FfmpegOperationFailureKind.EncoderUnavailable
            : FfmpegOperationFailureKind.ProcessFailure;
    }

    public string FormatFailureDiagnostic(string operation)
    {
        var error = StandardError.AsSpan().TrimEnd();
        var start = error.Length;
        for (var line = 0; line < 3 && start > 0; line++)
        {
            start = error[..start].TrimEnd().LastIndexOfAny('\r', '\n') + 1;
        }

        var detail = new SensitiveDataRedactor().Redact(error[start..].ToString());
        if (detail.Length > 1024)
        {
            detail = string.Concat("…", detail.AsSpan(detail.Length - 1023));
        }

        return $"FFmpeg operation failed. operation={operation}; exit={ExitCode}; timedOut={TimedOut}; " +
            $"failure={ToOperationFailureKind()}; stderr={(detail.Length == 0 ? "none" : detail)}";
    }

    private bool ContainsAny(string[] indicators) => indicators.Any(indicator =>
        StandardError.Contains(indicator, StringComparison.OrdinalIgnoreCase));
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
