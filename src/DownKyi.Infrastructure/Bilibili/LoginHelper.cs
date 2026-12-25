using System.Collections.Immutable;
using System.Web;
using DownKyi.Application.Settings;
using DownKyi.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

namespace DownKyi.Infrastructure.Bilibili;

public sealed class LoginHelper : IDisposable
{
    private readonly Lock _gate = new();
    private readonly AsyncLocal<LoginValidation?> _validation = new();
    private readonly LoginCredentialPersistence _persistence;
    private long _loginRevision;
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

    public bool SaveLoginInfoCookies(IReadOnlyList<DownKyiCookie> cookies, CancellationToken cancellationToken = default) =>
        SaveLoginInfoCookies(cookies, expectedRevision: null, cancellationToken);

    private bool SaveLoginInfoCookies(IReadOnlyList<DownKyiCookie> cookies, long? expectedRevision,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cookies);
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (expectedRevision.HasValue && expectedRevision.Value != _loginRevision) return false;
            if (!_persistence.Save(cookies, cancellationToken)) return false;
            SetCache(cookies, LoginPersistenceStatus.Available);
            _loginRevision++;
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
        cancellationToken.ThrowIfCancellationRequested();
        long revision;
        lock (_gate) revision = _loginRevision;
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var candidate = NormalizeCookies(cookies);
        var preceding = _validation.Value;
        var validation = new LoginValidation(BuildCookieHeader(candidate));
        _validation.Value = validation;
        try
        {
            if (!await validateAsync(cancellationToken).ConfigureAwait(false)) return false;
        }
        finally
        {
            validation.Header = null;
            _validation.Value = preceding;
        }

        return await Task.Run(() => SaveLoginInfoCookies(candidate, revision, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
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
        if (_validation.Value?.Header is { } header) return header;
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
            _loginRevision++;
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
        _cachedCookies = NormalizeCookies(cookies);
        _cachedCookieString = BuildCookieHeader(_cachedCookies);
        _status = status;
        _initialized = true;
    }

    private sealed class LoginValidation(string header)
    {
        public volatile string? Header = header;
    }

    private static ImmutableArray<DownKyiCookie> NormalizeCookies(IEnumerable<DownKyiCookie> cookies) =>
        cookies.Where(cookie => !string.IsNullOrWhiteSpace(cookie.Name))
            .Select(cookie => new DownKyiCookie(cookie.Name.Trim(),
                cookie.IsWireValue ? cookie.Value : HttpUtility.UrlEncode(cookie.Value),
                cookie.Domain, isWireValue: true))
            .ToImmutableArray();

    private static DownKyiCookie CloneCookie(DownKyiCookie cookie) =>
        new(cookie.Name, cookie.Value, cookie.Domain, cookie.IsWireValue);

    public void Dispose()
    {
        if (_store is IDisposable disposable) disposable.Dispose();
    }
}
