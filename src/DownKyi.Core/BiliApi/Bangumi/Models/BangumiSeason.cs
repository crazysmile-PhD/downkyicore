using DownKyi.Core.BiliApi.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.Bangumi.Models;

public class BangumiSeasonOrigin : BaseModel
{
    [JsonProperty("result")] public BangumiSeason? Result { get; set; }
}

public class BangumiSeason : BaseModel
{
    [JsonProperty("areas")] public IReadOnlyList<BangumiArea> Areas { get; set; } = Array.Empty<BangumiArea>();
    [JsonProperty("bkg_cover")] public string BkgCover { get; set; } = string.Empty;
    [JsonProperty("cover")] public string Cover { get; set; } = string.Empty;
    [JsonProperty("episodes")] public IReadOnlyList<BangumiEpisode> Episodes { get; set; } = Array.Empty<BangumiEpisode>();

    [JsonProperty("evaluate")] public string Evaluate { get; set; } = string.Empty;

    [JsonProperty("link")] public string Link { get; set; } = string.Empty;

    [JsonProperty("media_id")] public long MediaId { get; set; }

    [JsonProperty("positive")] public BangumiPositive Positive { get; set; } = new();


    [JsonProperty("rating")] public BangumiRating? Rating { get; set; }


    [JsonProperty("styles")] public IList<string> Styles { get; } = new List<string>();

    [JsonProperty("season_id")] public long SeasonId { get; set; }
    [JsonProperty("season_title")] public string SeasonTitle { get; set; } = string.Empty;
    [JsonProperty("seasons")] public IReadOnlyList<BangumiSeasonInfo> Seasons { get; set; } = Array.Empty<BangumiSeasonInfo>();

    [JsonProperty("section")] public IReadOnlyList<BangumiSection> Section { get; set; } = Array.Empty<BangumiSection>();

    [JsonProperty("square_cover")] public string SquareCover { get; set; } = string.Empty;

    [JsonProperty("stat")] public BangumiStat Stat { get; set; } = new();

    [JsonProperty("subtitle")] public string Subtitle { get; set; } = string.Empty;
    [JsonProperty("title")] public string Title { get; set; } = string.Empty;
    [JsonProperty("total")] public int Total { get; set; }
    [JsonProperty("type")] public int Type { get; set; }
    [JsonProperty("up_info")] public BangumiUpInfo? UpInfo { get; set; }
}
