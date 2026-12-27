using System.Net;
using System.Security.Cryptography;
using DownKyi.Domain.Downloads;
using DownKyi.Infrastructure.Downloads;
using DownKyi.Services.Download;
using DownKyi.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Tests;

public sealed class DownloadMirrorSurveyTests : IDisposable
{
    private static readonly byte[] Payload = RandomNumberGenerator.GetBytes(8 * 1024 * 1024 + 53);
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("downkyi-mirror-survey-");
    private readonly TestSettingsStore _settings = new();

    [Theory]
    [InlineData("match", 3)]
    [InlineData("prefix", 1)]
    [InlineData("tag", 1)]
    [InlineData("weak", 1)]
    [InlineData("length", 1)]
    [InlineData("range", 1)]
    [InlineData("redirect", 1)]
    [InlineData("changed", 1)]
    public async Task LiveTransferSharesRangesOnlyAcrossMatchingSurveysAndConfirmedPrimary(
        string condition, int dataSources)
    {
        var token = TestContext.Current.CancellationToken;
        var first = Server(condition == "changed" ? "changed" : "match");
        await using var firstLifetime = first.ConfigureAwait(true);
        var second = Server(condition);
        await using var secondLifetime = second.ConfigureAwait(true);
        var third = Server(condition);
        await using var thirdLifetime = third.ConfigureAwait(true);
        var servers = condition == "match" ? new[] { first, second, third } : [first, second];
        var request = Request(servers.Select(static server => server.Url.AbsoluteUri).ToArray());
        var backend = new SurveyBackend(Backend(condition == "redirect"));
        var result = await Coordinator(backend).TransferAsync(request, token);

        Assert.Equal(DownloadTransferOutcome.Succeeded, result.Outcome);
        Assert.All(servers, static server => Assert.Contains(server.Requests, IsSurvey));
        Assert.Equal(dataSources, servers.Count(static server => server.Requests.Any(static r => r.RangeStart > 0)));
        Assert.Equal(Payload, await File.ReadAllBytesAsync(Path.Combine(_directory.FullName, "media"), token));
    }

    [Fact]
    public async Task DuplicateResolvedOriginsAndRetriesCannotReuseAdditionalCredentials()
    {
        var token = TestContext.Current.CancellationToken;
        var first = Server("match");
        await using var firstLifetime = first.ConfigureAwait(true);
        var second = Server("match");
        await using var secondLifetime = second.ConfigureAwait(true);
        var request = Request([first.Url.AbsoluteUri, first.Url.AbsoluteUri + "?alias", second.Url.AbsoluteUri]);
        var backend = new SurveyBackend(Backend(false), retry: true);
        var result = await Coordinator(backend).TransferAsync(request, token);

        Assert.Equal(DownloadTransferOutcome.Succeeded, result.Outcome);
        Assert.Equal(2, backend.Attempts.Count);
        var samples = backend.Attempts[0].SourceSamples;
        Assert.Equal(2, samples.Count);
        Assert.NotEqual(samples[0].Source.Address.Authority, samples[1].Source.Address.Authority);
        Assert.Equal(backend.Attempts[0].Urls[0], samples[0].Source.Address.AbsoluteUri);
        Assert.All(samples, static sample =>
        {
            Assert.Equal(sample.Source.Address.Authority, sample.Source.Headers.UserAgent);
            Assert.DoesNotContain(sample.Source.Address.AbsoluteUri, sample.ToString(), StringComparison.Ordinal);
        });
        Assert.Empty(backend.Attempts[1].SourceSamples);
    }

    private BuiltinTransferBackend Backend(bool redirect)
    {
        var resolutions = 0;
        return new BuiltinTransferBackend(TestLoginCookieStore.EmptyProvider, _settings.Store,
            new DownloadDiagnosticLogger(NullLogger<DownloadDiagnosticLogger>.Instance),
            NullLogger<BuiltinTransferBackend>.Instance,
            _ => new FixtureResolver(redirect && Interlocked.Increment(ref resolutions) > 2));
    }

    private static DownloadTransferCoordinator Coordinator(ITransferBackend backend) =>
        new(backend, new DownloadRetryPolicy(baseDelay: TimeSpan.Zero), TimeProvider.System,
            NullLogger<DownloadTransferCoordinator>.Instance);

    private DownloadTransferRequest Request(string[] addresses) => new(
        new DownloadTaskId("mirror-survey"), addresses, _directory.FullName, "media", 0,
        static () => { }, static () => false, static _ => { }, static (_, _) => Task.CompletedTask,
        TestContext.Current.CancellationToken, _directory.FullName)
    {
        AdaptiveSession = new AdaptiveDownloadSession(4, TimeProvider.System)
    };

    private static bool IsSurvey(LoopbackHttpRequest request) =>
        request is { RangeStart: 0, RangeEnd: 65535 };

    private static LoopbackHttpServer Server(string condition) =>
        LoopbackHttpServer.CreateRequestAware(request =>
        {
            var start = (int)(request.RangeStart ?? 0);
            var end = (int)(request.RangeEnd ?? Payload.Length - 1);
            var total = Payload.Length;
            var body = Payload.AsMemory(start, end - start + 1);
            var tag = "\"resource\"";
            if (IsSurvey(request))
            {
                switch (condition)
                {
                    case "prefix": body = new byte[body.Length]; break;
                    case "tag": tag = "\"other\""; break;
                    case "weak": tag = "W/\"resource\""; break;
                    case "length": total++; break;
                    case "range": end--; break;
                }
            }
            else if (condition == "changed")
            {
                tag = "\"after-survey\"";
            }

            return new LoopbackResponse(HttpStatusCode.PartialContent, BodyBytes: body,
                Headers: new Dictionary<string, string>
                {
                    ["Content-Range"] = FormattableString.Invariant($"bytes {start}-{end}/{total}"),
                    ["ETag"] = tag
                });
        });

    private sealed class FixtureResolver(bool redirect) : IDownloadAddressResolver
    {
        public Task<DownloadAddressResolution> ResolveAsync(
            string address, string userAgent, string? credentials, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var uri = new Uri(redirect ? address + "?changed" : address);
            return Task.FromResult<DownloadAddressResolution>(
                new DownloadAddressAccepted(uri, new DownloadRequestHeaders([], uri.Authority, false)));
        }

        public void Dispose() { }
    }

    private sealed class SurveyBackend(BuiltinTransferBackend backend, bool retry = false) :
        ITransferBackend, IDownloadSourceProbe
    {
        private readonly TaskCompletionSource _surveyed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _completed;
        public string Name => backend.Name;
        public List<DownloadTransferRequest> Attempts { get; } = [];

        public async Task<DownloadSourceObservation> ProbeAsync(
            DownloadTransferRequest transfer, string address, CancellationToken cancellationToken)
        {
            var observation = await backend.ProbeAsync(transfer, address, cancellationToken).ConfigureAwait(false);
            if (Interlocked.Increment(ref _completed) == transfer.Urls.Count)
                _surveyed.TrySetResult();
            await _surveyed.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            return observation;
        }

        public Task<DownloadTransferResult> TransferAsync(DownloadTransferRequest request)
        {
            Attempts.Add(request);
            if (!retry) return backend.TransferAsync(request);
            return Task.FromResult(Attempts.Count == 1
                ? DownloadTransferResult.Failed(DownloadTransferFailureKind.TransientNetwork, "fixture")
                : DownloadTransferResult.Succeeded());
        }
    }

    public void Dispose()
    {
        _settings.Dispose();
        _directory.Delete(recursive: true);
    }
}
