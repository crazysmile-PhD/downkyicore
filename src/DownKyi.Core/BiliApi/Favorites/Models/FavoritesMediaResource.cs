using DownKyi.Core.BiliApi.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.Favorites.Models;

public class FavoritesMediaResourceOrigin : BaseModel
{
    [JsonProperty("data")] public FavoritesMediaResource? Data { get; set; }
}

public class FavoritesMediaResource : BaseModel
{
    [JsonProperty("info")] public FavoritesMetaInfo Info { get; set; } = new();
    [JsonProperty("medias")] public IReadOnlyList<FavoritesMedia> Medias { get; set; } = Array.Empty<FavoritesMedia>();
    [JsonProperty("has_more")] public bool HasMore { get; set; }
}
