using System.Collections.Immutable;
using System.Text;
using System.Web;
using DownKyi.Application.Settings;
using DownKyi.Infrastructure.Storage;

namespace DownKyi.Infrastructure.Bilibili;

public static class LoginHelper
{
    private static readonly string LocalLoginInfo = ApplicationStorage.GetLogin();

    public static bool HasSavedLoginInfo => File.Exists(LocalLoginInfo);

    private static readonly ReaderWriterLockSlim CacheLock = new();
    private static ImmutableArray<DownKyiCookie> _cachedCookies = [];
    private static bool _isCookieCacheInitialized;
    private static string? _cachedCookieString;

    private static DownKyiCookie CloneCookie(DownKyiCookie cookie)
    {
        return new DownKyiCookie(
            cookie.Name,
            cookie.Value,
            cookie.Domain,
            cookie.IsWireValue);
    }

    private static List<DownKyiCookie> CloneCookies(IEnumerable<DownKyiCookie> cookies)
    {
        return cookies.Select(CloneCookie).ToList();
    }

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

    private static bool WriteCookiesToDisk(string file, IReadOnlyList<DownKyiCookie> cookies)
    {
        try
        {
            using Stream stream = File.Create(file);
            System.Text.Json.JsonSerializer.Serialize(stream, cookies);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static List<DownKyiCookie>? ReadCookiesFromStream(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        try
        {
            if (stream.CanSeek)
            {
                stream.Seek(0, SeekOrigin.Begin);
            }

            using var streamReader = new StreamReader(stream, Encoding.UTF8);
            var json = streamReader.ReadToEnd();
            return Newtonsoft.Json.JsonConvert.DeserializeObject<List<DownKyiCookie>>(json);
        }
        catch (IOException)
        {
            return null;
        }
        catch (Newtonsoft.Json.JsonException)
        {
            return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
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

    private static void InvalidateCache()
    {
        CacheLock.EnterWriteLock();
        try
        {
            _cachedCookies = [];
            _isCookieCacheInitialized = false;
            _cachedCookieString = null;
        }
        finally
        {
            CacheLock.ExitWriteLock();
        }
    }

    public static bool SaveLoginInfoCookies(Uri redirectUri)
    {
        var cookies = ParseCookie(redirectUri);

        return SaveLoginInfoCookies(cookies);
    }

    public static bool SaveLoginInfoCookies(IReadOnlyList<DownKyiCookie> cookies)
    {
        var tempFile = LocalLoginInfo + "-" + Guid.NewGuid().ToString("N");

        var isSucceed = WriteCookiesToDisk(tempFile, cookies);
        if (isSucceed)
        {
            try
            {
                File.Move(tempFile, LocalLoginInfo, overwrite: true);
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
            finally
            {
                TryDeleteTemporaryFile(tempFile);
            }

            InvalidateCache();
        }
        else
        {
            TryDeleteTemporaryFile(tempFile);
        }

        return isSucceed;
    }

    public static IReadOnlyList<DownKyiCookie> GetLoginInfoCookies()
    {
        CacheLock.EnterReadLock();
        try
        {
            if (_isCookieCacheInitialized)
            {
                return CloneCookies(_cachedCookies);
            }
        }
        finally
        {
            CacheLock.ExitReadLock();
        }

        CacheLock.EnterWriteLock();
        try
        {
            if (_isCookieCacheInitialized)
            {
                return CloneCookies(_cachedCookies);
            }

            if (!File.Exists(LocalLoginInfo))
            {
                _cachedCookies = [];
                _cachedCookieString = string.Empty;
                _isCookieCacheInitialized = true;
                return [];
            }

            List<DownKyiCookie>? cookies;
            try
            {
                using var stream = new FileStream(LocalLoginInfo, FileMode.Open, FileAccess.Read, FileShare.Read);
                cookies = ReadCookiesFromStream(stream)?
                    .Where(cookie => !string.IsNullOrWhiteSpace(cookie.Name))
                    .Select(cookie => new DownKyiCookie(
                        cookie.Name.Trim(),
                        cookie.IsWireValue
                            ? cookie.Value
                            : HttpUtility.UrlEncode(cookie.Value),
                        cookie.Domain,
                        isWireValue: true))
                    .ToList();
            }
            catch (IOException)
            {
                return new List<DownKyiCookie>();
            }
            catch (UnauthorizedAccessException)
            {
                return new List<DownKyiCookie>();
            }

            _cachedCookies = (cookies ?? [])
                .Select(CloneCookie)
                .ToImmutableArray();
            _isCookieCacheInitialized = true;
            _cachedCookieString = BuildCookieHeader(_cachedCookies);

            return CloneCookies(_cachedCookies);
        }
        finally
        {
            CacheLock.ExitWriteLock();
        }
    }

    public static string GetLoginInfoCookiesString()
    {
        CacheLock.EnterReadLock();
        try
        {
            if (_cachedCookieString != null)
            {
                return _cachedCookieString;
            }
        }
        finally
        {
            CacheLock.ExitReadLock();
        }

        GetLoginInfoCookies();

        CacheLock.EnterReadLock();
        try
        {
            return _cachedCookieString ?? "";
        }
        finally
        {
            CacheLock.ExitReadLock();
        }
    }

    public static bool DeleteLoginInfoCookies()
    {
        try
        {
            File.Delete(LocalLoginInfo);
            InvalidateCache();
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool Logout(ISettingsStore settingsStore)
    {
        return Logout(settingsStore, LocalLoginInfo);
    }

    internal static bool Logout(ISettingsStore settingsStore, string loginInfoPath)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentException.ThrowIfNullOrWhiteSpace(loginInfoPath);
        if (!File.Exists(loginInfoPath)) return false;

        try
        {
            File.Delete(loginInfoPath);

            InvalidateCache();

            settingsStore.Update(settings => settings with
            {
                User = new UserApplicationSettings(
                    Mid: -1,
                    Name: string.Empty,
                    IsLogin: false,
                    IsVip: false,
                    ImgKey: string.Empty,
                    SubKey: string.Empty)
            });
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryDeleteTemporaryFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            return;
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }
    }
}
