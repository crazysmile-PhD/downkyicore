using DownKyi.Core.BiliApi.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.VideoStream.Models;

public class PlayerV2Origin : BaseModel
{
    [JsonProperty("data")] public PlayerV2? Data { get; set; }
}

public class PlayerV2 : BaseModel
{
    [JsonProperty("aid")] public long Aid { get; set; }

    [JsonProperty("bvid")] public string Bvid { get; set; } = string.Empty;

    [JsonProperty("cid")] public long Cid { get; set; }

    [JsonProperty("subtitle")] public SubtitleInfo Subtitle { get; set; } = new();
}
