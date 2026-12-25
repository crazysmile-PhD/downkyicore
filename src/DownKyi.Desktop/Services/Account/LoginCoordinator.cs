using System;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Bilibili;
using DownKyi.Application.Diagnostics;
using DownKyi.Application.Lifetime;
using DownKyi.Core.BiliApi.Login;
using DownKyi.Core.BiliApi.Login.Models;
using DownKyi.Core.BiliApi.Users;
using DownKyi.Infrastructure.Bilibili;
using DownKyi.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

namespace DownKyi.Services.Account;

internal interface ILoginCoordinator : IDisposable
{
    Task<LoginUrlOrigin?> RequestLoginUrlAsync(CancellationToken cancellationToken);

    Task<LoginStatusResult?> GetLoginStatusAsync(string qrcodeKey, CancellationToken cancellationToken);

    Task<bool> SaveLoginCookiesAsync(
        LoginStatusResult loginStatus,
        Uri redirectUri,
        CancellationToken cancellationToken);

    Task<bool> CommitLoginCookiesAsync(
        IReadOnlyList<DownKyiCookie> cookies,
        CancellationToken cancellationToken);
}

internal sealed class LoginCoordinator : ILoginCoordinator
{
    private readonly LoginHelper _loginHelper;

    private readonly ILogger<LoginCoordinator> _logger;
    private readonly IBilibiliApiClient _client;
    private readonly IBilibiliLoginSessionFactory _sessionFactory;
    private readonly object _sessionLock = new();
    private readonly AsyncOperationGate _commitGate = new(new SemaphoreSlim(1, 1));
    private IBilibiliLoginSession? _session;
    private int _disposed;

    public LoginCoordinator(
        LoginHelper loginHelper,
        ILogger<LoginCoordinator> logger,
        IBilibiliApiClient client,
        IBilibiliLoginSessionFactory sessionFactory)
    {
        _loginHelper = loginHelper ?? throw new ArgumentNullException(nameof(loginHelper));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _sessionFactory = sessionFactory ?? throw new ArgumentNullException(nameof(sessionFactory));
    }

    public async Task<LoginUrlOrigin?> RequestLoginUrlAsync(
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        var replacement = _sessionFactory.Create();
        var previous = InstallSession(replacement);
        previous?.Dispose();
        var result = await replacement.GetLoginUrlAsync(cancellationToken).ConfigureAwait(false);
        if (result == null)
        {
            _logger.LogWarningMessage("Bilibili login URL could not be created.");
        }

        return result;
    }

    public async Task<LoginStatusResult?> GetLoginStatusAsync(
        string qrcodeKey,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(qrcodeKey);
        var session = GetSession();
        var result = await session.GetLoginStatusAsync(qrcodeKey, cancellationToken)
            .ConfigureAwait(false);
        if (result == null)
        {
            _logger.LogWarningMessage("Bilibili login status could not be read.");
        }

        return result;
    }

    public async Task<bool> SaveLoginCookiesAsync(
        LoginStatusResult loginStatus,
        Uri redirectUri,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(loginStatus);
        ArgumentNullException.ThrowIfNull(redirectUri);
        var callbackCookies = await GetSession()
            .FollowCallbackAsync(redirectUri, cancellationToken)
            .ConfigureAwait(false);
        var cookies = MergeCookies(
            loginStatus.Cookies,
            callbackCookies,
            LoginHelper.ParseCookie(redirectUri));
        return await CommitLoginCookiesAsync(cookies, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> CommitLoginCookiesAsync(
        IReadOnlyList<DownKyiCookie> cookies,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cookies);
        cancellationToken.ThrowIfCancellationRequested();
        if (cookies.Count == 0)
        {
            return false;
        }

        await _commitGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var saved = await _loginHelper.CommitValidatedCookiesAsync(cookies, async token =>
            {
                var navigation = await _client.GetUserInfoForNavigationAsync(token).ConfigureAwait(false);
                return navigation?.IsLogin == true;
            }, cancellationToken).ConfigureAwait(false);
            if (!saved)
            {
                _logger.LogWarningMessage("Bilibili login cookies could not be validated and securely persisted.");
            }
            return saved;
        }
        finally
        {
            _commitGate.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            ReplaceSession(null)?.Dispose();
            _commitGate.Dispose();
        }
    }

    private IBilibiliLoginSession GetSession()
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        lock (_sessionLock)
        {
            return _session ?? throw new InvalidOperationException(
                "A Bilibili login session has not been initialized.");
        }
    }

    private IBilibiliLoginSession? ReplaceSession(IBilibiliLoginSession? replacement)
    {
        lock (_sessionLock)
        {
            var previous = _session;
            _session = replacement;
            return previous;
        }
    }

    private IBilibiliLoginSession? InstallSession(IBilibiliLoginSession replacement)
    {
        lock (_sessionLock)
        {
            if (_disposed != 0)
            {
                replacement.Dispose();
                throw new ObjectDisposedException(nameof(LoginCoordinator));
            }

            var previous = _session;
            _session = replacement;
            return previous;
        }
    }

    private static DownKyiCookie[] MergeCookies(
        IEnumerable<BilibiliLoginCookie> pollCookies,
        IEnumerable<BilibiliLoginCookie> callbackCookies,
        IEnumerable<DownKyiCookie> callbackParameters)
    {
        var cookies = new Dictionary<string, DownKyiCookie>(StringComparer.OrdinalIgnoreCase);
        foreach (var cookie in callbackParameters)
        {
            if (!string.IsNullOrWhiteSpace(cookie.Name) && !string.IsNullOrEmpty(cookie.Value))
            {
                cookies[cookie.Name] = cookie;
            }
        }

        foreach (var cookie in pollCookies.Concat(callbackCookies))
        {
            if (!string.IsNullOrWhiteSpace(cookie.Name) && !string.IsNullOrEmpty(cookie.Value))
            {
                cookies[cookie.Name] = new DownKyiCookie(
                    cookie.Name,
                    cookie.Value,
                    cookie.Domain,
                    isWireValue: true);
            }
        }

        return cookies.Values.ToArray();
    }

}
