using DownKyi.Infrastructure.FFmpeg;
using DownKyi.Infrastructure.Settings;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Infrastructure.Tests;

public sealed class FfmpegRuntimeCompatibilityTests
{
    [Theory]
    [InlineData("ffmpeg: symbol lookup error: /lib/libavutil.so: undefined symbol: vaMapBuffer2", FfmpegRuntimeCompatibilityKind.Libva)]
    [InlineData("ffmpeg: error while loading shared libraries: libva.so.2: cannot open shared object file: No such file or directory", FfmpegRuntimeCompatibilityKind.Libva)]
    [InlineData("ffmpeg: error while loading shared libraries: libabc.so: cannot open shared object file: No such file or directory", FfmpegRuntimeCompatibilityKind.SystemLibrary)]
    [InlineData("ffmpeg: /lib/libc.so.6: version `GLIBC_2.38' not found (required by ffmpeg)", FfmpegRuntimeCompatibilityKind.Glibc)]
    [InlineData("ffmpeg: /lib/libva.so.2: version `GLIBC_2.38' not found (required by ffmpeg)", FfmpegRuntimeCompatibilityKind.Glibc)]
    [InlineData("ffmpeg: /lib/libstdc++.so.6: version `GLIBCXX_3.4.32' not found (required by ffmpeg)", FfmpegRuntimeCompatibilityKind.Glibc)]
    [InlineData("dyld[42]: Library not loaded: /usr/local/lib/libexample.dylib", FfmpegRuntimeCompatibilityKind.MacLibrary)]
    [InlineData("dyld[42]: Symbol not found: _example", FfmpegRuntimeCompatibilityKind.MacLibrary)]
    public void RecognizesLoaderErrors(string diagnostic, FfmpegRuntimeCompatibilityKind expected)
    {
        var error = FfmpegRuntimeCompatibilityException.FromDiagnostic(diagnostic);
        Assert.NotNull(error);
        Assert.Equal(expected, error.Kind);
        Assert.DoesNotContain("/lib/", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Invalid data found when processing input")]
    [InlineData("No such file or directory")]
    [InlineData("Unknown decoder 'h264'")]
    [InlineData("Error while decoding stream #0:0: Invalid data found when processing input")]
    [InlineData("File has an undefined symbol: title in the metadata")]
    public void DoesNotMisclassifyOrdinaryErrors(string diagnostic) =>
        Assert.Null(FfmpegRuntimeCompatibilityException.FromDiagnostic(diagnostic));

    [Fact]
    public async Task PreviewAndMaskExtractionPropagateOnlySanitizedLoaderErrors()
    {
        const string diagnostic = "ffmpeg: symbol lookup error: /private/lib.so: undefined symbol: vaMapBuffer2";
        using var settings = new SettingsStore(Path.Combine(Path.GetTempPath(), $"downkyi-compat-{Guid.NewGuid():N}.json"));
        var processor = new FfmpegProcessor(settings, NullLoggerFactory.Instance, new FailedRunner(diagnostic));
        var token = TestContext.Current.CancellationToken;
        var frame = await Assert.ThrowsAsync<FfmpegRuntimeCompatibilityException>(
            () => processor.ExtractVideoFrameAsync("input.mp4", TimeSpan.Zero, token)).ConfigureAwait(true);
        var mask = await Assert.ThrowsAsync<FfmpegRuntimeCompatibilityException>(
            () => processor.ExtractMaskedFrameAsync("input.mp4", TimeSpan.Zero, 1, 1, [255], token)).ConfigureAwait(true);
        Assert.Equal(FfmpegRuntimeCompatibilityKind.Libva, frame.Kind);
        Assert.Equal(FfmpegRuntimeCompatibilityKind.Libva, mask.Kind);
        Assert.DoesNotContain("/private/", frame.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("/private/", mask.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OrdinaryPreviewFailuresKeepTheGeneralError()
    {
        using var settings = new SettingsStore(Path.Combine(Path.GetTempPath(), $"downkyi-compat-{Guid.NewGuid():N}.json"));
        var processor = new FfmpegProcessor(settings, NullLoggerFactory.Instance, new FailedRunner("Invalid data found when processing input"));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => processor.ExtractVideoFrameAsync("input.mp4", TimeSpan.Zero, TestContext.Current.CancellationToken)).ConfigureAwait(true);
    }

    [Fact]
    public async Task ClassifiesRealLegacyFfmpegLoaderDiagnosticWhenProvided()
    {
        var log = Environment.GetEnvironmentVariable("DOWNKYI_FFMPEG_COMPAT_LOG");
        if (string.IsNullOrWhiteSpace(log)) Assert.Skip("No legacy FFmpeg diagnostic was supplied.");
        var diagnostic = await File.ReadAllTextAsync(log, TestContext.Current.CancellationToken).ConfigureAwait(true);
        var error = FfmpegRuntimeCompatibilityException.FromDiagnostic(diagnostic);
        Assert.NotNull(error);
        Assert.Equal(FfmpegRuntimeCompatibilityKind.Libva, error.Kind);
    }

    private sealed class FailedRunner(string diagnostic) : IFfmpegProcessRunner
    {
        public Task<FfmpegProcessResult> RunAsync(FfmpegCommand command, TimeSpan timeout, CancellationToken cancellationToken = default) =>
            Task.FromResult(new FfmpegProcessResult(false, 1, string.Empty, diagnostic, false));

        public Task<FfmpegProcessResult> RunWithProgressAsync(FfmpegCommand command, TimeSpan timeout, Action<string> progress,
            CancellationToken cancellationToken = default) => RunAsync(command, timeout, cancellationToken);
    }
}
