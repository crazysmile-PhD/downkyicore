using System.Net;
using System.Net.Http.Headers;
using DownKyi.Infrastructure.Downloads;

namespace DownKyi.Infrastructure.Tests;

public sealed class DownloadAddressResolverTests
{
    private const string UserAgent = "DownKyi-Test/1.0";
    private const string Credentials = "fixture=download-probe";

    [Theory]
    [InlineData(0L, 0L, null)]
    [InlineData(0L, 65535L, null)]
    [InlineData(16L, 65535L, "\"version\"")]
    public void ResolvedHeadersBuildTheSameRequestForProbesAndTransfers(
        long start, long end, string? ifRange)
    {
        var headers = new DownloadRequestHeaders(
            [$"Cookie: {Credentials}", "Referer: https://www.bilibili.com"],
            UserAgent, CarriesCredentials: true);
        using var request = headers.CreateRequest(new Uri("https://www.bilibili.com/media"), start, end, ifRange);

        var range = Assert.Single(request.Headers.Range!.Ranges);
        Assert.Equal(start, range.From);
        Assert.Equal(end, range.To);
        Assert.Equal(ifRange, request.Headers.IfRange?.ToString());
        Assert.Equal("identity", Assert.Single(request.Headers.AcceptEncoding).Value);
        Assert.Equal(UserAgent, request.Headers.UserAgent.ToString());
        Assert.Equal(Credentials, Assert.Single(request.Headers.GetValues("Cookie")));
        Assert.Equal(new Uri("https://www.bilibili.com"), request.Headers.Referrer);
    }

