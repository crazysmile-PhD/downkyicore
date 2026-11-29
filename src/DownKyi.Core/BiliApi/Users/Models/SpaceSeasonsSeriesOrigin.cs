using DownKyi.Core.BiliApi.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.Users.Models;

public class SpaceSeasonsSeriesOrigin : BaseModel
{
    [JsonProperty("data")] public SpaceSeasonsSeriesData? Data { get; set; }
}

public class SpaceSeasonsSeriesData : BaseModel
{
    [JsonProperty("items_lists")] public SpaceSeasonsSeries ItemsLists { get; set; } = new();
}

public class SpaceSeasonsSeries : BaseModel
{
    [JsonProperty("page")] public SpaceSeasonsSeriesPage Page { get; set; } = new();
    [JsonProperty("seasons_list")] public IReadOnlyList<SpaceSeasons> SeasonsList { get; set; } = Array.Empty<SpaceSeasons>();
    [JsonProperty("series_list")] public IReadOnlyList<SpaceSeries> SeriesList { get; set; } = Array.Empty<SpaceSeries>();
}
