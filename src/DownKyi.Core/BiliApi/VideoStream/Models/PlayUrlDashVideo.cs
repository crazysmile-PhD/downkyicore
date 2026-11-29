using DownKyi.Core.BiliApi.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.VideoStream.Models;

public class PlayUrlDashVideo : BaseModel
{
    private IReadOnlyList<string> _backupUrl = Array.Empty<string>();

    [JsonProperty("id")] public int Id { get; set; }
    [JsonProperty("base_url")] public string BaseAddress { get; set; } = string.Empty;

    [JsonProperty("backup_url")]
    public IReadOnlyList<string> BackupUrl
    {
        get => _backupUrl;
        set => _backupUrl = value ?? Array.Empty<string>();
    }

    [JsonProperty("mimeType")] public string MimeType { get; set; } = string.Empty;

    [JsonProperty("codecs")] public string Codecs { get; set; } = string.Empty;
    [JsonProperty("widevine_pssh")] public string? WidevinePssh { get; set; }
    [JsonProperty("width")] public int Width { get; set; }
    [JsonProperty("height")] public int Height { get; set; }

    [JsonProperty("frameRate")] public string FrameRate { get; set; } = string.Empty;

    public long ExpectedSize { get; set; }

    [JsonIgnore]
    public PlayUrlResolutionSource? ResolutionSource { get; internal set; }

    [JsonProperty("codecid")] public int CodecId { get; set; }
}