    [Theory]
    [InlineData("https://bilibili.com/media", true)]
    [InlineData("https://www.bilibili.com/media", true)]
    [InlineData("https://cdn.example/media", false)]
    [InlineData("https://bilibili.com.example/media", false)]
    public async Task ProbeHeadersCarryCredentialsOnlyToBilibili(string address, bool carriesCredentials)
    {
        using var handler = new ProbeHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("bytes=0-0", request.Headers.Range?.ToString());
            Assert.Equal("identity", Assert.Single(request.Headers.AcceptEncoding).Value);
            Assert.Equal(UserAgent, request.Headers.UserAgent.ToString());
            Assert.Equal("https://www.bilibili.com", Assert.Single(request.Headers.GetValues("Origin")));
            Assert.Equal(new Uri("https://www.bilibili.com"), request.Headers.Referrer);
            Assert.Equal(carriesCredentials, request.Headers.Contains("Cookie"));
            if (carriesCredentials)
            {
                Assert.Equal(Credentials, Assert.Single(request.Headers.GetValues("Cookie")));
            }

            return new HttpResponseMessage(HttpStatusCode.PartialContent);
        });
        using var resolver = new DownloadAddressResolver(handler);

        var result = await resolver.ResolveAsync(address, UserAgent, Credentials, TestContext.Current.CancellationToken);

        var accepted = Assert.IsType<DownloadAddressAccepted>(result);
        Assert.Equal(new Uri(address), accepted.Address);
        Assert.Equal(carriesCredentials, accepted.Headers.CarriesCredentials);
        Assert.Equal(carriesCredentials, accepted.Headers.Headers.Contains($"Cookie: {Credentials}"));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task OpeningRequestTransfersTheValidatedBodyToExactlyOneMatchingWorker()
    {
        var token = TestContext.Current.CancellationToken;
        var validator = new EntityTagHeaderValue("\"v1\"");
        using var response = OpeningResponse("bytes 4-7/8", 4, validator);
        using var handler = new ProbeHandler((request, _) =>
        {
            Assert.Equal("bytes=4-7", request.Headers.Range?.ToString());
            Assert.Equal(validator, request.Headers.IfRange?.EntityTag);
            Assert.Equal(Credentials, Assert.Single(request.Headers.GetValues("Cookie")));
            return response;
        });
        using var resolver = new DownloadAddressResolver(handler);
        using (var opening = new DownloadOpeningRange(4, 7, 8, validator))
        {
            Assert.False(opening.Attempted);
            var result = await resolver.ResolveAsync(
                "https://www.bilibili.com/media", UserAgent, Credentials, opening, token);

            Assert.Null(Assert.IsType<DownloadAddressAccepted>(result).RangeProbe);
            Assert.True(opening.Attempted);
            Assert.Equal(1, handler.Calls);
            Assert.Same(response, opening.Response);
            Assert.Null(opening.TakeResponse(0, 7));
            Assert.Null(opening.TakeResponse(4, 6));
            var claims = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
                Task.Run(() => opening.TakeResponse(4, 7), token)));
            Assert.Same(response, Assert.Single(claims, claim => claim != null));
            Assert.Null(opening.Response);
        }

        Assert.Equal(new byte[4], await response.Content.ReadAsByteArrayAsync(token));
    }

    [Fact]
    public async Task OpeningValidatorIsNotForwardedAfterRedirect()
    {
        var validator = new EntityTagHeaderValue("\"v1\"");
        using var opening = new DownloadOpeningRange(4, 7, 8, validator);
        using var handler = new ProbeHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/media")
            {
                Assert.Equal(validator, request.Headers.IfRange?.EntityTag);
                return Redirect("https://other.example/resolved");
            }

            Assert.Equal("bytes=0-0", request.Headers.Range?.ToString());
            Assert.Null(request.Headers.IfRange);
            return OpeningResponse("bytes 0-0/8", 1, validator);
        });
        using var resolver = new DownloadAddressResolver(handler);

        var result = await resolver.ResolveAsync(
            "https://cdn.example/media", UserAgent, null, opening, TestContext.Current.CancellationToken);

        var accepted = Assert.IsType<DownloadAddressAccepted>(result);
        Assert.Equal(new Uri("https://other.example/resolved"), accepted.Address);
        Assert.Equal(8, accepted.RangeProbe?.TotalBytes);
        Assert.Null(opening.Response);
        Assert.Equal(2, handler.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.PartialContent)]
    [InlineData(HttpStatusCode.RequestedRangeNotSatisfiable)]
    public async Task RejectedOpeningIsDisposedAndDoesNotBecomeAProbe(HttpStatusCode status)
    {
        using var opening = new DownloadOpeningRange(0, 3, 8, null);
        using var response = OpeningResponse("bytes 0-0/8", 1);
        response.StatusCode = status;
        using var handler = new ProbeHandler((_, _) => response);
        using var resolver = new DownloadAddressResolver(handler);

        var result = await resolver.ResolveAsync(
            "https://cdn.example/media", UserAgent, null, opening, TestContext.Current.CancellationToken);

        Assert.Null(Assert.IsType<DownloadAddressAccepted>(result).RangeProbe);
        Assert.True(opening.Attempted);
        Assert.Null(opening.Response);
        Assert.Throws<ObjectDisposedException>(() => response.Content.ReadAsStream(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(0, 7, null, true)]
    [InlineData(0, 3, null, false)]
    [InlineData(0, 3, "W/\"v1\"", false)]
    [InlineData(0, 3, "*", false)]
    [InlineData(0, 3, "\"v1\"", true)]
    [InlineData(4, 7, null, false)]
    [InlineData(4, 7, "W/\"v1\"", false)]
    [InlineData(4, 7, "\"V1\"", false)]
    public void OpeningAcceptsOnlyContinuousDataAndDisposesOnlyOwnedBodies(
        int start, int end, string? entityTag, bool accepted)
    {
        var validator = start == 0 ? null : new EntityTagHeaderValue("\"v1\"");
        var tag = entityTag switch
        {
            null => null,
            "*" => EntityTagHeaderValue.Any,
            _ => EntityTagHeaderValue.Parse(entityTag)
        };
        using var response = OpeningResponse($"bytes {start}-{end}/8", end - start + 1, tag);
        response.Content.Headers.ContentEncoding.Add("identity");
        using (var opening = new DownloadOpeningRange(start, end, 8, validator))
        {
            Assert.Equal(accepted, opening.TryAccept(response));
        }

        if (accepted)
        {
            Assert.Throws<ObjectDisposedException>(() => response.Content.ReadAsStream(TestContext.Current.CancellationToken));
        }
        else
        {
            Assert.True(response.Content.ReadAsStream(TestContext.Current.CancellationToken).CanRead);
        }
    }

    [Theory]
    [InlineData("bytes 1-3/8", 3, null)]
    [InlineData("bytes 0-2/8", 3, null)]
    [InlineData("bytes 0-3/9", 4, null)]
    [InlineData("items 0-3/8", 4, null)]
    [InlineData("bytes 0-3/8", 5, null)]
    [InlineData("bytes 0-3/8", 4, "gzip")]
    public void OpeningRejectsUnexpectedRangeOrRepresentation(string range, int length, string? encoding)
    {
        using var opening = new DownloadOpeningRange(0, 3, 8, null);
        using var response = OpeningResponse(range, length, new EntityTagHeaderValue("\"v1\""));
        if (encoding != null) response.Content.Headers.ContentEncoding.Add(encoding);

        Assert.False(opening.TryAccept(response));
        Assert.Null(opening.Response);
    }

    [Fact]
    public void UnknownLengthRequiresAFreshUnconditionalOpening()
    {
        var validator = new EntityTagHeaderValue("\"v1\"");
        Assert.Throws<ArgumentOutOfRangeException>(() => new DownloadOpeningRange(0, 7, 0, validator));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DownloadOpeningRange(4, 7, 0, validator));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DownloadOpeningRange(4, 7, 0, null));
    }

    [Theory]
    [InlineData(4, 3)]
    [InlineData(8, 7)]
    [InlineData(12, 7)]
    public async Task UnknownLengthAdoptsOnlyTheExactOpeningRange(int total, int end)
    {
        using var opening = new DownloadOpeningRange(0, 7, 0, null);
        var tag = total > 8 ? new EntityTagHeaderValue("\"v1\"") : null;
        using var response = OpeningResponse($"bytes 0-{end}/{total}", end + 1, tag);
        using var handler = new ProbeHandler((request, _) =>
        {
            Assert.Equal("bytes=0-7", request.Headers.Range?.ToString());
            Assert.Null(request.Headers.IfRange);
            return response;
        });
        using var resolver = new DownloadAddressResolver(handler);

        var result = await resolver.ResolveAsync(
            "https://cdn.example/media", UserAgent, null, opening, TestContext.Current.CancellationToken);

        Assert.Null(Assert.IsType<DownloadAddressAccepted>(result).RangeProbe);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(total, opening.TotalBytes);
        Assert.Equal(end, opening.End);
        Assert.Same(response, opening.TakeResponse(0, end));
    }

    [Theory]
    [InlineData("bytes 0-7/*", 8, true)]
    [InlineData("bytes 1-7/12", 7, true)]
    [InlineData("bytes 0-2/4", 3, true)]
    [InlineData("bytes 0-6/12", 7, true)]
    [InlineData("bytes 0-8/12", 9, true)]
    [InlineData("bytes 0-3/4", 3, true)]
    [InlineData("bytes 0-7/12", 8, false)]
    public void RejectedOpeningCannotSetUnknownLengthOrChangeRequestedEnd(string range, int length, bool validated)
    {
        using var opening = new DownloadOpeningRange(0, 7, 0, null);
        using var response = OpeningResponse(range, length, validated ? new EntityTagHeaderValue("\"v1\"") : null);

        Assert.False(opening.TryAccept(response));
        Assert.Equal(0, opening.TotalBytes);
        Assert.Equal(7, opening.End);
        Assert.Null(opening.Response);
    }

    [Fact]
    public void ExactOpeningMayOmitContentLengthButCannotSupplyAnInvalidLength()
    {
        using var opening = new DownloadOpeningRange(0, 7, 8, null);
        using var invalid = OpeningResponse("bytes 0-7/8", 8);
        invalid.Content.Headers.ContentLength = null;
        Assert.True(invalid.Content.Headers.TryAddWithoutValidation("Content-Length", "invalid"));
        Assert.False(opening.TryAccept(invalid));

        using var omitted = OpeningResponse("bytes 0-7/8", 8);
        omitted.Content.Headers.ContentLength = null;
        Assert.True(opening.TryAccept(omitted));
    }

    [Fact]
    public void ResumedOpeningRequiresAStrongEntityTag()
    {
        Assert.Throws<ArgumentException>(() => new DownloadOpeningRange(4, 7, 8, null));
        Assert.Throws<ArgumentException>(() => new DownloadOpeningRange(4, 7, 8, EntityTagHeaderValue.Any));
        Assert.Throws<ArgumentException>(() => new DownloadOpeningRange(4, 7, 8, new EntityTagHeaderValue("\"v1\"", true)));
    }

    [Fact]
    public async Task OnlyTheFinalRedirectResponseSuppliesRangeMetadata()
    {
        using var handler = new ProbeHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/media") return Redirect("/resolved");
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent([42])
            };
            response.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(0, 0, 123);
            response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"version\"");
            return response;
        });
        using var resolver = new DownloadAddressResolver(handler);
        var result = await resolver.ResolveAsync(
            "https://cdn.example/media", UserAgent, null, TestContext.Current.CancellationToken);

        var accepted = Assert.IsType<DownloadAddressAccepted>(result);
        Assert.Equal(new Uri("https://cdn.example/resolved"), accepted.Address);
        Assert.NotNull(accepted.RangeProbe);
        Assert.Equal(123, accepted.RangeProbe.TotalBytes);
        Assert.Equal("\"version\"", accepted.RangeProbe.ETag?.Tag);
        Assert.Equal(2, handler.Calls);
    }

    [Theory]
    [InlineData("bytes 1-1/20", 1, null)]
    [InlineData("bytes 0-0/*", 1, null)]
    [InlineData("items 0-0/20", 1, null)]
    [InlineData("bytes 0-0/20", 2, null)]
    [InlineData("bytes 0-0/20", 1, "gzip")]
    public async Task AmbiguousProbeDoesNotSupplyReusableRangeMetadata(string range, int length, string? encoding)
    {
        using var handler = new ProbeHandler((_, _) =>
        {
            var content = new ByteArrayContent(new byte[length]);
            content.Headers.ContentRange = System.Net.Http.Headers.ContentRangeHeaderValue.Parse(range);
            if (encoding != null) content.Headers.ContentEncoding.Add(encoding);
            return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
        });
        using var resolver = new DownloadAddressResolver(handler);
        var result = await resolver.ResolveAsync(
            "https://cdn.example/media", UserAgent, null, TestContext.Current.CancellationToken);

        Assert.Null(Assert.IsType<DownloadAddressAccepted>(result).RangeProbe);
    }

    [Fact]
    public async Task RelativeSameOriginRedirectRetainsCredentials()
    {
        var calls = 0;
        using var handler = new ProbeHandler((request, _) =>
        {
            Assert.Equal(Credentials, Assert.Single(request.Headers.GetValues("Cookie")));
            return ++calls == 1
                ? Redirect("/resolved")
                : new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var resolver = new DownloadAddressResolver(handler);

        var result = await resolver.ResolveAsync(
            "https://www.bilibili.com/media", UserAgent, Credentials, TestContext.Current.CancellationToken);

        var accepted = Assert.IsType<DownloadAddressAccepted>(result);
        Assert.Equal(new Uri("https://www.bilibili.com/resolved"), accepted.Address);
        Assert.Equal(2, handler.Calls);
    }

    [Theory]
    [InlineData("https://cdn.example/media", "download.transfer.credentialed-redirect")]
    [InlineData("https://api.bilibili.com/media", "download.transfer.credentialed-redirect")]
    [InlineData("https://www.bilibili.com:444/media", "download.transfer.credentialed-redirect")]
    [InlineData("http://www.bilibili.com/media", "download.transfer.insecure-redirect")]
    public async Task UnsafeRedirectIsRejectedBeforeSendingAnotherRequest(string location, string errorCode)
    {
        using var handler = new ProbeHandler((_, _) => Redirect(location));
        using var resolver = new DownloadAddressResolver(handler);

        var result = await resolver.ResolveAsync(
            "https://www.bilibili.com/media", UserAgent, Credentials, TestContext.Current.CancellationToken);

        var rejected = Assert.IsType<DownloadAddressCandidateRejected>(result);
        Assert.Equal(errorCode, rejected.ErrorCode);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task UncredentialedRedirectRebuildsHeadersForTheDestination()
    {
        var calls = 0;
        using var handler = new ProbeHandler((request, _) =>
        {
            Assert.Equal(calls > 0, request.Headers.Contains("Cookie"));
            return ++calls == 1
                ? Redirect("https://www.bilibili.com/resolved")
                : new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var resolver = new DownloadAddressResolver(handler);

        var result = await resolver.ResolveAsync(
            "https://cdn.example/media", UserAgent, Credentials, TestContext.Current.CancellationToken);

        var accepted = Assert.IsType<DownloadAddressAccepted>(result);
        Assert.True(accepted.Headers.CarriesCredentials);
        Assert.Equal(new Uri("https://www.bilibili.com/resolved"), accepted.Address);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task RedirectLoopStopsAfterFiveRedirects()
    {
        using var handler = new ProbeHandler((_, _) => Redirect("/again"));
        using var resolver = new DownloadAddressResolver(handler);

        var result = await resolver.ResolveAsync(
            "https://cdn.example/media", UserAgent, null, TestContext.Current.CancellationToken);

        var rejected = Assert.IsType<DownloadAddressCandidateRejected>(result);
        Assert.Equal("download.transfer.redirect-limit", rejected.ErrorCode);
        Assert.Equal(6, handler.Calls);
    }

    [Theory]
    [InlineData("http://cdn.example/media")]
    [InlineData("/relative")]
    public async Task InsecureAddressIsRejectedWithoutNetworkAccess(string address)
    {
        using var handler = new ProbeHandler((_, _) => throw new InvalidOperationException("Unexpected request."));
        using var resolver = new DownloadAddressResolver(handler);

        var result = await resolver.ResolveAsync(address, UserAgent, null, TestContext.Current.CancellationToken);

        var rejected = Assert.IsType<DownloadAddressCandidateRejected>(result);
        Assert.Equal("download.transfer.insecure-address", rejected.ErrorCode);
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData("agent\r\nInjected: value", "fixture=value")]
    [InlineData(UserAgent, "fixture=value\r\nInjected: value")]
    public async Task HeaderInjectionIsRejectedBeforeNetworkAccess(string userAgent, string credentials)
    {
        using var handler = new ProbeHandler((_, _) => throw new InvalidOperationException("Unexpected request."));
        using var resolver = new DownloadAddressResolver(handler);

        await Assert.ThrowsAsync<ArgumentException>(() => resolver.ResolveAsync(
            "https://www.bilibili.com/media", userAgent, credentials, TestContext.Current.CancellationToken));

        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task TlsFailureRetainsItsStableCode()
    {
        var cause = new HttpRequestException("certificate has expired");
        using var handler = new ProbeHandler((_, _) => throw cause);
        using var resolver = new DownloadAddressResolver(handler);

        var result = await resolver.ResolveAsync(
            "https://cdn.example/media", UserAgent, null, TestContext.Current.CancellationToken);

        var rejected = Assert.IsType<DownloadAddressCandidateRejected>(result);
        Assert.Equal("download.transfer.tls.expired", rejected.ErrorCode);
        Assert.Same(cause, rejected.Cause);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransportCancellationWithoutCallerCancellationIsTypedTimeout(bool wrapped)
    {
        OperationCanceledException transportError = wrapped
            ? new TaskCanceledException("fixture timeout", new TimeoutException("ConnectTimeout"))
            : new OperationCanceledException("fixture transport cancellation");
        using var handler = new ProbeHandler((_, _) => throw transportError);
        using var resolver = new DownloadAddressResolver(handler);

        var result = await resolver.ResolveAsync(
            "https://cdn.example/media", UserAgent, null, TestContext.Current.CancellationToken);

        Assert.Same(transportError, Assert.IsType<DownloadAddressTimedOut>(result).Cause);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task ProbeDeadlineBoundsResponseHeaderWait()
    {
        using var handler = new AsyncProbeHandler(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var resolver = new DownloadAddressResolver(
            handler,
            TimeSpan.FromMilliseconds(50));

        var result = await resolver.ResolveAsync(
            "https://cdn.example/media", UserAgent, null, TestContext.Current.CancellationToken);

        Assert.IsType<DownloadAddressTimedOut>(result);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task TransportFailureIsReturnedAsTypedOutcome()
    {
        var cause = new HttpRequestException(HttpRequestError.ConnectionError, "fixture connection reset");
        using var handler = new ProbeHandler((_, _) => throw cause);
        using var resolver = new DownloadAddressResolver(handler);

        var result = await resolver.ResolveAsync(
            "https://cdn.example/media", UserAgent, null, TestContext.Current.CancellationToken);

        Assert.Same(cause, Assert.IsType<DownloadAddressTransportFailure>(result).Cause);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task CancellationRemainsCancellationAndResolverOwnsItsHandler()
    {
        using var cancellation = new CancellationTokenSource();
        using var handler = new ProbeHandler((_, token) =>
        {
            cancellation.Cancel();
            token.ThrowIfCancellationRequested();
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using (var resolver = new DownloadAddressResolver(handler))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resolver.ResolveAsync(
                "https://cdn.example/media", UserAgent, null, cancellation.Token));
        }

        Assert.True(handler.IsDisposed);
        Assert.Equal(1, handler.Calls);
    }

    private static HttpResponseMessage OpeningResponse(string range, int length, EntityTagHeaderValue? tag = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent(new byte[length])
        };
        response.Content.Headers.ContentRange = ContentRangeHeaderValue.Parse(range);
        response.Headers.ETag = tag;
        return response;
    }

    private static HttpResponseMessage Redirect(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return response;
    }

    private sealed class ProbeHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> send)
        : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public bool IsDisposed { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(send(request, cancellationToken));
        }

        protected override void Dispose(bool disposing)
        {
            IsDisposed |= disposing;
            base.Dispose(disposing);
        }
    }

    private sealed class AsyncProbeHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Calls++;
            return send(request, cancellationToken);
        }
    }
}
