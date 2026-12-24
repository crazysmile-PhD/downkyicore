using DownKyi.Core.BiliApi.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.Video.Models;

public class VideoViewOrigin : BaseModel
{
    [JsonProperty("data")] public VideoView? Data { get; set; }
}

public class VideoView : BaseModel
{
    [JsonProperty("bvid")] public string Bvid { get; set; } = string.Empty;
    [JsonProperty("aid")] public long Aid { get; set; }
    [JsonProperty("videos")] public int Videos { get; set; }
    [JsonProperty("tid")] public int Tid { get; set; }
    [JsonProperty("tname")] public string Tname { get; set; } = string.Empty;
    [JsonProperty("copyright")] public int Copyright { get; set; }
    [JsonProperty("pic")] public string Pic { get; set; } = string.Empty;
    [JsonProperty("title")] public string Title { get; set; } = string.Empty;
    [JsonProperty("pubdate")] public long Pubdate { get; set; }
    [JsonProperty("ctime")] public long Ctime { get; set; }
    [JsonProperty("desc")] public string Desc { get; set; } = string.Empty;
    [JsonProperty("state")] public int State { get; set; }
    [JsonProperty("duration")] public long Duration { get; set; }
    [JsonProperty("redirect_url")] public string RedirectAddress { get; set; } = string.Empty;

    [JsonProperty("mission_id")] public long MissionId { get; set; }

    [JsonProperty("owner")] public VideoOwner Owner { get; set; } = new();
    [JsonProperty("stat")] public VideoStat Stat { get; set; } = new();
    [JsonProperty("dynamic")] public string Dynamic { get; set; } = string.Empty;
    [JsonProperty("cid")] public long Cid { get; set; }
    [JsonProperty("dimension")] public Dimension Dimension { get; set; } = new();
    [JsonProperty("season_id")] public long SeasonId { get; set; }

    [JsonProperty("festival_jump_url")] public string FestivalJumpAddress { get; set; } = string.Empty;

    [JsonProperty("pages")] public IReadOnlyList<VideoPage>? Pages { get; set; }
    [JsonProperty("subtitle")] public VideoSubtitle Subtitle { get; set; } = new();

    [JsonProperty("ugc_season")] public UgcSeason? UgcSeason { get; set; }

    [JsonProperty("rights")] public VideoRights? Rights { get; set; }
}

public sealed class VideoRights
{
    [JsonProperty("is_stein_gate")] public int IsSteinGate { get; set; }
}
