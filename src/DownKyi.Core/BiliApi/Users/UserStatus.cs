using DownKyi.Application.Bilibili;
using DownKyi.Application.Diagnostics;
using DownKyi.Core.BiliApi.Users.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.Users;

public static class UserStatus
{
    public static async Task<UserRelationStat?> GetUserRelationStatAsync(
        this IBilibiliApiClient client,
        long mid,
        CancellationToken cancellationToken = default)
    {
        var url = $"https://api.bilibili.com/x/relation/stat?vmid={mid}";
        const string referer = "https://www.bilibili.com";
        var userRelationStat = await BiliApiRequest.RequestJsonAsync<UserRelationStatOrigin>(
            client,
            url,
            referer,
            nameof(GetUserRelationStatAsync),
            "UserStatus",
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return BiliApiRequest.RequirePayload(userRelationStat.Data);
    }

    public static async Task<UpStat?> GetUpStatAsync(
        this IBilibiliApiClient client,
        long mid,
        CancellationToken cancellationToken = default)
    {
        var url = $"https://api.bilibili.com/x/space/upstat?mid={mid}";
        const string referer = "https://www.bilibili.com";
        var upStat = await BiliApiRequest.RequestJsonAsync<UpStatOrigin>(
            client,
            url,
            referer,
            nameof(GetUpStatAsync),
            "UserStatus",
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return BiliApiRequest.RequirePayload(upStat.Data);
    }
}
