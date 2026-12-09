using System.Text;
using DownKyi.Application.Media;
using DownKyi.Infrastructure.Logging;

namespace DownKyi.Infrastructure.FFmpeg;

internal sealed class FfmpegDiagnostic
{
    internal const int Limit = 1024;
    private static readonly (string Text, FfmpegOperationFailureKind Kind)[] Indicators =
    [
        ("Invalid data found when processing input", FfmpegOperationFailureKind.InputInvalid),
        ("Error while decoding stream", FfmpegOperationFailureKind.InputInvalid),
        ("matches no streams", FfmpegOperationFailureKind.InputInvalid),
        ("Permission denied", FfmpegOperationFailureKind.DestinationAccessDenied),
        ("Access is denied", FfmpegOperationFailureKind.DestinationAccessDenied),
        ("No space left on device", FfmpegOperationFailureKind.OutputIoFailure),
        ("Disk quota exceeded", FfmpegOperationFailureKind.OutputIoFailure),
        ("Input/output error", FfmpegOperationFailureKind.OutputIoFailure),
        ("Read-only file system", FfmpegOperationFailureKind.OutputIoFailure),
        ("Error while opening encoder", FfmpegOperationFailureKind.EncoderUnavailable),
        ("Encoder initialization failed", FfmpegOperationFailureKind.EncoderUnavailable),
        ("Encoding hardware device setup failed", FfmpegOperationFailureKind.EncoderUnavailable),
        ("No such file or directory", FfmpegOperationFailureKind.ProcessFailure)
    ];

    private readonly Queue<string> _lines = new(3);
    private readonly StringBuilder _line = new(Limit);
    private readonly char[] _window = new char[2 * Limit];
    private int _tailLength;
    private int _previousLength;
    private int _indicator = Indicators.Length;
    private bool _oversized;

    public FfmpegOperationFailureKind Kind => _indicator == Indicators.Length
        ? FfmpegOperationFailureKind.ProcessFailure : Indicators[_indicator].Kind;
    public FfmpegRuntimeCompatibilityException? CompatibilityError { get; private set; }
    public string Detail { get; private set; } = string.Empty;

    public static FfmpegDiagnostic Capture(ReadOnlySpan<char> text)
    {
        var capture = new FfmpegDiagnostic();
        while (!text.IsEmpty)
        {
            var count = Math.Min(text.Length, Limit);
            capture.Append(text[..count], null);
            text = text[count..];
        }

        capture.Finish(null);
        return capture;
    }

    public static async Task<FfmpegDiagnostic> ReadAsync(TextReader reader, Action<string>? progress, CancellationToken token)
    {
        var capture = new FfmpegDiagnostic();
        var buffer = new char[Limit];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
            capture.Append(buffer.AsSpan(0, count), progress);
        capture.Finish(progress);
        return capture;
    }

    private void Append(ReadOnlySpan<char> block, Action<string>? progress)
    {
        block.CopyTo(_window.AsSpan(_previousLength));
        var window = _window.AsSpan(0, _previousLength + block.Length);
        for (var i = 0; i < _indicator; i++)
        {
            if (window.Contains(Indicators[i].Text, StringComparison.OrdinalIgnoreCase))
                _indicator = i;
        }
        CompatibilityError ??= FfmpegRuntimeCompatibilityException.FromDiagnostic(window);
        _previousLength = Math.Min(window.Length, Limit);
        window[^_previousLength..].CopyTo(_window);

        while (!block.IsEmpty)
        {
            var end = block.IndexOfAny('\r', '\n');
            var part = end < 0 ? block : block[..end];
            _oversized |= _line.Length + part.Length > Limit;
            if (!_oversized) _line.Append(part);
            if (end < 0) break;
            EndLine(progress);
            block = block[(end + 1)..];
        }
    }

    private void EndLine(Action<string>? progress)
    {
        var line = _oversized ? "…" : _line.ToString().Trim();
        _oversized = false;
        _line.Clear();
        if (line.Length == 0) return;
        if (line.StartsWith("frame=", StringComparison.Ordinal))
        {
            progress?.Invoke(line);
            return;
        }
        while (_lines.Count > 0 && (_lines.Count == 3 || _tailLength + line.Length > Limit))
            _tailLength -= _lines.Dequeue().Length + 1;
        _lines.Enqueue(line);
        _tailLength += line.Length + 1;
    }

    private void Finish(Action<string>? progress)
    {
        EndLine(progress);
        var reason = _indicator == Indicators.Length ? string.Empty : Indicators[_indicator].Text;
        var detail = new SensitiveDataRedactor().Redact(string.Join('\n', _lines));
        if (reason.Length > 0 && !detail.AsSpan(0, Math.Min(detail.Length, Limit - 1)).Contains(reason, StringComparison.OrdinalIgnoreCase))
            detail = $"{reason}\n{detail}";
        Detail = detail.Length <= Limit ? detail : string.Concat(detail.AsSpan(0, Limit - 1), "…");
    }
}
