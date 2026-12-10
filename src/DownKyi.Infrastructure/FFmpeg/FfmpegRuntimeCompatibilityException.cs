namespace DownKyi.Infrastructure.FFmpeg;

public enum FfmpegRuntimeCompatibilityKind
{
    SystemLibrary,
    Libva,
    Glibc,
    MacLibrary
}

/// <summary>FFmpeg could not start because a required system library is unavailable or incompatible.</summary>
public sealed class FfmpegRuntimeCompatibilityException : InvalidOperationException
{
    public FfmpegRuntimeCompatibilityException() { }
    public FfmpegRuntimeCompatibilityException(string message) : base(message) { }
    public FfmpegRuntimeCompatibilityException(string message, Exception innerException) : base(message, innerException) { }
    public FfmpegRuntimeCompatibilityException(FfmpegRuntimeCompatibilityKind kind)
        : base("FFmpeg could not load a required system library.") => Kind = kind;

    public FfmpegRuntimeCompatibilityKind Kind { get; }

    public static FfmpegRuntimeCompatibilityException? FromDiagnostic(string? diagnostic) => FromDiagnostic(diagnostic.AsSpan());

    internal static FfmpegRuntimeCompatibilityException? FromDiagnostic(ReadOnlySpan<char> diagnostic)
    {
        if (diagnostic.IsEmpty) return null;
        var libraryMissing = diagnostic.Contains("error while loading shared libraries:", StringComparison.OrdinalIgnoreCase) &&
                             diagnostic.Contains("cannot open shared object file", StringComparison.OrdinalIgnoreCase);
        var symbolMissing = diagnostic.Contains("symbol lookup error:", StringComparison.OrdinalIgnoreCase) &&
                            diagnostic.Contains("undefined symbol:", StringComparison.OrdinalIgnoreCase);
        var versionMissing = (diagnostic.Contains("GLIBC_", StringComparison.Ordinal) ||
                              diagnostic.Contains("GLIBCXX_", StringComparison.Ordinal)) &&
                             diagnostic.Contains("not found", StringComparison.OrdinalIgnoreCase) &&
                             diagnostic.Contains("required by", StringComparison.OrdinalIgnoreCase);
        var macLoaderError = diagnostic.Contains("dyld", StringComparison.OrdinalIgnoreCase) &&
                             (diagnostic.Contains("Library not loaded:", StringComparison.OrdinalIgnoreCase) ||
                              diagnostic.Contains("Symbol not found:", StringComparison.OrdinalIgnoreCase) ||
                              diagnostic.Contains("incompatible architecture", StringComparison.OrdinalIgnoreCase));
        if (!libraryMissing && !symbolMissing && !versionMissing && !macLoaderError) return null;
        var isLibva = diagnostic.Contains("vaMapBuffer2", StringComparison.Ordinal) ||
                      diagnostic.Contains("libva.so", StringComparison.OrdinalIgnoreCase) ||
                      diagnostic.Contains("libva-drm.so", StringComparison.OrdinalIgnoreCase);
        var kind = versionMissing ? FfmpegRuntimeCompatibilityKind.Glibc
            : isLibva ? FfmpegRuntimeCompatibilityKind.Libva
            : macLoaderError ? FfmpegRuntimeCompatibilityKind.MacLibrary
            : FfmpegRuntimeCompatibilityKind.SystemLibrary;
        return new FfmpegRuntimeCompatibilityException(kind);
    }
}
