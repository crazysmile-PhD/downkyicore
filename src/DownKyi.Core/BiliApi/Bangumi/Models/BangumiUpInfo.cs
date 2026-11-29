using DownKyi.Core.BiliApi.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.Bangumi.Models;

public class BangumiUpInfo : BaseModel
{
    [JsonProperty("avatar")] public string Avatar { get; set; } = string.Empty;

    [JsonProperty("mid")] public long Mid { get; set; }

    [JsonProperty("uname")] public string Name { get; set; } = string.Empty;
}
