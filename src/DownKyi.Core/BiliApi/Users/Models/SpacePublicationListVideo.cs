using DownKyi.Core.BiliApi.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.Users.Models;

public class SpacePublicationListVideo : BaseModel
{
    [JsonProperty("typeid")] public int Typeid { get; set; }
    [JsonProperty("play")] public int Play { get; set; }

    [JsonProperty("pic")] public string Pic { get; set; } = string.Empty;

    [JsonProperty("title")] public string Title { get; set; } = string.Empty;

    [JsonProperty("mid")] public long Mid { get; set; }
    [JsonProperty("created")] public long Created { get; set; }

    [JsonProperty("length")] public string Length { get; set; } = string.Empty;

    [JsonProperty("aid")] public long Aid { get; set; }

    [JsonProperty("bvid")] public string Bvid { get; set; } = string.Empty;
    [JsonProperty("meta")] public SpacePublicationListSeasonMeta? Meta { get; set; }
    [JsonProperty("is_avoided")] public int IsAvoided { get; set; }
    [JsonProperty("season_id")] public long SeasonId { get; set; }
}

public class SpacePublicationListSeasonMeta : BaseModel
{
    [JsonProperty("id")] public long Id { get; set; }
    [JsonProperty("title")] public string Title { get; set; } = string.Empty;
    [JsonProperty("cover")] public string Cover { get; set; } = string.Empty;
    [JsonProperty("mid")] public long Mid { get; set; }
    [JsonProperty("ep_count")] public int EpisodeCount { get; set; }
    [JsonProperty("ptime")] public long PublishTime { get; set; }
}
