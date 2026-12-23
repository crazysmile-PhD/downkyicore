using DownKyi.Core.BiliApi.Video;
using DownKyi.Domain.Results;
using DownKyi.Services.Download;

namespace DownKyi.Tests;

public sealed class InteractivePackageBuilderTests : IDisposable
{
    private readonly string _staging = Path.Combine(Path.GetTempPath(),
        "downkyi-interactive-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task BuildsOnePackageAndDownloadsSharedSegmentsOnlyOnce()
    {
        Directory.CreateDirectory(_staging);
        var downloaded = new List<long>();
        var result = await InteractivePackageBuilder.BuildAsync(CreateGraph(), _staging,
            async (cid, path, token) =>
            {
                downloaded.Add(cid);
                await File.WriteAllBytesAsync(path, [1, 2, 3], token).ConfigureAwait(false);
                return OperationResult.Success(new InteractiveSegmentAssets(null, []));
            }, TestContext.Current.CancellationToken);
        var package = result.RequireValue();

        Assert.Equal(2, downloaded.Count);
        Assert.Equal(2, Directory.GetFiles(Path.Combine(package, "videos"), "*.mp4").Length);
        var html = await File.ReadAllTextAsync(Path.Combine(package, "index.html"),
            TestContext.Current.CancellationToken);
        Assert.Contains("videos/10.mp4", html, StringComparison.Ordinal);
        Assert.Contains("videos/20.mp4", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PanoramaPackageContainsOnlyOriginalSegmentsAndPlayer()
    {
        Directory.CreateDirectory(_staging);
        byte[] bytes = [1, 2, 3];
        var token = TestContext.Current.CancellationToken;
        var result = await InteractivePackageBuilder.BuildAsync(CreateGraph(), _staging,
            async (_, path, cancellation) =>
            {
                await File.WriteAllBytesAsync(path, bytes, cancellation).ConfigureAwait(false);
                return OperationResult.Success(new InteractiveSegmentAssets(null, []));
            }, token, is360: true);
        var package = result.RequireValue();
        var media = Path.Combine(package, "videos");
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(media, "10.mp4"), token));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(media, "20.mp4"), token));
        Assert.Empty(Directory.GetDirectories(media));
        Assert.Equal(2, Directory.GetFiles(media).Length);
        var html = await File.ReadAllTextAsync(Path.Combine(package, "index.html"), token);
        Assert.Contains("\"panorama\":true", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FailedSegmentRemovesWholeUnpublishedPackage()
    {
        Directory.CreateDirectory(_staging);
        var existing = Path.Combine(_staging, "existing.txt");
        await File.WriteAllTextAsync(existing, "keep", TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<IOException>(() => InteractivePackageBuilder.BuildAsync(CreateGraph(), _staging,
            async (cid, path, token) =>
            {
                await File.WriteAllBytesAsync(path, [1, 2, 3], token).ConfigureAwait(false);
                if (cid == 20) throw new IOException("injected segment failure");
                return OperationResult.Success(new InteractiveSegmentAssets(null, []));
            }, TestContext.Current.CancellationToken));

        Assert.True(File.Exists(existing));
        Assert.Empty(Directory.GetDirectories(_staging));
    }

    [Fact]
    public async Task SegmentFailurePreservesItsErrorAndDiscardsThePackage()
    {
        Directory.CreateDirectory(_staging);
        var failure = new OperationError("test.network", "offline", OperationErrorKind.Network);
        var result = await InteractivePackageBuilder.BuildAsync(CreateGraph(), _staging,
            async (cid, path, token) =>
            {
                if (cid == 20) return OperationResult.Failure<InteractiveSegmentAssets>(failure);
                await File.WriteAllBytesAsync(path, [1, 2, 3], token).ConfigureAwait(false);
                return OperationResult.Success(new InteractiveSegmentAssets(null, []));
            }, TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        Assert.Equal(failure, result.Error);
        Assert.Empty(Directory.GetDirectories(_staging));
    }

    [Fact]
    public async Task EmptySegmentRemovesWholeUnpublishedPackage()
    {
        Directory.CreateDirectory(_staging);
        await Assert.ThrowsAsync<IOException>(() => InteractivePackageBuilder.BuildAsync(CreateGraph(), _staging,
            async (cid, path, token) =>
            {
                await File.WriteAllBytesAsync(path, [], token).ConfigureAwait(false);
                return OperationResult.Success(new InteractiveSegmentAssets(null, []));
            }, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetDirectories(_staging));
    }

    [Fact]
    public async Task UnsupportedGraphDoesNotCreateOrDownloadPackage()
    {
        Directory.CreateDirectory(_staging);
        var original = CreateGraph();
        var nodes = new Dictionary<long, InteractiveVideoNode>(original.Nodes)
        {
            [1] = original.Nodes[1] with { HasHiddenVariables = true }
        };
        var called = false;
        await Assert.ThrowsAsync<NotSupportedException>(() => InteractivePackageBuilder.BuildAsync(
            original with { Nodes = nodes }, _staging,
            (_, _, _) => { called = true; return Task.FromResult(OperationResult.Success(new InteractiveSegmentAssets(null, []))); }, TestContext.Current.CancellationToken));
        Assert.False(called);
        Assert.Empty(Directory.GetDirectories(_staging));
    }

    [Fact]
    public async Task CancellationRemovesWholeUnpublishedPackage()
    {
        Directory.CreateDirectory(_staging);
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => InteractivePackageBuilder.BuildAsync(CreateGraph(), _staging,
            async (cid, path, token) =>
            {
                await File.WriteAllBytesAsync(path, [1, 2, 3], token).ConfigureAwait(false);
                await cancellation.CancelAsync().ConfigureAwait(false);
                return OperationResult.Success(new InteractiveSegmentAssets(null, []));
            }, cancellation.Token));
        Assert.Empty(Directory.GetDirectories(_staging));
    }

    private static InteractiveVideoGraph CreateGraph() => new(1, 1,
        new Dictionary<long, InteractiveVideoNode>
        {
            [1] = new(1, 10, "start", false,
                [new InteractiveVideoQuestion(1, -1, 1,
                    [new InteractiveVideoChoice(2, 20, "one", "", "", false, false),
                     new InteractiveVideoChoice(3, 20, "two", "", "", false, false)])], false),
            [2] = new(2, 20, "end one", true, [], false),
            [3] = new(3, 20, "end two", true, [], false)
        });

    public void Dispose()
    {
        if (Directory.Exists(_staging)) Directory.Delete(_staging, recursive: true);
    }
}
