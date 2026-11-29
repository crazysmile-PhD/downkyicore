using System.Net;
using DownKyi.Application.Bilibili;
using DownKyi.Infrastructure.Bilibili;

namespace DownKyi.Infrastructure.Tests;

public sealed class BilibiliBinaryBodyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoppingAFileBodyPreservesTheTargetAndRemovesTheTemporaryOutput(bool callerCancellation)
    {
        var clock = new BodyDeadlineClock();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var body = new PendingBodyStream();
        using var factory = new TestHttpClientFactory((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) }));
        var transport = new BilibiliHttpTransport(factory, clock, static (_, _) => Task.CompletedTask);
        var client = new BilibiliApiClient(transport, new EmptyCookieProvider(), new StubBuvidProvider());
        var output = Path.Combine(Path.GetTempPath(), $"downkyi-body-{Guid.NewGuid():N}.bin");
        var original = new byte[] { 9, 8, 7 };
        await File.WriteAllBytesAsync(output, original, TestContext.Current.CancellationToken);
        var operation = client.DownloadFileAsync(
            new BilibiliHttpRequest("https://example.invalid/body", includeCredentials: false, attempts: 1),
            output, cancellation.Token);
        try
        {
            await body.ReadStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
            if (callerCancellation)
            {
                await cancellation.CancelAsync();
            }
            else
            {
                clock.Expire();
            }

            var failure = await Record.ExceptionAsync(() => operation.WaitAsync(
                TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));

            if (callerCancellation)
            {
                Assert.IsAssignableFrom<OperationCanceledException>(failure);
                Assert.True(operation.IsCanceled);
            }
            else
            {
                var timeout = Assert.IsType<BilibiliHttpRequestException>(failure);
                Assert.Equal(BilibiliHttpFailureKind.Timeout, timeout.FailureKind);
                Assert.True(operation.IsFaulted);
            }
            Assert.True(body.IsDisposed);
            Assert.Equal(original, await File.ReadAllBytesAsync(output, TestContext.Current.CancellationToken));
            Assert.False(File.Exists($"{output}.download"));
        }
        finally
        {
            body.Release.TrySetResult();
            await Record.ExceptionAsync(() => operation.WaitAsync(
                TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
            File.Delete(output);
            File.Delete($"{output}.download");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BodyDeadlinesUseTheOriginalAttemptBudgetAndDisposeEachAttempt(bool buffered)
    {
        var clock = new BodyDeadlineClock();
        using var first = new PendingBodyStream();
        using var second = new PendingBodyStream();
        var calls = 0;
        var delays = new List<TimeSpan>();
        using var factory = new TestHttpClientFactory((_, _) =>
        {
            calls++;
            if (calls == 2)
            {
                Assert.True(first.IsDisposed);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(calls == 1 ? first : second)
            });
        });
        var transport = new BilibiliHttpTransport(factory, clock, (delay, _) =>
        {
            delays.Add(delay);
            return Task.CompletedTask;
        });
        Task operation = buffered
            ? transport.GetBytesAsync(CreateRequest, 2, TestContext.Current.CancellationToken)
            : transport.CopyToAsync(CreateRequest, static () => new MemoryStream(), 2, TestContext.Current.CancellationToken);
        try
        {
            await first.ReadStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
            clock.Expire();
            await second.ReadStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
            clock.Expire();
            var failure = await Assert.ThrowsAsync<BilibiliHttpRequestException>(() => operation);

            Assert.Equal(BilibiliHttpFailureKind.Timeout, failure.FailureKind);
            Assert.Equal(2, calls);
            Assert.Equal(BilibiliHttpTransport.GetBackoff(1), Assert.Single(delays));
            Assert.True(first.IsDisposed);
            Assert.True(second.IsDisposed);
        }
        finally
        {
            first.Release.TrySetResult();
            second.Release.TrySetResult();
            await Record.ExceptionAsync(() => operation.WaitAsync(
                TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task BinaryCallerCancellationStopsWithoutRetrying()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var body = new PendingBodyStream();
        var calls = 0;
        using var factory = new TestHttpClientFactory((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) });
        });
        var transport = new BilibiliHttpTransport(factory, TimeProvider.System, static (_, _) => Task.CompletedTask);
        var operation = transport.GetBytesAsync(CreateRequest, 3, cancellation.Token);
        try
        {
            await body.ReadStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);

            Assert.True(operation.IsCanceled);
            Assert.True(body.IsDisposed);
            Assert.Equal(1, calls);
        }
        finally
        {
            body.Release.TrySetResult();
            await Record.ExceptionAsync(() => operation);
        }
    }

    [Theory]
    [InlineData(true, HttpStatusCode.Unauthorized, BilibiliHttpFailureKind.Authentication, 1)]
    [InlineData(false, HttpStatusCode.Forbidden, BilibiliHttpFailureKind.Authentication, 1)]
    [InlineData(true, HttpStatusCode.NotFound, BilibiliHttpFailureKind.HttpStatus, 1)]
    [InlineData(false, HttpStatusCode.Gone, BilibiliHttpFailureKind.HttpStatus, 1)]
    [InlineData(true, HttpStatusCode.TooManyRequests, BilibiliHttpFailureKind.RateLimited, 3)]
    [InlineData(false, HttpStatusCode.ServiceUnavailable, BilibiliHttpFailureKind.HttpStatus, 3)]
    public async Task BinaryOperationsPreserveHttpFailureClassificationAndBudget(
        bool buffered,
        HttpStatusCode status,
        BilibiliHttpFailureKind kind,
        int expectedCalls)
    {
        var calls = 0;
        var destinations = 0;
        using var factory = new TestHttpClientFactory((_, _) =>
        {
            calls++;
            return BilibiliTestResponses.CompletedJson(status);
        });
        var transport = new BilibiliHttpTransport(factory, TimeProvider.System, static (_, _) => Task.CompletedTask);
        Task operation = buffered
            ? transport.GetBytesAsync(CreateRequest, 3, TestContext.Current.CancellationToken)
            : transport.CopyToAsync(CreateRequest, () =>
            {
                destinations++;
                return new MemoryStream();
            }, 3, TestContext.Current.CancellationToken);

        var failure = await Assert.ThrowsAsync<BilibiliHttpRequestException>(() => operation);

        Assert.Equal(kind, failure.FailureKind);
        Assert.Equal(status, failure.StatusCode);
        Assert.Equal(expectedCalls, calls);
        Assert.Equal(0, destinations);
    }

    [Theory]
    [InlineData("open", false)]
    [InlineData("write", false)]
    [InlineData("flush", false)]
    [InlineData("dispose", false)]
    [InlineData("source-and-dispose", false)]
    [InlineData("write", true)]
    public async Task DestinationFailuresKeepTheirOriginalExceptionWithoutNetworkRetries(string phase, bool permission)
    {
        var calls = 0;
        var delays = 0;
        Exception expected = permission ? new UnauthorizedAccessException("Fixture output denied.") : new IOException("Fixture output failure.");
        using var body = new PendingBodyStream(
            readFailure: phase == "source-and-dispose" ? new IOException("Fixture source failure.") : null);
        body.Release.TrySetResult();
        using var factory = new TestHttpClientFactory((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) });
        });
        var transport = new BilibiliHttpTransport(factory, TimeProvider.System, (_, _) =>
        {
            delays++;
            return Task.CompletedTask;
        });
        using var output = new FailingOutputStream(phase, expected);

        var failure = await Record.ExceptionAsync(() => transport.CopyToAsync(CreateRequest, () =>
        {
            if (phase == "open")
            {
                throw expected;
            }

            return output;
        }, 3, TestContext.Current.CancellationToken));

        Assert.Same(expected, failure);
        Assert.Equal(1, calls);
        Assert.Equal(0, delays);
        Assert.True(body.IsDisposed);
        if (phase != "open")
        {
            Assert.True(output.IsDisposed);
        }
    }

    [Fact]
    public async Task RetryingATruncatedBodyReplacesItsPartialBytesBeforePublishing()
    {
        var calls = 0;
        using var first = new PendingBodyStream(new byte[81920], new IOException("Fixture truncated body."));
        first.Release.TrySetResult();
        using var factory = new TestHttpClientFactory((_, _) =>
        {
            calls++;
            if (calls > 1)
            {
                Assert.True(first.IsDisposed);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = calls == 1 ? new StreamContent(first) : new ByteArrayContent([7, 8])
            });
        });
        var transport = new BilibiliHttpTransport(factory, TimeProvider.System, static (_, _) => Task.CompletedTask);
        var client = new BilibiliApiClient(transport, new EmptyCookieProvider(), new StubBuvidProvider());
        var output = Path.Combine(Path.GetTempPath(), $"downkyi-retry-body-{Guid.NewGuid():N}.bin");
        try
        {
            await client.DownloadFileAsync(
                new BilibiliHttpRequest("https://example.invalid/body", includeCredentials: false, attempts: 2),
                output, TestContext.Current.CancellationToken);

            Assert.Equal(new byte[] { 7, 8 }, await File.ReadAllBytesAsync(output, TestContext.Current.CancellationToken));
            Assert.Equal(2, calls);
            Assert.False(File.Exists($"{output}.download"));
        }
        finally
        {
            File.Delete(output);
            File.Delete($"{output}.download");
        }
    }

    [Fact]
    public async Task FileBodyWritesItsPrefixBeforeEofAndPublishesOnlyWhenComplete()
    {
        var prefix = new byte[81920];
        Array.Fill<byte>(prefix, 6);
        using var body = new PendingBodyStream(prefix);
        using var factory = new TestHttpClientFactory((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) }));
        var transport = new BilibiliHttpTransport(factory, TimeProvider.System, static (_, _) => Task.CompletedTask);
        var client = new BilibiliApiClient(transport, new EmptyCookieProvider(), new StubBuvidProvider());
        var output = Path.Combine(Path.GetTempPath(), $"downkyi-stream-body-{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(output, [9], TestContext.Current.CancellationToken);
        var operation = client.DownloadFileAsync(
            new BilibiliHttpRequest("https://example.invalid/body", includeCredentials: false),
            output, TestContext.Current.CancellationToken);
        try
        {
            await body.ReadStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(prefix.Length, new FileInfo($"{output}.download").Length);
            Assert.Equal(new byte[] { 9 }, await File.ReadAllBytesAsync(output, TestContext.Current.CancellationToken));
            body.Release.TrySetResult();
            await operation.ConfigureAwait(true);

            Assert.Equal(prefix.Concat(new byte[] { 1, 2, 3 }), await File.ReadAllBytesAsync(output, TestContext.Current.CancellationToken));
            Assert.False(File.Exists($"{output}.download"));
            Assert.True(body.IsDisposed);
        }
        finally
        {
            body.Release.TrySetResult();
            await Record.ExceptionAsync(() => operation);
            File.Delete(output);
            File.Delete($"{output}.download");
        }
    }

    [Fact]
    public async Task ALocalPublishFailureDoesNotRepeatTheHttpRequest()
    {
        var calls = 0;
        using var factory = new TestHttpClientFactory((_, _) =>
        {
            calls++;
            return BilibiliTestResponses.CompletedJson();
        });
        var transport = new BilibiliHttpTransport(factory, TimeProvider.System, static (_, _) => Task.CompletedTask);
        var client = new BilibiliApiClient(transport, new EmptyCookieProvider(), new StubBuvidProvider());
        var output = Path.Combine(Path.GetTempPath(), $"downkyi-publish-body-{Guid.NewGuid():N}");
        Directory.CreateDirectory(output);
        try
        {
            var failure = await Record.ExceptionAsync(() => client.DownloadFileAsync(
                new BilibiliHttpRequest("https://example.invalid/body", includeCredentials: false, attempts: 3),
                output, TestContext.Current.CancellationToken));

            Assert.True(failure is IOException or UnauthorizedAccessException);
            Assert.Equal(1, calls);
            Assert.True(Directory.Exists(output));
            Assert.False(File.Exists($"{output}.download"));
        }
        finally
        {
            File.Delete($"{output}.download");
            Directory.Delete(output);
        }
    }

    private static HttpRequestMessage CreateRequest() => new(HttpMethod.Get, "https://example.invalid/body");

    private sealed class BodyDeadlineClock : TimeProvider
    {
        private readonly List<DeadlineTimer> _timers = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(BilibiliServiceCollectionExtensions.RequestTimeout, dueTime);
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            var timer = new DeadlineTimer(callback, state);
            _timers.Add(timer);
            return timer;
        }

        public void Expire()
        {
            foreach (var timer in _timers.ToArray())
            {
                timer.Fire();
            }
        }

        private sealed class DeadlineTimer(TimerCallback callback, object? state) : ITimer
        {
            private bool _disposed;

            public void Fire()
            {
                if (!_disposed)
                {
                    callback(state);
                }
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => !_disposed;
            public void Dispose() => _disposed = true;
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class PendingBodyStream(byte[]? prefix = null, Exception? readFailure = null) : Stream
    {
        private bool _read;
        private bool _prefixRead;

        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsDisposed { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_read)
            {
                return 0;
            }

            if (prefix != null && !_prefixRead)
            {
                prefix.CopyTo(buffer);
                _prefixRead = true;
                return prefix.Length;
            }

            ReadStarted.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (readFailure != null)
            {
                throw readFailure;
            }

            new byte[] { 1, 2, 3 }.CopyTo(buffer);
            _read = true;
            return 3;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class FailingOutputStream(string phase, Exception failure) : MemoryStream
    {
        public bool IsDisposed { get; private set; }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            phase == "write" ? ValueTask.FromException(failure) : base.WriteAsync(buffer, cancellationToken);

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            phase == "flush" ? Task.FromException(failure) : base.FlushAsync(cancellationToken);

        public override async ValueTask DisposeAsync()
        {
            IsDisposed = true;
            await base.DisposeAsync().ConfigureAwait(false);
            if (phase is "dispose" or "source-and-dispose")
            {
                throw failure;
            }
        }
    }
}
