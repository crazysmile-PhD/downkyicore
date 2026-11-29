using DownKyi.Core.BiliApi.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.Users.Models;

public class SpaceSeriesDetailOrigin : BaseModel
{
    [JsonProperty("data")] public SpaceSeriesDetail? Data { get; set; }
}

public class SpaceSeriesDetail : BaseModel
{
    [JsonProperty("aids")] public IReadOnlyList<long> Aids { get; set; } = Array.Empty<long>();

    [JsonProperty("archives")] public IReadOnlyList<SpaceSeasonsSeriesArchives> Archives { get; set; } = Array.Empty<SpaceSeasonsSeriesArchives>();
}
