using DownKyi.Core.BiliApi.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.Users.Models;

public class SpaceSeasonsDetailOrigin : BaseModel
{
    [JsonProperty("data")] public SpaceSeasonsDetail? Data { get; set; }
}

public class SpaceSeasonsDetail : BaseModel
{
    [JsonProperty("aids")] public IReadOnlyList<long> Aids { get; set; } = Array.Empty<long>();
    [JsonProperty("archives")] public IReadOnlyList<SpaceSeasonsSeriesArchives> Archives { get; set; } = Array.Empty<SpaceSeasonsSeriesArchives>();
    [JsonProperty("meta")] public SpaceSeasonsMeta Meta { get; set; } = new();
    [JsonProperty("page")] public SpaceSeasonsSeriesPage Page { get; set; } = new();
}
