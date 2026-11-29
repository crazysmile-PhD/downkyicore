using DownKyi.Core.BiliApi.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.Users.Models;

public class BangumiFollowOrigin : BaseModel
{
    [JsonProperty("data")] public BangumiFollowData? Data { get; set; }
}

public class BangumiFollowData : BaseModel
{
    [JsonProperty("list")] public IReadOnlyList<BangumiFollow> List { get; set; } = Array.Empty<BangumiFollow>();
    [JsonProperty("pn")] public int Pn { get; set; }
    [JsonProperty("ps")] public int Ps { get; set; }
    [JsonProperty("total")] public int Total { get; set; }
}
