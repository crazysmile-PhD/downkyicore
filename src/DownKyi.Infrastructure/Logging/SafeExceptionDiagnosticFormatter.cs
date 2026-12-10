using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using Microsoft.Data.Sqlite;

namespace DownKyi.Infrastructure.Logging;

public static class SafeExceptionDiagnosticFormatter
{
    private const int MaximumExceptionDepth = 3;
    private const int MaximumFramesPerException = 12;

    public static string Format(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var builder = new StringBuilder();
        var current = exception;
        for (var depth = 0; current != null && depth < MaximumExceptionDepth;
             current = current.InnerException, depth++)
        {
            builder.Append("Exception type: ").AppendLine(current.GetType().FullName);
            builder.Append("HResult: 0x")
                .AppendLine(current.HResult.ToString("X8", CultureInfo.InvariantCulture));
            if (current is HttpRequestException request)
            {
                builder.Append("HTTP request error: ").AppendLine(request.HttpRequestError.ToString());
                if (request.StatusCode is { } status)
                {
                    builder.Append("HTTP status: ").AppendLine(((int)status).ToString(CultureInfo.InvariantCulture));
                }
            }
            else if (current is HttpIOException httpIo)
            {
                builder.Append("HTTP request error: ").AppendLine(httpIo.HttpRequestError.ToString());
            }
            else if (current is SocketException socket)
            {
                builder.Append("Socket error: ").AppendLine(socket.SocketErrorCode.ToString());
            }

            if (current is SqliteException sqliteException)
            {
                builder.Append("SQLite error code: ")
                    .AppendLine(sqliteException.SqliteErrorCode.ToString(CultureInfo.InvariantCulture));
                builder.Append("SQLite extended error code: ")
                    .AppendLine(sqliteException.SqliteExtendedErrorCode.ToString(CultureInfo.InvariantCulture));
            }

            var frameCount = 0;
            foreach (var frame in new StackTrace(current, fNeedFileInfo: false)
                         .GetFrames() ?? [])
            {
                if (frame.GetMethod() is not { } method)
                {
                    continue;
                }

                var declaringType = method.DeclaringType?.FullName;
                if (declaringType is null
                    || !(declaringType == "DownKyi"
                         || declaringType.StartsWith("DownKyi.", StringComparison.Ordinal)))
                {
                    continue;
                }

                builder.Append("  at ")
                    .Append(declaringType)
                    .Append('.')
                    .AppendLine(method.Name);
                if (++frameCount == MaximumFramesPerException)
                {
                    break;
                }
            }
        }

        return builder.ToString().TrimEnd();
    }
}
