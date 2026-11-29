using DownKyi.Core.BiliApi.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.Users.Models;

public class SpaceSeriesMetaOrigin : BaseModel
{
    [JsonProperty("data")] public SpaceSeriesMetaData? Data { get; set; }
}
