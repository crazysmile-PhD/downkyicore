using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using DownKyi.Infrastructure.Downloads;
using DownKyi.Services.Download;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Tests;

public sealed class AdaptiveMirrorDownloadTests : IDisposable
{
    private const int MiB = 1024 * 1024;
    private const int Workers = 4;
    private const string Version = "\"media-v1\"";
    private static readonly byte[] Payload = RandomNumberGenerator.GetBytes(8 * MiB + 119);
    private static readonly BuiltinRangeSource Primary = Source("a.invalid");
    private static readonly BuiltinRangeSource Second = Source("b.invalid");
    private static readonly BuiltinRangeSource Third = Source("c.invalid");
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("downkyi-mirrors-");
    private string Target => Path.Combine(_directory.FullName, "media.bin");

    [Fact]
    public async Task ThreeOriginsServeDisjointRangesConcurrentlyWithinOneWorkerBudget()
    {
        var gate = new Lock();
        var hosts = new HashSet<string>(StringComparer.Ordinal);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var peak = 0;
        var active = 0;
        async Task WaitForAllOriginsAsync(Part part, CancellationToken token)
        {
            if (part.Host == Primary.Address.Host && part.Start < 5 * MiB) return;
            lock (gate)
            {
                peak = Math.Max(peak, ++active);
                hosts.Add(part.Host);
                if (hosts.Count == 3) ready.TrySetResult();
            }
            try
            {
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(true);
            }
            finally
            {
                lock (gate) active--;
            }
        }

        using var origins = new Origins { BeforeHeaders = WaitForAllOriginsAsync };
        await DownloadAsync(origins, [Second, Third]);

        Assert.InRange(peak, 3, Workers);
        Assert.Equal(0, active);
        long position = 0;
        foreach (var part in origins.Requests.OrderBy(static part => part.Start))
        {
            Assert.Equal(position, part.Start);
            position = part.End + 1;
        }
        Assert.Equal(Payload.LongLength, position);
    }

    [Theory]
    [InlineData(HttpStatusCode.PartialContent, "\"different\"", false)]
    [InlineData(HttpStatusCode.PartialContent, null, false)]
    [InlineData(HttpStatusCode.PartialContent, "W/\"media-v1\"", false)]
    [InlineData(HttpStatusCode.PartialContent, Version, true)]
    [InlineData(HttpStatusCode.OK, Version, false)]
    [InlineData(HttpStatusCode.TooManyRequests, Version, false)]
    public async Task RejectedMirrorBytesAreNeverCommittedAndPrimaryFillsTheGap(
        HttpStatusCode status, string? tag, bool wrongTotal)
    {
        using var origins = new Origins
        {
            MirrorResponse = part => Respond(part, tag, status, corrupt: true, wrongTotal: wrongTotal)
        };
        await DownloadAsync(origins, [Second]);
        VerifyRetries(origins, retained: 0);
    }

    [Fact]
    public async Task ConnectionResetOnMirrorReassignsTheRange()
    {
        using var origins = new Origins
        {
            MirrorResponse = static _ => throw new IOException("Reset", new SocketException((int)SocketError.ConnectionReset))
        };
        await DownloadAsync(origins, [Second]);
        VerifyRetries(origins, retained: 0);
    }

    [Fact]
    public async Task InterruptedMirrorRetriesOnlyTheUnwrittenSuffixOnPrimary()
    {
        const int retained = 8192;
        using var origins = new Origins
        {
            MirrorResponse = static part => Respond(part, available: retained)
        };
        await DownloadAsync(origins, [Second]);
        VerifyRetries(origins, retained);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("W/\"media-v1\"")]
    public async Task LastModifiedWithoutStrongEntityTagCannotAuthorizeAnotherOrigin(string? tag)
    {
        using var origins = new Origins { PrimaryTag = tag };
        await DownloadAsync(origins, [Second, Third]);
        Assert.True(origins.Requests.Count > 1);
        Assert.All(origins.Requests, static part => Assert.Equal(Primary.Address.Host, part.Host));
    }

    [Fact]
    public async Task CallerCancellationAtMirrorPreservesAPrimaryCheckpointAndResumesMissingBytes()
    {
        var token = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var origins = new Origins
        {
            BeforeHeaders = async (part, requestToken) =>
            {
                if (part.Host != Second.Address.Host) return;
                await stop.CancelAsync().ConfigureAwait(true);
                requestToken.ThrowIfCancellationRequested();
            }
        };
        using var downloader = CreateDownloader(origins, [Second]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            downloader.DownloadAsync(Target, Payload.Length, stop.Token));
        Assert.False(File.Exists(Target));

        long retained;
        await using (var stream = File.OpenRead(Target + ".download"))
        {
            var (chunks, identity) = await BuiltinRangeCheckpoint.ReadAsync(stream, Payload.Length, token);
            Assert.Equal(BuiltinRangeResourceIdentity.HashAddress(Primary.Address), identity?.AddressHash);
            retained = chunks.Sum(static chunk => chunk.Position);
            Assert.InRange(retained, 1, Payload.LongLength - 1);
        }

        using var resumed = new Origins();
        await DownloadAsync(resumed, []);
        Assert.Equal(Payload.LongLength - retained, resumed.Requests.Sum(static part => part.Length));
    }

