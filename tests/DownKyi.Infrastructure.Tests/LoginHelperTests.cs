using System.Security.Cryptography;
using System.Text.Json;
using DownKyi.Infrastructure.Bilibili;
using DownKyi.Infrastructure.Settings;
using DownKyi.Infrastructure.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Infrastructure.Tests;

public sealed class LoginHelperTests : IDisposable
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LogoutSupersedesAnInFlightValidationEvenWhenItSucceeds(bool accepted)
    {
        var token = TestContext.Current.CancellationToken;
        using var login = Open();
        Assert.True(login.SaveLoginInfoCookies(Fixture, token));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var validation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempt = login.CommitValidatedCookiesAsync([new("SESSDATA", "candidate")], async ct =>
        {
            started.SetResult();
            return await validation.Task.WaitAsync(ct).ConfigureAwait(true);
        }, token);
        await started.Task.WaitAsync(token).ConfigureAwait(true);
        try
        {
            Assert.True(login.DeleteLoginInfoCookies());
        }
        finally
        {
            validation.TrySetResult(accepted);
        }

        Assert.False(await attempt.ConfigureAwait(true));
        Assert.Equal(LoginPersistenceStatus.Missing, login.PersistenceStatus);
        Assert.False(login.HasSavedLoginInfo);
        using var reopened = Open();
        Assert.False(reopened.HasSavedLoginInfo);
    }

    [Fact]
    public async Task RejectedValidationDoesNotLeaveACandidateInDeferredCallbacks()
    {
        var token = TestContext.Current.CancellationToken;
        using var login = Open();
        Assert.True(login.SaveLoginInfoCookies(Fixture, token));
        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string>? deferred = null;
        var result = await login.CommitValidatedCookiesAsync([new("SESSDATA", "candidate")], ct =>
        {
            deferred = Task.Run(async () =>
            {
                await next.Task.WaitAsync(ct).ConfigureAwait(false);
                return login.GetLoginInfoCookiesString();
            }, ct);
            return Task.FromResult(false);
        }, token);
        next.SetResult();

        Assert.False(result);
        Assert.NotNull(deferred);
        Assert.Equal("SESSDATA=fixture%2Fvalue", await deferred.WaitAsync(token));
    }

    [Fact]
    public async Task OnlyValidationSeesTheCandidateBeforeItIsCommitted()
    {
        var token = TestContext.Current.CancellationToken;
        using var login = Open();
        Assert.True(login.SaveLoginInfoCookies(Fixture, token));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempt = login.CommitValidatedCookiesAsync([new("SESSDATA", "candidate")], async ct =>
        {
            started.SetResult();
            await release.Task.WaitAsync(ct).ConfigureAwait(true);
            Assert.Equal("SESSDATA=candidate", login.GetLoginInfoCookiesString());
            return true;
        }, token);
        await started.Task.WaitAsync(token).ConfigureAwait(true);
        var concurrentHeader = login.GetLoginInfoCookiesString();
        var concurrentCookies = login.GetLoginInfoCookies();
        release.SetResult();
        Assert.True(await attempt.ConfigureAwait(true));
        Assert.Equal("SESSDATA=fixture%2Fvalue", concurrentHeader);
        Assert.Equal("fixture%2Fvalue", Assert.Single(concurrentCookies).Value);
        Assert.Equal("SESSDATA=candidate", login.GetLoginInfoCookiesString());
    }

    private readonly string _directory = Path.Combine(ApplicationStorage.GetRoot(), "credentials", Guid.NewGuid().ToString("N"));
    private readonly MemoryCredentialStore _vault = new();
    private string LoginPath => Path.Combine(_directory, "Config", "Login");
    private static readonly DownKyiCookie[] Fixture = [new("SESSDATA", "fixture%2Fvalue", ".bilibili.com", true)];

    private LoginHelper Open(IReadOnlyList<string>? legacyPaths = null) =>
        new(LoginPath, _vault, NullLogger<LoginHelper>.Instance, legacyPaths);

    [Fact]
    public void PersistedWireCookieValueSurvivesProcessReloadWithoutAdditionalEncoding()
    {
        using (var login = Open()) Assert.True(login.SaveLoginInfoCookies(Fixture, TestContext.Current.CancellationToken));
        using var reopened = Open();
        var cookie = Assert.Single(reopened.GetLoginInfoCookies());
        Assert.Equal("fixture%2Fvalue", cookie.Value);
        Assert.True(cookie.IsWireValue);
        Assert.Equal("SESSDATA=fixture%2Fvalue", new BilibiliCookieProvider(reopened).GetCookieHeader());
        Assert.False(File.Exists(LoginPath));
        AssertNoPlaintext();
    }

    [Fact]
    public void LegacyDecodedCookieMigratesWithoutChangingItsWireEncoding()
    {
        WriteLegacy(LoginPath, [new("SESSDATA", "fixture/value", ".bilibili.com")]);
        using (var login = Open()) Assert.Equal("SESSDATA=fixture%2fvalue", login.GetLoginInfoCookiesString());
        Assert.False(File.Exists(LoginPath));
        using var reopened = Open();
        Assert.Equal("SESSDATA=fixture%2fvalue", reopened.GetLoginInfoCookiesString());
    }

    [Fact]
    public void MigrationRemovesOwnedLegacyCopiesAndTemporaryCookiesAfterVerification()
    {
        var legacyPath = Path.Combine(_directory, "OldVersion", "Config", "Login");
        WriteLegacy(legacyPath, Fixture);
        var temporary = legacyPath + "-" + Guid.NewGuid().ToString("N");
        File.Copy(legacyPath, temporary);
        using var login = Open([legacyPath]);
        Assert.Equal("SESSDATA=fixture%2Fvalue", login.GetLoginInfoCookiesString());
        Assert.False(File.Exists(legacyPath));
        Assert.False(File.Exists(temporary));
        Assert.True(File.Exists(LoginPath + ".secure"));
    }

    [Fact]
    public void FailedMigrationPreservesTheSourceAndRetriesOnNextLaunch()
    {
        WriteLegacy(LoginPath, Fixture);
        _vault.WriteFailure = true;
        using (var login = Open())
        {
            Assert.Empty(login.GetLoginInfoCookies());
            Assert.Equal(LoginPersistenceStatus.Unavailable, login.PersistenceStatus);
        }
        Assert.True(File.Exists(LoginPath));
        _vault.WriteFailure = false;
        using var reopened = Open();
        Assert.Equal("SESSDATA=fixture%2Fvalue", reopened.GetLoginInfoCookiesString());
        Assert.False(File.Exists(LoginPath));
    }

    [Fact]
    public void UnverifiedWriteDoesNotReplaceThePreviousCredential()
    {
        using (var login = Open())
        {
            Assert.True(login.SaveLoginInfoCookies(Fixture, TestContext.Current.CancellationToken));
            _vault.CorruptWrite = true;
            Assert.False(login.SaveLoginInfoCookies([new("SESSDATA", "replacement", ".bilibili.com", true)], TestContext.Current.CancellationToken));
            Assert.Equal("SESSDATA=fixture%2Fvalue", login.GetLoginInfoCookiesString());
        }
        _vault.CorruptWrite = false;
        using var reopened = Open();
        Assert.Equal("SESSDATA=fixture%2Fvalue", reopened.GetLoginInfoCookiesString());
        Assert.Single(_vault.Data);
    }

    [Fact]
    public void InterruptedCommitKeepsThePreviousCredentialAndCleansTheUncommittedWrite()
    {
        using (var login = Open()) Assert.True(login.SaveLoginInfoCookies(Fixture, TestContext.Current.CancellationToken));
        var path = LoginPath + ".secure";
        var state = JsonSerializer.Deserialize<LoginCredentialState>(File.ReadAllBytes(path))!;
        var next = Guid.NewGuid();
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(state with { PendingDeleteIds = [next] }));
        _vault.Write(state.ProfileId, next, JsonSerializer.SerializeToUtf8Bytes(new[] { new DownKyiCookie("SESSDATA", "uncommitted") }));
        using var reopened = Open();
        Assert.Equal("SESSDATA=fixture%2Fvalue", reopened.GetLoginInfoCookiesString());
        Assert.Single(_vault.Data);
    }

    [Fact]
    public void CommittedMigrationRetriesPlaintextCleanupWithoutReimportingIt()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Exercises Windows file sharing during legacy cleanup.");
        WriteLegacy(LoginPath, Fixture);
        using (var held = File.Open(LoginPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var login = Open()) Assert.Equal("SESSDATA=fixture%2Fvalue", login.GetLoginInfoCookiesString());
        using var reopened = Open();
        Assert.Equal("SESSDATA=fixture%2Fvalue", reopened.GetLoginInfoCookiesString());
        Assert.False(File.Exists(LoginPath));
    }

    [Fact]
    public async Task LogoutPreventsRestoringStaleCookiesAndOnlyClearsAccountSettings()
    {
        using var login = Open();
        Assert.True(login.SaveLoginInfoCookies(Fixture, TestContext.Current.CancellationToken));
        using var settings = new SettingsStore(Path.Combine(_directory, "Settings"));
        var basic = settings.Current.Basic;
        settings.Update(current => current with { User = current.User with { Mid = 42, Name = "test-user", IsLogin = true } });
        Assert.True(login.Logout(settings));
        await settings.FlushAsync(TestContext.Current.CancellationToken);
        Assert.False(settings.Current.User.IsLogin);
        Assert.Equal(basic, settings.Current.Basic);
        WriteLegacy(LoginPath, Fixture);
        using var reopened = Open();
        Assert.Empty(reopened.GetLoginInfoCookies());
        Assert.False(reopened.HasSavedLoginInfo);
        Assert.False(File.Exists(LoginPath));
        Assert.Empty(_vault.Data);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CopiedProfileWithUnavailableCredentialsPreservesSettingsHistoryAndResumeFiles(bool wrongUser)
    {
        using (var login = Open()) Assert.True(login.SaveLoginInfoCookies(Fixture, TestContext.Current.CancellationToken));
        var files = new[] { "Config/Settings", "Storage/Data.db", "Storage/Download.db", "Media/video.mp4.part", "Media/video.resume" };
        foreach (var relative in files)
        {
            var path = Path.Combine(_directory, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, relative);
        }
        var copied = _directory + "-copied";
        foreach (var path in Directory.EnumerateFiles(_directory, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(copied, Path.GetRelativePath(_directory, path));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(path, target);
        }
        using var otherVault = new MemoryCredentialStore { WrongUser = wrongUser };
        using var moved = new LoginHelper(Path.Combine(copied, "Config", "Login"), otherVault, NullLogger<LoginHelper>.Instance);
        Assert.Empty(moved.GetLoginInfoCookies());
        Assert.Equal(LoginPersistenceStatus.ReauthenticationRequired, moved.PersistenceStatus);
        Assert.True(moved.SaveLoginInfoCookies([new("SESSDATA", "new-session", ".bilibili.com", true)], TestContext.Current.CancellationToken));
        foreach (var relative in files) Assert.Equal(relative, File.ReadAllText(Path.Combine(copied, relative)));
    }

    [Fact]
    public void CopiedProfileCannotAuthenticateAsAnotherSessionAfterSubsequentLogins()
    {
        using var login = Open();
        Assert.True(login.SaveLoginInfoCookies(Fixture, TestContext.Current.CancellationToken));
        var config = _directory + "-stale/Config";
        Directory.CreateDirectory(config);
        File.Copy(LoginPath + ".secure", Path.Combine(config, "Login.secure"));
        Assert.True(login.SaveLoginInfoCookies([new("SESSDATA", "second-session")], TestContext.Current.CancellationToken));
        Assert.True(login.SaveLoginInfoCookies([new("SESSDATA", "third-session")], TestContext.Current.CancellationToken));
        using var copied = new LoginHelper(Path.Combine(config, "Login"), _vault, NullLogger<LoginHelper>.Instance);
        Assert.Empty(copied.GetLoginInfoCookies());
        Assert.Equal(LoginPersistenceStatus.ReauthenticationRequired, copied.PersistenceStatus);
    }

    [Fact]
    public void MovingTheProfileDirectoryWithinTheSameSystemRetainsVaultIdentity()
    {
        using (var login = Open()) Assert.True(login.SaveLoginInfoCookies(Fixture, TestContext.Current.CancellationToken));
        var copied = _directory + "-moved";
        Directory.Move(_directory, copied);
        using var moved = new LoginHelper(Path.Combine(copied, "Config", "Login"), _vault, NullLogger<LoginHelper>.Instance);
        Assert.Equal("SESSDATA=fixture%2Fvalue", moved.GetLoginInfoCookiesString());
    }

    [Fact]
    public void SecureStorageFailureNeverCreatesPlaintextCookieFiles()
    {
        _vault.WriteFailure = true;
        using var login = Open();
        Assert.False(login.SaveLoginInfoCookies(Fixture, TestContext.Current.CancellationToken));
        AssertNoPlaintext();
    }

    [Fact]
    public void CancellationBeforeCommitPreservesThePreviousDurableCredential()
    {
        using (var login = Open())
        {
            Assert.True(login.SaveLoginInfoCookies(Fixture, TestContext.Current.CancellationToken));
            using var cancellation = new CancellationTokenSource();
            _vault.AfterWrite = cancellation.Cancel;
            Assert.ThrowsAny<OperationCanceledException>(() => login.SaveLoginInfoCookies(
                [new("SESSDATA", "canceled-candidate")], cancellation.Token));
            Assert.Equal("SESSDATA=fixture%2Fvalue", login.GetLoginInfoCookiesString());
        }
        _vault.AfterWrite = null;
        using var reopened = Open();
        Assert.Equal("SESSDATA=fixture%2Fvalue", reopened.GetLoginInfoCookiesString());
        Assert.Single(_vault.Data);
    }

    [Fact]
    public async Task FailedValidationPreservesCredentialsThatAreTemporarilyUnreadable()
    {
        using (var login = Open()) Assert.True(login.SaveLoginInfoCookies(Fixture, TestContext.Current.CancellationToken));
        _vault.WrongUser = true;
        using (var login = Open())
        {
            Assert.False(await login.CommitValidatedCookiesAsync([new("SESSDATA", "invalid-session")],
                _ => Task.FromResult(false), TestContext.Current.CancellationToken));
            Assert.Equal(LoginPersistenceStatus.ReauthenticationRequired, login.PersistenceStatus);
        }
        _vault.WrongUser = false;
        using var reopened = Open();
        Assert.Equal("SESSDATA=fixture%2Fvalue", reopened.GetLoginInfoCookiesString());
        Assert.Single(_vault.Data);
    }

    [Fact]
    public void InvalidMetadataDoesNotFallBackToLegacyPlaintext()
    {
        WriteLegacy(LoginPath, Fixture);
        File.WriteAllText(LoginPath + ".secure", "{\"Version\":999}");
        using var login = Open();
        Assert.Empty(login.GetLoginInfoCookies());
        Assert.Equal(LoginPersistenceStatus.InvalidData, login.PersistenceStatus);
        Assert.True(File.Exists(LoginPath));
    }

    [Fact]
    public void NativeWindowsStoreEncryptsFilesAndSurvivesReopenAndDirectoryMove()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires the Windows DPAPI provider.");
        VerifyNativeVault();
    }

    [Fact]
    public void NativeMacOrLinuxVaultSurvivesReopenAndDirectoryMoveWhenEnabled()
    {
        Assert.SkipUnless(!OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("DOWNKYI_TEST_NATIVE_CREDENTIALS") == "1",
            "Requires an unlocked desktop keyring and explicit native-credential test opt-in.");
        VerifyNativeVault();
    }

    private void VerifyNativeVault()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LoginPath)!);
        using var firstStore = new PlatformLoginCredentialStore(Path.GetDirectoryName(LoginPath)!);
        using (var login = new LoginHelper(LoginPath, firstStore, NullLogger<LoginHelper>.Instance))
            Assert.True(login.SaveLoginInfoCookies(Fixture, TestContext.Current.CancellationToken));
        AssertNoPlaintext();
        var movedRoot = _directory + "-native";
        Directory.Move(_directory, movedRoot);
        var config = Path.Combine(movedRoot, "Config");
        using var secondStore = new PlatformLoginCredentialStore(config);
        using var reopened = new LoginHelper(Path.Combine(config, "Login"), secondStore, NullLogger<LoginHelper>.Instance);
        Assert.Equal("SESSDATA=fixture%2Fvalue", reopened.GetLoginInfoCookiesString());
        Assert.True(reopened.DeleteLoginInfoCookies());
    }

    private void AssertNoPlaintext()
    {
        foreach (var path in Directory.EnumerateFiles(_directory, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain("fixture", System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(path)), StringComparison.Ordinal);
    }

    private static void WriteLegacy(string path, DownKyiCookie[] cookies)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(cookies));
    }

    public void Dispose()
    {
        var parent = Path.GetDirectoryName(_directory)!;
        if (Directory.Exists(parent))
            foreach (var path in Directory.GetDirectories(parent, Path.GetFileName(_directory) + "*"))
                Directory.Delete(path, recursive: true);
        _vault.Dispose();
    }

    private sealed class MemoryCredentialStore : ILoginCredentialStore, IDisposable
    {
        internal Dictionary<(Guid, Guid), byte[]> Data { get; } = [];
        internal bool WriteFailure { get; set; }
        internal bool CorruptWrite { get; set; }
        internal bool WrongUser { get; set; }
        internal Action? AfterWrite { get; set; }
        public byte[] Read(Guid profileId, Guid credentialId) => WrongUser
            ? throw new CryptographicException()
            : Data.GetValueOrDefault((profileId, credentialId))?.ToArray() ?? [];
        public void Write(Guid profileId, Guid credentialId, byte[] data)
        {
            if (WriteFailure) throw new IOException("Test storage unavailable.");
            WrongUser = false;
            Data[(profileId, credentialId)] = CorruptWrite ? [] : data.ToArray();
            AfterWrite?.Invoke();
        }
        public void Delete(Guid profileId, Guid credentialId) => Data.Remove((profileId, credentialId));
        public void Dispose() { }
    }
}
