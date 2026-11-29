using DownKyi.Core.BiliApi.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.Users.Models;

public class UserInfoForSpaceOrigin : BaseModel
{
    [JsonProperty("data")] public UserInfoForSpace? Data { get; set; }
}

public class UserInfoForSpace : BaseModel
{
    [JsonProperty("mid")] public long Mid { get; set; }
    [JsonProperty("name")] public string Name { get; set; } = string.Empty;
    [JsonProperty("sex")] public string Sex { get; set; } = string.Empty;

    [JsonProperty("face")] public string Face { get; set; } = string.Empty;

    [JsonProperty("sign")] public string Sign { get; set; } = string.Empty;

    [JsonProperty("level")] public int Level { get; set; }

    [JsonProperty("vip")] public UserInfoVip? Vip { get; set; }

    [JsonProperty("is_followed")] public bool IsFollowed { get; set; }

    [JsonProperty("top_photo")] public string TopPhoto { get; set; } = string.Empty;
}
