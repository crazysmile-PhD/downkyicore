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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DelogoExportPropagatesSanitizedLoaderFailureAndCleansUp(bool masked)
    {
        var directory = Directory.CreateTempSubdirectory("downkyi-compat-export-");
        try
        {
            using var settings = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
            var runner = new FailedRunner("ffmpeg: symbol lookup error: /private/lib.so: undefined symbol: vaMapBuffer2");
            var processor = new FfmpegProcessor(settings, NullLoggerFactory.Instance, runner);
            var output = Path.Combine(directory.FullName, "output.mp4");
            var token = TestContext.Current.CancellationToken;
            var error = await Assert.ThrowsAsync<FfmpegRuntimeCompatibilityException>(() => masked
                ? processor.DelogoMaskedAsync("input.mp4", output, 1, 1, [255], _ => { }, token)
                : processor.DelogoAsync("input.mp4", output, 1, 1, 1, 1, _ => { }, token)).ConfigureAwait(true);
            Assert.Equal(FfmpegRuntimeCompatibilityKind.Libva, error.Kind);
            Assert.DoesNotContain("/private/", error.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(output));
            Assert.Empty(Directory.GetFiles(directory.FullName, "*.partial.mp4"));
            if (masked)
            {
                Assert.NotNull(runner.WorkingDirectory);
                Assert.False(Directory.Exists(runner.WorkingDirectory));
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task OtherToolboxExportsKeepTheirBooleanFailureContract()
    {
        var directory = Directory.CreateTempSubdirectory("downkyi-compat-other-export-");
        try
        {
            using var settings = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
            var runner = new FailedRunner("ffmpeg: symbol lookup error: /private/lib.so: undefined symbol: vaMapBuffer2");
            var processor = new FfmpegProcessor(settings, NullLoggerFactory.Instance, runner);
            var succeeded = await processor.ExtractVideoAsync("input.mp4", Path.Combine(directory.FullName, "output.mp4"),
                cancellationToken: TestContext.Current.CancellationToken).ConfigureAwait(true);
            Assert.False(succeeded);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrdinaryDelogoFailureRemainsFalse(bool masked)
    {
        var directory = Directory.CreateTempSubdirectory("downkyi-ordinary-export-");
        try
        {
            using var settings = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
            var processor = new FfmpegProcessor(settings, NullLoggerFactory.Instance, new FailedRunner("Invalid data found when processing input"));
            var output = Path.Combine(directory.FullName, "output.mp4");
            var token = TestContext.Current.CancellationToken;
            var succeeded = masked
                ? await processor.DelogoMaskedAsync("input.mp4", output, 1, 1, [255], cancellationToken: token).ConfigureAwait(true)
                : await processor.DelogoAsync("input.mp4", output, 1, 1, 1, 1, cancellationToken: token).ConfigureAwait(true);
            Assert.False(succeeded);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void UsesExpectedFfmpegToolsWhenProvided()
    {
        var expected = Environment.GetEnvironmentVariable("DOWNKYI_EXPECT_FFMPEG_DIRECTORY");
        if (string.IsNullOrWhiteSpace(expected)) Assert.Skip("No FFmpeg test directory was supplied.");
        foreach (var tool in new[] { FfmpegExecutableLocator.Ffmpeg, FfmpegExecutableLocator.Ffprobe })
        {
            var executable = OperatingSystem.IsWindows() && !Path.HasExtension(tool) ? $"{tool}.exe" : tool;
            var resolved = Path.IsPathFullyQualified(tool) ? tool :
                (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Select(directory => Path.Combine(directory.Trim('"'), executable))
                .FirstOrDefault(File.Exists);
            Assert.NotNull(resolved);
            Assert.Equal(Path.GetFullPath(Path.Combine(expected, Path.GetFileName(executable))), Path.GetFullPath(resolved),
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        }
    }

    private sealed class FailedRunner(string diagnostic) : IFfmpegProcessRunner
    {
        public string? WorkingDirectory { get; private set; }

        public Task<FfmpegProcessResult> RunAsync(FfmpegCommand command, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            WorkingDirectory = command.WorkingDirectory;
            return Task.FromResult(new FfmpegProcessResult(false, 1, string.Empty, diagnostic, false));
        }

        public Task<FfmpegProcessResult> RunWithProgressAsync(FfmpegCommand command, TimeSpan timeout, Action<string> progress,
            CancellationToken cancellationToken = default) => RunAsync(command, timeout, cancellationToken);
    }
}
