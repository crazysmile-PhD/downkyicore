using System.Diagnostics;
using Microsoft.Identity.Client.Extensions.Msal;
using NativeStorage = Microsoft.Identity.Client.Extensions.Msal.Storage;

namespace DownKyi.Infrastructure.Bilibili;

internal interface ILoginCredentialStore
{
    byte[] Read(Guid profileId, Guid credentialId);
    void Write(Guid profileId, Guid credentialId, byte[] data);
    void Delete(Guid profileId, Guid credentialId);
}

internal sealed class PlatformLoginCredentialStore(string directory) : ILoginCredentialStore, IDisposable
{
    private const string ServiceName = "cn.bzdrs.downkyi.login";
    private readonly TraceSource _trace = new("DownKyi.CredentialStorage", SourceLevels.Off);
    private readonly Dictionary<(Guid ProfileId, Guid CredentialId), NativeStorage> _stores = [];

    public byte[] Read(Guid profileId, Guid credentialId) => GetStore(profileId, credentialId).ReadData();

    public void Write(Guid profileId, Guid credentialId, byte[] data) => GetStore(profileId, credentialId).WriteData(data);

    public void Delete(Guid profileId, Guid credentialId)
    {
        GetStore(profileId, credentialId).Clear();
        _stores.Remove((profileId, credentialId));
    }

    private NativeStorage GetStore(Guid profileId, Guid credentialId)
    {
        if (_stores.TryGetValue((profileId, credentialId), out var store)) return store;

        var account = $"{profileId:N}.{credentialId:N}";
        var properties = new StorageCreationPropertiesBuilder($"Login.{account}.protected", directory)
            .WithMacKeyChain(ServiceName, account)
            .WithLinuxKeyring(
                ServiceName,
                "default",
                "DownKyi login",
                new KeyValuePair<string, string>("application", ServiceName),
                new KeyValuePair<string, string>("profile", account))
            .Build();
        store = NativeStorage.Create(properties, _trace);
        _stores.Add((profileId, credentialId), store);
        return store;
    }

    public void Dispose() => _trace.Close();
}
