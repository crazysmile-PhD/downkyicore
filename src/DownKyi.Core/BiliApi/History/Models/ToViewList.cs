using DownKyi.Core.BiliApi.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.History.Models
{
    public class ToViewList : BaseModel
    {
        [JsonProperty("aid")]
        public long Aid { get; set; }
        [JsonProperty("pic")]
        public string Pic { get; set; } = string.Empty;
        [JsonProperty("title")]
        public string Title { get; set; } = string.Empty;
        [JsonProperty("owner")]
        public VideoOwner Owner { get; set; } = new();
        [JsonProperty("cid")]
        public long Cid { get; set; }
        [JsonProperty("bvid")]
        public string Bvid { get; set; } = string.Empty;
    }
}
