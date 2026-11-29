using DownKyi.Core.BiliApi.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.History.Models
{
    public class HistoryList : BaseModel
    {
        [JsonProperty("title")]
        public string Title { get; set; } = string.Empty;
        [JsonProperty("cover")]
        public string Cover { get; set; } = string.Empty;
        [JsonProperty("uri")]
        public string Address { get; set; } = string.Empty;
        [JsonProperty("history")]
        public HistoryListHistory History { get; set; } = new();
        [JsonProperty("videos")]
        public int Videos { get; set; }
        [JsonProperty("author_name")]
        public string AuthorName { get; set; } = string.Empty;
        [JsonProperty("author_face")]
        public string AuthorFace { get; set; } = string.Empty;
        [JsonProperty("author_mid")]
        public long AuthorMid { get; set; }
        [JsonProperty("view_at")]
        public long ViewAt { get; set; }
        [JsonProperty("progress")]
        public long Progress { get; set; }
        [JsonProperty("show_title")]
        public string ShowTitle { get; set; } = string.Empty;
        [JsonProperty("duration")]
        public long Duration { get; set; }
        [JsonProperty("new_desc")]
        public string NewDesc { get; set; } = string.Empty;
        [JsonProperty("tag_name")]
        public string TagName { get; set; } = string.Empty;
    }
}
