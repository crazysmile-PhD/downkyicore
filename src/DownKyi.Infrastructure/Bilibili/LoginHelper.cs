using System.Collections.Immutable;
using System.Web;
using DownKyi.Application.Settings;
using DownKyi.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

namespace DownKyi.Infrastructure.Bilibili;

public sealed class LoginHelper : IDisposable
{
    private readonly Lock _gate = new();
    private readonly LoginCredentialPersistence _persistence;
    private readonly ILoginCredentialStore _store;
    private ImmutableArray<DownKyiCookie> _cachedCookies = [];
    private bool _initialized;
    private string _cachedCookieString = string.Empty;
    private LoginPersistenceStatus _status;

    public LoginHelper(ILogger<LoginHelper> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        var path = ApplicationStorage.GetLogin();
        _store = new PlatformLoginCredentialStore(Path.GetDirectoryName(path)!);
        _persistence = new LoginCredentialPersistence(path, ApplicationDataPaths.LegacyLoginPaths, _store, logger);
    }

    internal LoginHelper(string loginPath, ILoginCredentialStore store, ILogger<LoginHelper> logger,
        IReadOnlyList<string>? legacyPaths = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(logger);
        _store = store;
        _persistence = new LoginCredentialPersistence(loginPath, legacyPaths ?? [], store, logger);
    }

    public bool HasSavedLoginInfo => GetLoginInfoCookies().Count > 0;

    public LoginPersistenceStatus PersistenceStatus
    {
        get
        {
            lock (_gate)
            {
                EnsureInitialized();
                return _status;
            }
        }
    }

    public string? GetLegacyLoginSource()
    {
        lock (_gate) return _persistence.GetLegacyLoginSource();
    }

    public Task InitializeAsync(CancellationToken cancellationToken) => Task.Run(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        GetLoginInfoCookies();
        cancellationToken.ThrowIfCancellationRequested();
    }, cancellationToken);

    public static IReadOnlyList<DownKyiCookie> ParseCookie(Uri? redirectUri)
    {
        if (redirectUri is null) return [];

        var query = HttpUtility.ParseQueryString(redirectUri.Query);
        return (from item in query.AllKeys.OfType<string>()
                let value = query[item]
                where item is not ("Expires" or "gourl")
                select new DownKyiCookie(item, value, ".bilibili.com"))
            .ToList();
    }

    public static string BuildCookieHeader(IEnumerable<DownKyiCookie> cookies)
    {
        ArgumentNullException.ThrowIfNull(cookies);

        var order = new List<string>();
        var deduplicated = new Dictionary<string, DownKyiCookie>(StringComparer.OrdinalIgnoreCase);

        foreach (var cookie in cookies)
        {
            if (string.IsNullOrWhiteSpace(cookie.Name))
            {
                continue;
            }

            var name = cookie.Name.Trim();
            if (!deduplicated.ContainsKey(name))
            {
                order.Add(name);
            }

            deduplicated[name] = new DownKyiCookie(
                name,
                cookie.Value,
                cookie.Domain,
                cookie.IsWireValue);
        }

        return string.Join("; ", order.Select(name =>
        {
            var cookie = deduplicated[name];
            var value = cookie.IsWireValue
                ? cookie.Value
                : HttpUtility.UrlEncode(cookie.Value);
            return $"{cookie.Name}={value}";
        }));
    }

    public bool SaveLoginInfoCookies(Uri redirectUri) => SaveLoginInfoCookies(ParseCookie(redirectUri));

    public bool SaveLoginInfoCookies(IReadOnlyList<DownKyiCookie> cookies, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cookies);
        lock (_gate)
        {
            if (!_persistence.Save(cookies, cancellationToken)) return false;
            SetCache(cookies, LoginPersistenceStatus.Available);
            return true;
        }
    }

    public async Task<bool> CommitValidatedCookiesAsync(
        IReadOnlyList<DownKyiCookie> cookies,
        Func<CancellationToken, Task<bool>> validateAsync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cookies);
        ArgumentNullException.ThrowIfNull(validateAsync);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        ImmutableArray<DownKyiCookie> previous;
        ImmutableArray<DownKyiCookie> candidate;
        LoginPersistenceStatus previousStatus;
        lock (_gate)
        {
            previous = _cachedCookies;
            previousStatus = _status;
            SetCache(cookies, LoginPersistenceStatus.Available);
            candidate = _cachedCookies;
        }
        var committed = false;
        try
        {
            if (!await validateAsync(cancellationToken).ConfigureAwait(false)) return false;
            cancellationToken.ThrowIfCancellationRequested();
            committed = await Task.Run(() => SaveLoginInfoCookies(candidate, cancellationToken), cancellationToken).ConfigureAwait(false);
            return committed;
        }
        finally
        {
            if (!committed)
            {
                lock (_gate) SetCache(previous, previousStatus);
            }
        }
    }

    public IReadOnlyList<DownKyiCookie> GetLoginInfoCookies()
    {
        lock (_gate)
        {
            EnsureInitialized();
            return _cachedCookies.Select(CloneCookie).ToList();
        }
    }

    public string GetLoginInfoCookiesString()
    {
        lock (_gate)
        {
            EnsureInitialized();
            return _cachedCookieString;
        }
    }

    public bool DeleteLoginInfoCookies()
    {
        lock (_gate)
        {
            if (!_persistence.Delete()) return false;
            SetCache([], LoginPersistenceStatus.Missing);
            return true;
        }
    }

    public Task<bool> LogoutAsync(ISettingsStore settingsStore, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);
        return Task.Run(() => Logout(settingsStore), cancellationToken);
    }

    public bool Logout(ISettingsStore settingsStore)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);
        if (!DeleteLoginInfoCookies()) return false;
        settingsStore.Update(settings => settings with
        {
            User = new UserApplicationSettings(-1, string.Empty, false, false, string.Empty, string.Empty)
        });
        return true;
    }

    private void EnsureInitialized()
    {
        if (_initialized) return;
        var result = _persistence.Read();
        SetCache(result.Cookies, result.Status);
    }

    private void SetCache(IEnumerable<DownKyiCookie> cookies, LoginPersistenceStatus status)
    {
        _cachedCookies = cookies.Where(cookie => !string.IsNullOrWhiteSpace(cookie.Name))
            .Select(cookie => new DownKyiCookie(cookie.Name.Trim(),
                cookie.IsWireValue ? cookie.Value : HttpUtility.UrlEncode(cookie.Value),
                cookie.Domain, isWireValue: true))
            .ToImmutableArray();
        _cachedCookieString = BuildCookieHeader(_cachedCookies);
        _status = status;
        _initialized = true;
    }

    private static DownKyiCookie CloneCookie(DownKyiCookie cookie) =>
        new(cookie.Name, cookie.Value, cookie.Domain, cookie.IsWireValue);

    public void Dispose()
    {
        if (_store is IDisposable disposable) disposable.Dispose();
    }
}
