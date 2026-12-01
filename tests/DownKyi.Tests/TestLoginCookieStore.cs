using DownKyi.Application.Bilibili;
using DownKyi.Infrastructure.Bilibili;
using DownKyi.Infrastructure.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Tests;

internal static class TestLoginCookieStore
{
    internal static LoginHelper Empty { get; } = Create();
    internal static IBilibiliCookieProvider EmptyProvider { get; } = new BilibiliCookieProvider(Empty);

    internal static LoginHelper Create() => new(
        Path.Combine(ApplicationStorage.GetRoot(), "login-tests", Guid.NewGuid().ToString("N"), "Login"),
        new MemoryCredentialStore(), NullLogger<LoginHelper>.Instance);

    private sealed class MemoryCredentialStore : ILoginCredentialStore
    {
        private readonly Dictionary<(Guid, Guid), byte[]> _data = [];
        public byte[] Read(Guid profileId, Guid credentialId) => _data.GetValueOrDefault((profileId, credentialId))?.ToArray() ?? [];
        public void Write(Guid profileId, Guid credentialId, byte[] data) => _data[(profileId, credentialId)] = data.ToArray();
        public void Delete(Guid profileId, Guid credentialId) => _data.Remove((profileId, credentialId));
    }
}
