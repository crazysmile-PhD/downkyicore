using DownKyi.Core.BiliApi.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.Users.Models;

public class FollowingGroupContent : BaseModel
{
    [JsonProperty("data")] public IReadOnlyList<RelationFollowInfo>? Data { get; set; }
}
