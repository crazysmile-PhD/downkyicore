using DownKyi.Application.Media;
using DownKyi.Infrastructure.FFmpeg;

namespace DownKyi.Infrastructure.Tests;

public sealed class FfmpegProcessResultTests
{
    [Fact]
    public async Task StderrRetainsAnEarlyCauseAndProgressWhileDrainingOversizedLines()
    {
        var oversized = new string('x', FfmpegDiagnostic.Limit - 3) + "No space left on device" +
            new string('x', 1024 * 1024) + "private-token";
        using var reader = new StringReader(oversized + "\rframe=12 fps=5\r\nnoise\nmore noise\nConversion failed!");
        var progress = new List<string>();
        var capture = await FfmpegDiagnostic.ReadAsync(reader, progress.Add, TestContext.Current.CancellationToken);
        Assert.Equal(FfmpegOperationFailureKind.OutputIoFailure, capture.Kind);
        Assert.Contains("No space left on device", capture.Detail, StringComparison.Ordinal);
        Assert.Contains("Conversion failed!", capture.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("private-token", capture.Detail, StringComparison.Ordinal);
        Assert.InRange(capture.Detail.Length, 1, FfmpegDiagnostic.Limit);
        Assert.Equal(["frame=12 fps=5"], progress);
    }

    [Theory]
    [InlineData("Error while opening encoder - maybe incorrect parameters", FfmpegOperationFailureKind.EncoderUnavailable)]
    [InlineData("Encoding hardware device setup failed: Generic error", FfmpegOperationFailureKind.EncoderUnavailable)]
    [InlineData("No space left on device", FfmpegOperationFailureKind.OutputIoFailure)]
    [InlineData("Disk quota exceeded", FfmpegOperationFailureKind.OutputIoFailure)]
    [InlineData("Read-only file system", FfmpegOperationFailureKind.OutputIoFailure)]
    [InlineData("Permission denied", FfmpegOperationFailureKind.DestinationAccessDenied)]
    [InlineData("Access is denied", FfmpegOperationFailureKind.DestinationAccessDenied)]
    [InlineData("Invalid data found when processing input\nError while opening encoder", FfmpegOperationFailureKind.InputInvalid)]
    [InlineData("Error while opening encoder\nNo space left on device", FfmpegOperationFailureKind.OutputIoFailure)]
    [InlineData("Error while opening encoder\nPermission denied", FfmpegOperationFailureKind.DestinationAccessDenied)]
    [InlineData("Unknown process failure", FfmpegOperationFailureKind.ProcessFailure)]
    public void FailureClassificationKeepsNonEncoderFailuresOutOfFallback(
        string diagnostic, FfmpegOperationFailureKind expected)
    {
        var result = new FfmpegProcessResult(false, 1, string.Empty, diagnostic, false);

        Assert.Equal(expected, result.FailureKind);
    }
}
