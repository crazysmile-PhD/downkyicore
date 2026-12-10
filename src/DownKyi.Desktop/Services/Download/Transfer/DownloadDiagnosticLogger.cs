using System;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using DownKyi.Application.Bilibili;
using DownKyi.Application.Diagnostics;
using DownKyi.Application.Settings;
using DownKyi.Core.BiliApi;
using DownKyi.Core.Utils;
using DownKyi.Utils;
using Microsoft.Extensions.Logging;

namespace DownKyi.Services.Download;

internal sealed class DownloadDiagnosticLogger
{
    public static readonly TimeSpan SpeedLogInterval = TimeSpan.FromSeconds(30);
    private readonly ILogger<DownloadDiagnosticLogger> _logger;

    public DownloadDiagnosticLogger(ILogger<DownloadDiagnosticLogger> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public void LogBuiltInTaskStart(
        string source,
        string taskId,
        int urlCount,
        int chunkCount,
        int parallelCount,
        NetworkApplicationSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var safeTaskId = ShortId(taskId);
        using var scope = _logger.BeginOperationScope(safeTaskId, safeTaskId);
        _logger.LogInformationMessage(
            $"source={source}; Built-in task started " +
            $"task={safeTaskId}; " +
            $"highSpeed={IsHighSpeedEnabled(settings)}; " +
            $"urlCount={urlCount}; " +
            $"chunkCount={chunkCount}; " +
            $"parallelCount={parallelCount}; " +
            $"globalLimit={settings.MaxOverallDownloadLimit}KB/s; " +
            $"taskLimit={settings.MaxDownloadLimit}KB/s");
    }

    public void LogSpeed(string source, string taskId, long completedLength, long totalLength, long bytesPerSecond)
    {
        if (!_logger.IsEnabled(LogLevel.Information))
        {
            return;
        }

        var safeTaskId = ShortId(taskId);
        using var scope = _logger.BeginOperationScope(safeTaskId, safeTaskId);
        _logger.LogInformationMessage(
            $"source={source}; Download speed " +
            $"task={safeTaskId}; " +
            $"speed={Format.FormatSpeedWithBandwidth(bytesPerSecond)}; " +
            $"progress={Format.FormatFileSize(completedLength)}/{Format.FormatFileSize(totalLength)}");
    }

    private static bool IsHighSpeedEnabled(NetworkApplicationSettings settings)
    {
        return settings.HighSpeedDownloadMode == AllowStatus.Yes;
    }

    internal static TException? FindException<TException>(Exception? exception)
        where TException : Exception
    {
        while (exception != null)
        {
            if (exception is TException match)
            {
                return match;
            }

            exception = exception.InnerException;
        }

        return null;
    }

    internal static string? DescribeFailure(Exception? exception)
    {
        if (FindException<HttpRequestException>(exception) is { StatusCode: { } status })
        {
            return DictionaryResource.Format("DownloadHttpStatus", "The source returned HTTP {0}.", (int)status);
        }

        if (exception is BilibiliApiResponseException { Code: { } code }) return $"Bilibili API ({code})";
        if (exception is TimeoutException or OperationCanceledException || exception is BilibiliHttpRequestException { FailureKind: BilibiliHttpFailureKind.Timeout })
            return DictionaryResource.GetString("DownloadAddressTimeout", "The source did not respond while resolving the download address.");

        var transport = FindException<HttpIOException>(exception)?.HttpRequestError
            ?? FindException<HttpRequestException>(exception)?.HttpRequestError;
        var socket = FindException<SocketException>(exception)?.SocketErrorCode;
        if (transport == HttpRequestError.NameResolutionError || socket is SocketError.HostNotFound or SocketError.NoData)
        {
            return DictionaryResource.GetString("DownloadDnsFailure", "DNS could not resolve the download source.");
        }

        if (socket.HasValue) return $"Socket: {socket}";
        if (transport is not (null or HttpRequestError.Unknown)) return $"HTTP: {transport}";
        return exception == null ? null : FormattableString.Invariant($"{exception.GetType().Name} (0x{exception.HResult:X8})");
    }

    internal static string ShortId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "unknown";
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash, 0, 6);
    }
}
