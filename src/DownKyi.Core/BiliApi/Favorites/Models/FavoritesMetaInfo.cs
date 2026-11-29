using DownKyi.Core.BiliApi.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.Favorites.Models;

public class FavoritesMetaInfoOrigin : BaseModel
{
    [JsonProperty("data")] public FavoritesMetaInfo? Data { get; set; }
}

public class FavoritesMetaInfo : BaseModel
{
    [JsonProperty("id")] public long Id { get; set; }
    [JsonProperty("fid")] public long Fid { get; set; }

    [JsonProperty("mid")] public long Mid { get; set; }

    [JsonProperty("title")] public string Title { get; set; } = string.Empty;
    [JsonProperty("cover")] public string Cover { get; set; } = string.Empty;

    [JsonProperty("upper")] public FavUpper Upper { get; set; } = new();

    [JsonProperty("cnt_info")] public FavStatus CntInfo { get; set; } = new();

    [JsonProperty("intro")] public string Intro { get; set; } = string.Empty;
    [JsonProperty("ctime")] public long Ctime { get; set; }

    [JsonProperty("mtime")] public long Mtime { get; set; }

    [JsonProperty("fav_state")] public int FavState { get; set; }
    [JsonProperty("like_state")] public int LikeState { get; set; }
    [JsonProperty("media_count")] public int MediaCount { get; set; }
}
