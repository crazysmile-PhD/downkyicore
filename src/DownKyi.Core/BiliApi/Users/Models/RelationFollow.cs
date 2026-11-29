using DownKyi.Core.BiliApi.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.Users.Models;

public class RelationFollowOrigin : BaseModel
{
    [JsonProperty("data")] public RelationFollow? Data { get; set; }
}

public class RelationFollow : BaseModel
{
    [JsonProperty("list")] public IReadOnlyList<RelationFollowInfo> List { get; set; } = Array.Empty<RelationFollowInfo>();

    [JsonProperty("total")] public int Total { get; set; }
}
