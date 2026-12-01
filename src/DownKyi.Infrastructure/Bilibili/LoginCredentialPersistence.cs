using System.Security.Cryptography;
using System.Text.Json;
using DownKyi.Application.Diagnostics;
using DownKyi.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

namespace DownKyi.Infrastructure.Bilibili;

public enum LoginPersistenceStatus
{
    Missing,
    Available,
    ReauthenticationRequired,
    Unavailable,
    InvalidData
}

internal sealed record LoginCredentialReadResult(
    LoginPersistenceStatus Status,
    IReadOnlyList<DownKyiCookie> Cookies);

internal sealed record LoginCredentialState(
    int Version,
    Guid ProfileId,
    Guid? ActiveCredentialId,
    Guid[] PendingDeleteIds,
    bool AllowLegacyImport);

internal sealed class LoginCredentialPersistence(
    string loginPath,
    IReadOnlyList<string> legacyPaths,
    ILoginCredentialStore store,
    ILogger logger)
{
    private const int CurrentVersion = 1;
    private static readonly JsonSerializerOptions CookieOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly string _statePath = loginPath + ".secure";

    internal LoginCredentialReadResult Read()
    {
        try
        {
            using var gate = AcquireGate();
            var state = ReadState();
            Cleanup(state);
            if (state.ActiveCredentialId is { } activeCredentialId)
            {
                var data = store.Read(state.ProfileId, activeCredentialId);
                try
                {
                    if (data.Length == 0) return new(LoginPersistenceStatus.ReauthenticationRequired, []);
                    return new(LoginPersistenceStatus.Available, DeserializeCookies(data));
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(data);
                }
            }

            if (!state.AllowLegacyImport)
            {
                return new(LoginPersistenceStatus.Missing, []);
            }

            var source = FindLegacySource();
            if (source == null) return new(LoginPersistenceStatus.Missing, []);
            var legacy = File.ReadAllBytes(source);
            try
            {
                var cookies = DeserializeCookies(legacy);
                SaveCore(state, cookies);
                return new(LoginPersistenceStatus.Available, cookies);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(legacy);
            }
        }
        catch (JsonException)
        {
            logger.LogWarningMessage("Saved login data has an unsupported or invalid format; other application data is preserved.");
            return new(LoginPersistenceStatus.InvalidData, []);
        }
        catch (CryptographicException)
        {
            logger.LogWarningMessage("Saved login credentials cannot be decrypted for this user; sign in again. Other application data is preserved.");
            return new(LoginPersistenceStatus.ReauthenticationRequired, []);
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            logger.LogWarningMessage("Secure login storage is unavailable; saved data is preserved for retry.");
            return new(LoginPersistenceStatus.Unavailable, []);
        }
    }

    internal bool Save(IReadOnlyList<DownKyiCookie> cookies, CancellationToken cancellationToken)
    {
        try
        {
            using var gate = AcquireGate();
            SaveCore(ReadState(), cookies, cancellationToken);
            return true;
        }
        catch (Exception exception) when (IsStorageFailure(exception) || exception is JsonException)
        {
            logger.LogWarningMessage("Login credentials could not be saved securely; plaintext fallback is disabled.");
            return false;
        }
    }

    internal bool Delete()
    {
        try
        {
            using var gate = AcquireGate();
            var state = ReadState();
            state = state with
            {
                PendingDeleteIds = state.ActiveCredentialId is { } activeCredentialId
                    ? state.PendingDeleteIds.Append(activeCredentialId).Distinct().ToArray()
                    : state.PendingDeleteIds,
                ActiveCredentialId = null,
                AllowLegacyImport = false
            };
            WriteState(state);
            Cleanup(state);
            return true;
        }
        catch (Exception exception) when (IsStorageFailure(exception) || exception is JsonException)
        {
            logger.LogWarningMessage("Saved login credentials could not be completely removed; cleanup will be retried.");
            return false;
        }
    }

    private void SaveCore(LoginCredentialState state, IReadOnlyList<DownKyiCookie> cookies, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var credentialId = Guid.NewGuid();
        var data = JsonSerializer.SerializeToUtf8Bytes(cookies);
        try
        {
            WriteState(state with { PendingDeleteIds = [.. state.PendingDeleteIds, credentialId] });
            store.Write(state.ProfileId, credentialId, data);
            var verified = store.Read(state.ProfileId, credentialId);
            try
            {
                if (!data.AsSpan().SequenceEqual(verified))
                    throw new IOException("Secure login storage failed read-back verification.");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(verified);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var committed = state with
            {
                ActiveCredentialId = credentialId,
                PendingDeleteIds = state.ActiveCredentialId is { } previousId
                    ? [.. state.PendingDeleteIds, previousId]
                    : state.PendingDeleteIds,
                AllowLegacyImport = false
            };
            WriteState(committed);
            Cleanup(committed);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
        }
    }

    private bool Cleanup(LoginCredentialState state)
    {
        var remaining = new List<Guid>();
        foreach (var credentialId in state.PendingDeleteIds)
        {
            try
            {
                store.Delete(state.ProfileId, credentialId);
            }
            catch (Exception exception) when (IsStorageFailure(exception))
            {
                remaining.Add(credentialId);
            }
        }

        try
        {
            if (remaining.Count != state.PendingDeleteIds.Length)
            {
                WriteState(state with { PendingDeleteIds = remaining.ToArray() });
            }
            if (!state.AllowLegacyImport)
            {
                foreach (var path in new[] { loginPath }.Concat(legacyPaths))
                {
                    File.Delete(path);
                    var directory = Path.GetDirectoryName(path)!;
                    if (!Directory.Exists(directory)) continue;
                    foreach (var temporary in Directory.EnumerateFiles(directory, Path.GetFileName(path) + "-*"))
                    {
                        if (ApplicationDataPaths.IsLegacyLoginFile(temporary)) File.Delete(temporary);
                    }
                }
            }
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            logger.LogWarningMessage("Secure login state is committed; removal of legacy plaintext will be retried.");
            return false;
        }

        if (remaining.Count == 0) return true;
        logger.LogWarningMessage("Secure login state is committed; removal of retired credentials will be retried.");
        return false;
    }

    internal string? GetLegacyLoginSource() => ReadState().AllowLegacyImport ? FindLegacySource() : null;

    private string? FindLegacySource() => new[] { loginPath }.Concat(legacyPaths).FirstOrDefault(File.Exists);

    private LoginCredentialState ReadState()
    {
        if (!File.Exists(_statePath)) return new(CurrentVersion, Guid.NewGuid(), null, [], true);
        using var stream = File.OpenRead(_statePath);
        var state = JsonSerializer.Deserialize<LoginCredentialState>(stream);
        if (state == null || state.Version != CurrentVersion || state.ProfileId == Guid.Empty
            || state.ActiveCredentialId == Guid.Empty || state.PendingDeleteIds == null
            || state.PendingDeleteIds.Any(id => id == Guid.Empty)
            || state.PendingDeleteIds.Distinct().Count() != state.PendingDeleteIds.Length
            || state.ActiveCredentialId is { } active && state.PendingDeleteIds.Contains(active))
        {
            throw new JsonException("Unsupported login storage metadata.");
        }

        return state;
    }

    private void WriteState(LoginCredentialState state)
    {
        var temporary = _statePath + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, state);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, _statePath, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private FileStream AcquireGate()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(loginPath)!);
        return new FileStream(_statePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private static List<DownKyiCookie> DeserializeCookies(byte[] data)
    {
        var cookies = JsonSerializer.Deserialize<List<DownKyiCookie>>(data, CookieOptions);
        if (cookies == null || cookies.Any(cookie => cookie == null))
            throw new JsonException("Missing login cookie collection.");
        return cookies;
    }

    private static bool IsStorageFailure(Exception exception) => exception is
        IOException or UnauthorizedAccessException or CryptographicException or InvalidOperationException
        or DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException or FormatException
        // MSAL exposes its native failure as an internal exception type.
        || exception.GetType().FullName == "Microsoft.Identity.Extensions.InteropException";

}
