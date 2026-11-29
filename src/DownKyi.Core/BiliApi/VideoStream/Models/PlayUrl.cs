using DownKyi.Core.BiliApi.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.VideoStream.Models;

public sealed class PlayUrlOrigin : BaseModel
{
    [JsonProperty("data")] public PlayUrl? Data { get; set; }
    [JsonProperty("result")] public PlayUrl? Result { get; set; }
}

public class PlayUrl : BaseModel
{
    private IReadOnlyList<string> _acceptDescription = Array.Empty<string>();
    private IReadOnlyList<int> _acceptQuality = Array.Empty<int>();
    private IReadOnlyList<PlayUrlDurl> _durl = Array.Empty<PlayUrlDurl>();
    private PlayUrlDash _dash = new();
    private IReadOnlyList<PlayUrlSupportFormat> _supportFormats = Array.Empty<PlayUrlSupportFormat>();

    [JsonProperty("is_preview")] public bool? IsPreview { get; set; }
    [JsonProperty("is_drm")] public bool? IsDrm { get; set; }
    [JsonProperty("drm_tech_type")] public int? DrmTechType { get; set; }
    [JsonProperty("accept_description")]
    public IReadOnlyList<string> AcceptDescription
    {
        get => _acceptDescription;
        set => _acceptDescription = value ?? Array.Empty<string>();
    }

    [JsonProperty("accept_quality")]
    public IReadOnlyList<int> AcceptQuality
    {
        get => _acceptQuality;
        set => _acceptQuality = value ?? Array.Empty<int>();
    }

    [JsonProperty("durl")]
    public IReadOnlyList<PlayUrlDurl> Durl
    {
        get => _durl;
        set => _durl = value ?? Array.Empty<PlayUrlDurl>();
    }

    [JsonProperty("dash")]
    public PlayUrlDash Dash
    {
        get => _dash;
        set => _dash = value ?? new PlayUrlDash();
    }

    [JsonProperty("quality")] public int Quality { get; set; }

    [JsonProperty("video_codecid")] public int VideoCodecid { get; set; }

    [JsonProperty("support_formats")]
    public IReadOnlyList<PlayUrlSupportFormat> SupportFormats
    {
        get => _supportFormats;
        set => _supportFormats = value ?? Array.Empty<PlayUrlSupportFormat>();
    }

    [JsonIgnore]
    public PlayUrlDiagnostics? Diagnostics { get; internal set; }

    [JsonIgnore]
    public PlayUrlAvailability? Availability { get; internal set; }

    internal PlayUrl CopyForSelection() => (PlayUrl)MemberwiseClone();
}

public enum PlayUrlResolutionSource
{
    WebPage,
    Api,
    Mixed
}

public sealed record PlayUrlDiagnostics(
    int RequestedQuality,
    int? Fnval,
    string? PlayDetail,
    PlayUrlResolutionSource Source,
    string Outcome)
{
    public IReadOnlyList<PlayUrlProtectionDiagnostics> Protection { get; init; } = [];
}

public sealed record PlayUrlProtectionDiagnostics(
    PlayUrlResolutionSource Source,
    bool? IsDrm,
    int? DrmTechType,
    IReadOnlyList<int> WidevineVideoIds,
    IReadOnlyList<int> WidevineAudioIds)
{
    public static PlayUrlProtectionDiagnostics From(PlayUrl playUrl, PlayUrlResolutionSource source)
    {
        ArgumentNullException.ThrowIfNull(playUrl);
        return new PlayUrlProtectionDiagnostics(
            source,
            playUrl.IsDrm,
            playUrl.DrmTechType,
            GetWidevineIds(playUrl.Dash.Video),
            GetWidevineIds(playUrl.Dash.Audio
                .Concat(playUrl.Dash.Dolby?.Audio ?? [])
                .Concat(playUrl.Dash.Flac?.Audio is { } flac ? [flac] : [])));
    }

    private static int[] GetWidevineIds(IEnumerable<PlayUrlDashVideo> streams) => streams
        .Where(stream => !string.IsNullOrWhiteSpace(stream.WidevinePssh))
        .Select(stream => stream.Id)
        .Distinct()
        .Order()
        .ToArray();
}
