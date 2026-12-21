namespace DownKyi.Core.BiliApi.Video;

public sealed record InteractiveDanmaku(double Time, int Mode, int Color, string Text);

public sealed record InteractiveSegmentAssets(string? Subtitle, IReadOnlyList<InteractiveDanmaku> Danmaku);

public sealed record InteractivePlayerAssets(
    string? CoverPath,
    IReadOnlyDictionary<long, InteractiveSegmentAssets> Segments);
