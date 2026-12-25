using System;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Bilibili;
using DownKyi.Application.Settings;
using DownKyi.Core.BiliApi.Sign;
using DownKyi.Core.BiliApi.Users;
using DownKyi.Core.BiliApi.Users.Models;
using DownKyi.Infrastructure.Bilibili;

namespace DownKyi.Services.Account;

internal sealed record UserSessionSnapshot(
    UserInfoForNavigation? UserInfo,
    bool HasLoginFile,
    LoginPersistenceStatus PersistenceStatus = LoginPersistenceStatus.Missing);

internal interface IUserSessionCoordinator
{
    Task<UserSessionSnapshot> RefreshAsync(CancellationToken cancellationToken);
}

internal sealed class UserSessionCoordinator : IUserSessionCoordinator
{
    private readonly LoginHelper _loginHelper;

    private readonly ISettingsStore _settingsStore;
    private readonly Func<CancellationToken, Task<UserInfoForNavigation?>> _fetchNavigationAsync;

    public UserSessionCoordinator(
        LoginHelper loginHelper,
        ISettingsStore settingsStore,
        IBilibiliApiClient client)
        : this(
            loginHelper,
            settingsStore,
            (client ?? throw new ArgumentNullException(nameof(client)))
            .GetUserInfoForNavigationAsync)
    {
    }

    internal UserSessionCoordinator(
        LoginHelper loginHelper,
        ISettingsStore settingsStore,
        Func<CancellationToken, Task<UserInfoForNavigation?>> fetchNavigationAsync)
    {
        _loginHelper = loginHelper ?? throw new ArgumentNullException(nameof(loginHelper));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _fetchNavigationAsync = fetchNavigationAsync
                                ?? throw new ArgumentNullException(nameof(fetchNavigationAsync));
    }

    public async Task<UserSessionSnapshot> RefreshAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _loginHelper.InitializeAsync(cancellationToken).ConfigureAwait(false);
        var userInfo = await _fetchNavigationAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        _settingsStore.Update(settings =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var mapped = MapSettings(userInfo);
            var keys = new WbiKeys(mapped.ImgKey, mapped.SubKey);
            if (!keys.IsValid)
            {
                mapped = mapped with
                {
                    ImgKey = settings.User.ImgKey,
                    SubKey = settings.User.SubKey
                };
            }

            return settings with { User = mapped };
        });
        cancellationToken.ThrowIfCancellationRequested();
        return new UserSessionSnapshot(userInfo, _loginHelper.HasSavedLoginInfo, _loginHelper.PersistenceStatus);
    }

    internal static UserApplicationSettings MapSettings(UserInfoForNavigation? userInfo)
    {
        if (userInfo == null)
        {
            return new UserApplicationSettings(
                Mid: -1,
                Name: string.Empty,
                IsLogin: false,
                IsVip: false,
                ImgKey: string.Empty,
                SubKey: string.Empty);
        }

        var wbi = userInfo.Wbi;
        return new UserApplicationSettings(
            userInfo.Mid,
            userInfo.Name,
            userInfo.IsLogin,
            userInfo.VipStatus == 1,
            WbiKeyProvider.ExtractKey(wbi?.ImageAddress),
            WbiKeyProvider.ExtractKey(wbi?.SubAddress));
    }
}
