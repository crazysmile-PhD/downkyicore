using DownKyi.Core.BiliApi.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.Cheese.Models;

public class CheeseViewOrigin : BaseModel
{
    [JsonProperty("data")] public CheeseView? Data { get; set; }
}

public class CheeseView : BaseModel
{
    [JsonProperty("brief")] public CheeseBrief Brief { get; set; } = new();

    [JsonProperty("cover")] public string Cover { get; set; } = string.Empty;

    [JsonProperty("episodes")] public IReadOnlyList<CheeseEpisode> Episodes { get; set; } = Array.Empty<CheeseEpisode>();

    [JsonProperty("season_id")] public long SeasonId { get; set; }

    [JsonProperty("share_url")] public string ShareAddress { get; set; } = string.Empty;

    [JsonProperty("stat")] public CheeseStat Stat { get; set; } = new();

    [JsonProperty("subtitle")] public string Subtitle { get; set; } = string.Empty;
    [JsonProperty("title")] public string Title { get; set; } = string.Empty;

    [JsonProperty("up_info")] public CheeseUpInfo UpInfo { get; set; } = new();
}
