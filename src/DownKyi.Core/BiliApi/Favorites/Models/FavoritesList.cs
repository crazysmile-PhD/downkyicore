using DownKyi.Core.BiliApi.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.Favorites.Models;

public class FavoritesListOrigin : BaseModel
{
    [JsonProperty("data")] public FavoritesList? Data { get; set; }
}

public class FavoritesList : BaseModel
{
    [JsonProperty("count")] public int Count { get; set; }

    [JsonProperty("list")] public IReadOnlyList<FavoritesMetaInfo> List { get; set; } = Array.Empty<FavoritesMetaInfo>();
}
