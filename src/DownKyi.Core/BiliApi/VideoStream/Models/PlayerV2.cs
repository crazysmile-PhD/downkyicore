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

    [JsonProperty("interaction")] public PlayerInteraction? Interaction { get; set; }

    [JsonProperty("options")] public PlayerOptions? Options { get; set; }

    [JsonProperty("subtitle")] public SubtitleInfo Subtitle { get; set; } = new();
}

public sealed class PlayerOptions
{
    [JsonProperty("is_360")] public bool Is360 { get; set; }
}

public sealed class PlayerInteraction
{
    [JsonProperty("graph_version")] public long GraphVersion { get; set; }
}
