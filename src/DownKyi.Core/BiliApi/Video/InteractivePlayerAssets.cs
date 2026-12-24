using DownKyi.Core.BiliApi.DanmakuApi.Models;

namespace DownKyi.Core.BiliApi.Video;

public sealed record InteractiveDanmaku(double Time, int Mode, int Color, string Text)
{
    public static InteractiveDanmaku[] FromComments(IEnumerable<BiliDanmaku> comments) =>
        comments.Where(item => item.Progress >= 0 && item.Mode is >= 1 and <= 6 && item.Color <= 0xFFFFFF)
            .Select(item => new InteractiveDanmaku(item.Progress / 1000d, item.Mode, (int)item.Color, item.Content))
            .ToArray();
}

public sealed record InteractiveSegmentAssets(string? Subtitle, IReadOnlyList<InteractiveDanmaku> Danmaku);

public sealed record InteractivePlayerAssets(
    string? CoverPath,
    IReadOnlyDictionary<long, InteractiveSegmentAssets> Segments);
