using DownKyi.Infrastructure.FFmpeg;

namespace DownKyi.Infrastructure.Tests;

internal static class FfmpegTestTools
{
    internal static void RequireProjectTools()
    {
        var directory = Environment.GetEnvironmentVariable("DOWNKYI_EXPECT_FFMPEG_DIRECTORY");
        var version = Environment.GetEnvironmentVariable("DOWNKYI_PROJECT_FFMPEG_VERSION");
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(version))
        {
            if (Environment.GetEnvironmentVariable("DOWNKYI_REQUIRE_FFMPEG_TESTS") == "1")
                Assert.Fail("The project FFmpeg directory must be specified.");
            Assert.Skip("Run script/test-ffmpeg-watermark.ps1 with the project FFmpeg directory.");
        }

        foreach (var tool in new[] { FfmpegExecutableLocator.Ffmpeg, FfmpegExecutableLocator.Ffprobe })
        {
            var executable = OperatingSystem.IsWindows() && !Path.HasExtension(tool) ? $"{tool}.exe" : tool;
            var resolved = Path.IsPathFullyQualified(tool) ? tool :
                (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Select(path => Path.Combine(path.Trim('"'), executable))
                .FirstOrDefault(File.Exists);
            Assert.NotNull(resolved);
            Assert.Equal(Path.GetFullPath(Path.Combine(directory, Path.GetFileName(executable))), Path.GetFullPath(resolved),
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        }
    }
}
