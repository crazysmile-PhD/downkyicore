using System.Collections.Generic;
using DownKyi.Core.BiliApi.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.History.Models
{
    public class HistoryOrigin : BaseModel
    {
        [JsonProperty("data")]
        public HistoryData? Data { get; set; }
    }

    public class HistoryData : BaseModel
    {
        [JsonProperty("cursor")]
        public HistoryCursor Cursor { get; set; } = new();
        [JsonProperty("list")]
        public IReadOnlyList<HistoryList> List { get; set; } = Array.Empty<HistoryList>();
    }
}
