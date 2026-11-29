using DownKyi.Application.Bilibili;
using DownKyi.Application.Diagnostics;
using DownKyi.Core.BiliApi.History.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.History
{
    public static class HistoryApi
    {
        public static async Task<HistoryData?> GetHistoryAsync(
            this IBilibiliApiClient client,
            long startId,
            long startTime,
            int ps = 30,
            HistoryBusiness business = HistoryBusiness.ARCHIVE,
            CancellationToken cancellationToken = default)
        {
            var businessStr = string.Empty;
            switch (business)
            {
                case HistoryBusiness.ARCHIVE:
                    businessStr = "archive";
                    break;
                case HistoryBusiness.PGC:
                    businessStr = "pgc";
                    break;
                case HistoryBusiness.LIVE:
                    businessStr = "live";
                    break;
                case HistoryBusiness.ArticleList:
                    businessStr = "article-list";
                    break;
                case HistoryBusiness.ARTICLE:
                    businessStr = "article";
                    break;
            }

            var url = $"https://api.bilibili.com/x/web-interface/history/cursor?max={startId}&view_at={startTime}&ps={ps}&business={businessStr}";
            const string referer = "https://www.bilibili.com";
            var history = await BiliApiRequest.RequestJsonAsync<HistoryOrigin>(
                client,
                url,
                referer,
                nameof(GetHistoryAsync),
                "History",
                cancellationToken: cancellationToken).ConfigureAwait(false);

            return BiliApiRequest.RequirePayload(history.Data);
        }

    }
}
