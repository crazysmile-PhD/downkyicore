using DownKyi.Core.BiliApi.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.Bangumi.Models;

public class BangumiMediaOrigin : BaseModel
{
    [JsonProperty("result")] public BangumiMediaData? Result { get; set; }
}

public class BangumiMediaData : BaseModel
{
    [JsonProperty("media")] public BangumiMedia Media { get; set; } = new();
}

public class BangumiMedia : BaseModel
{
    [JsonProperty("areas")] public IReadOnlyList<BangumiArea> Areas { get; set; } = Array.Empty<BangumiArea>();
    [JsonProperty("cover")] public string Cover { get; set; } = string.Empty;

    [JsonProperty("media_id")] public long MediaId { get; set; }

    [JsonProperty("season_id")] public long SeasonId { get; set; }
    [JsonProperty("share_url")] public string ShareAddress { get; set; } = string.Empty;
    [JsonProperty("title")] public string Title { get; set; } = string.Empty;
    [JsonProperty("type_name")] public string TypeName { get; set; } = string.Empty;
}
