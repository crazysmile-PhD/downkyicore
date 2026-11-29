using System.Collections.Generic;
using DownKyi.Core.BiliApi.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.History.Models
{
    public class ToViewOrigin : BaseModel
    {
        [JsonProperty("data")]
        public ToViewData? Data { get; set; }
    }

    public class ToViewData : BaseModel
    {
        [JsonProperty("count")]
        public int Count { get; set; }
        [JsonProperty("list")]
        public IReadOnlyList<ToViewList> List { get; set; } = Array.Empty<ToViewList>();
    }
}
