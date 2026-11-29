using DownKyi.Application.Bilibili;

namespace DownKyi.Core.Tests;

internal sealed class StubBilibiliApiClient : IBilibiliApiClient
{
    private readonly Func<BilibiliHttpRequest, CancellationToken, Task<string>> _getStringAsync;
    private readonly Func<BilibiliHttpRequest, CancellationToken, Task<byte[]>> _getBytesAsync;

    public StubBilibiliApiClient(
        Func<BilibiliHttpRequest, CancellationToken, Task<string>> getStringAsync)
        : this(
            getStringAsync,
            static (_, _) => Task.FromException<byte[]>(
                new NotSupportedException("This test client does not provide binary responses.")))
    {
    }

    public StubBilibiliApiClient(
        Func<BilibiliHttpRequest, CancellationToken, Task<string>> getStringAsync,
        Func<BilibiliHttpRequest, CancellationToken, Task<byte[]>> getBytesAsync)
    {
        _getStringAsync = getStringAsync
                          ?? throw new ArgumentNullException(nameof(getStringAsync));
        _getBytesAsync = getBytesAsync
                         ?? throw new ArgumentNullException(nameof(getBytesAsync));
    }

    public Task<string> GetStringAsync(
        BilibiliHttpRequest request,
        CancellationToken cancellationToken)
    {
        return _getStringAsync(request, cancellationToken);
    }

    public Task<byte[]> GetBytesAsync(
        BilibiliHttpRequest request,
        CancellationToken cancellationToken)
    {
        return _getBytesAsync(request, cancellationToken);
    }

    public async Task DownloadFileAsync(
        BilibiliHttpRequest request,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        var input = await GetBytesAsync(request, cancellationToken).ConfigureAwait(false);
        await File.WriteAllBytesAsync(destinationPath, input, cancellationToken).ConfigureAwait(false);
    }
}
