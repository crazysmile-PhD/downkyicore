using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace DownKyi.Infrastructure.FFmpeg;

internal sealed class FfmpegProcessRunner : IFfmpegProcessRunner
{
    public Task<FfmpegProcessResult> RunAsync(
        FfmpegCommand command,
        TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        RunCoreAsync(command, timeout, null, cancellationToken);

    public Task<FfmpegProcessResult> RunWithProgressAsync(
        FfmpegCommand command,
        TimeSpan timeout,
        Action<string> progress,
        CancellationToken cancellationToken = default) =>
        RunCoreAsync(command, timeout, progress, cancellationToken);

    private static async Task<FfmpegProcessResult> RunCoreAsync(
        FfmpegCommand command,
        TimeSpan timeout,
        Action<string>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);

        using var process = CreateProcess(command);
        try
        {
            if (!process.Start())
            {
                return new FfmpegProcessResult(
                    false,
                    -1,
                    string.Empty,
                    "Process did not start.",
                    false,
                    ProcessStarted: false);
            }

            var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var errorTask = progress == null
                ? process.StandardError.ReadToEndAsync(cancellationToken)
                : ReadProgressAsync(process.StandardError, progress, cancellationToken);
            using var timeoutSource = new CancellationTokenSource(timeout);
            using var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                timeoutSource.Token);

            try
            {
                await process.WaitForExitAsync(linkedSource.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested &&
                                                      !cancellationToken.IsCancellationRequested)
            {
                TryKill(process);
                var timedOutOutput = await CompleteReadAsync(outputTask).ConfigureAwait(false);
                var timedOutError = await CompleteReadAsync(errorTask).ConfigureAwait(false);
                return FfmpegProcessResult.Timeout(timedOutOutput, timedOutError);
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                try
                {
                    await process.WaitForExitAsync(CancellationToken.None)
                        .WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    return new FfmpegProcessResult(false, -1, string.Empty,
                        "FFmpeg did not stop after cancellation.", false);
                }
                await Task.WhenAll(CompleteReadAsync(outputTask), CompleteReadAsync(errorTask)).ConfigureAwait(false);
                throw;
            }

            var output = await outputTask.ConfigureAwait(false);
            var error = await errorTask.ConfigureAwait(false);
            return new FfmpegProcessResult(process.ExitCode == 0, process.ExitCode, output, error, false);
        }
        catch (Win32Exception e)
        {
            return new FfmpegProcessResult(
                false,
                -1,
                string.Empty,
                e.Message,
                false,
                ProcessStarted: false);
        }
        catch (InvalidOperationException e)
        {
            return new FfmpegProcessResult(
                false,
                -1,
                string.Empty,
                e.Message,
                false,
                ProcessStarted: false);
        }
    }

    private static async Task<string> ReadProgressAsync(
        StreamReader reader,
        Action<string> progress,
        CancellationToken cancellationToken)
    {
        var output = new StringBuilder();
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            output.AppendLine(line);
            if (line.TrimStart().StartsWith("frame=", StringComparison.Ordinal))
            {
                progress(line.Trim());
            }
        }

        return output.ToString();
    }

    private static Process CreateProcess(FfmpegCommand command)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = command.Executable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        if (command.WorkingDirectory != null)
            startInfo.WorkingDirectory = command.WorkingDirectory;

        foreach (var argument in command.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return new Process { StartInfo = startInfo };
    }

    private static async Task<string> CompleteReadAsync(Task<string> readTask)
    {
        try
        {
            return await readTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return string.Empty;
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            return;
        }
        catch (Win32Exception)
        {
            return;
        }
    }
}