    private static void VerifyRetries(Origins origins, int retained)
    {
        var attempts = origins.Requests.Where(static part => part.Host == Second.Address.Host).ToArray();
        Assert.NotEmpty(attempts);
        foreach (var attempt in attempts)
        {
            Assert.Contains(new Part(Primary.Address.Host, attempt.Start + retained, attempt.End), origins.Requests);
        }
    }

    private async Task DownloadAsync(Origins origins, IReadOnlyList<BuiltinRangeSource> mirrors)
    {
        var token = TestContext.Current.CancellationToken;
        using var downloader = CreateDownloader(origins, mirrors);
        var result = await downloader.DownloadAsync(Target, Payload.Length, token).ConfigureAwait(true);
        Assert.Equal(Payload.LongLength, result.ReceivedBytes);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(Target, token).ConfigureAwait(true));
        Assert.False(File.Exists(Target + ".download"));
    }

    private static BuiltinRangeDownloader CreateDownloader(Origins origins, IReadOnlyList<BuiltinRangeSource> mirrors)
    {
        var clock = new FrozenClock();
        return new BuiltinRangeDownloader(origins, Primary.Address, Primary.Headers, Workers,
            static (_, _) => { }, NullLogger.Instance, disposeHandler: false,
            schedulingPolicy: new BuiltinRangeSchedulingPolicy(clock),
            adaptiveSession: new AdaptiveDownloadSession(Workers, clock), mirrors: mirrors,
            mirrorProbe: new DownloadRangeProbe(Payload.Length, EntityTagHeaderValue.Parse(Version), null, null));
    }

    private static BuiltinRangeSource Source(string host) =>
        new(new Uri($"https://{host}/media"), new DownloadRequestHeaders(
            [$"X-Origin: {host}"], "DownKyi-Test", CarriesCredentials: false));

    private static HttpResponseMessage Respond(
        Part part, string? tag = Version, HttpStatusCode status = HttpStatusCode.PartialContent,
        bool corrupt = false, bool wrongTotal = false, int? available = null)
    {
        var length = checked((int)part.Length);
        var response = new HttpResponseMessage(status)
        {
            Content = corrupt
                ? new ByteArrayContent(new byte[length])
                : new ByteArrayContent(Payload, checked((int)part.Start), available ?? length)
        };
        response.Content.Headers.ContentLength = length;
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(
            part.Start, part.End, Payload.LongLength + (wrongTotal ? 1 : 0));
        response.Content.Headers.LastModified = DateTimeOffset.UnixEpoch;
        response.Headers.Date = DateTimeOffset.UnixEpoch.AddDays(1);
        if (tag != null) response.Headers.ETag = EntityTagHeaderValue.Parse(tag);
        return response;
    }

    private sealed class FrozenClock : TimeProvider
    {
        public override long GetTimestamp() => 1;
    }

    private sealed record Part(string Host, long Start, long End)
    {
        public long Length => End - Start + 1;
    }

    private sealed class Origins : HttpMessageHandler
    {
        public ConcurrentQueue<Part> Requests { get; } = new();
        public string? PrimaryTag { get; init; } = Version;
        public Func<Part, CancellationToken, Task>? BeforeHeaders { get; init; }
        public Func<Part, HttpResponseMessage>? MirrorResponse { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var host = request.RequestUri!.Host;
            Assert.Equal(host, Assert.Single(request.Headers.GetValues("X-Origin")));
            var range = Assert.Single(request.Headers.Range?.Ranges ?? []);
            var part = new Part(host, range.From!.Value, range.To!.Value);
            if (part is { Start: 0, End: 0 })
            {
                Assert.Equal(Primary.Address.Host, host);
                return Respond(part, PrimaryTag);
            }
            Requests.Enqueue(part);
            if (BeforeHeaders != null) await BeforeHeaders(part, cancellationToken).ConfigureAwait(false);
            if (host == Primary.Address.Host) return Respond(part, PrimaryTag);
            Assert.Equal(Version, request.Headers.IfRange?.EntityTag?.Tag);
            if (MirrorResponse != null) return MirrorResponse(part);
            return Respond(part);
        }
    }

    public void Dispose() => _directory.Delete(recursive: true);
}
