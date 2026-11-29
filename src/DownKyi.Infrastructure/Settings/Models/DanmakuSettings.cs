using DownKyi.Application.Settings;
namespace DownKyi.Infrastructure.Settings.Models;

public class DanmakuSettings
{
    public DanmakuOutputFormat OutputFormat { get; set; } = DanmakuOutputFormat.Ass;
    public AllowStatus DanmakuTopFilter { get; set; } = AllowStatus.None;
    public AllowStatus DanmakuBottomFilter { get; set; } = AllowStatus.None;
    public AllowStatus DanmakuScrollFilter { get; set; } = AllowStatus.None;
    public AllowStatus DanmakuRemoveEmojiAndSpecialCharacters { get; set; } = AllowStatus.None;
    public IReadOnlyList<string>? DanmakuBlockedKeywords { get; set; }
    public IReadOnlyList<long>? DanmakuBlockedSenderUids { get; set; }
    public AllowStatus IsCustomDanmakuResolution { get; set; } = AllowStatus.None;
    public int DanmakuScreenWidth { get; set; } = -1;
    public int DanmakuScreenHeight { get; set; } = -1;
    public string? DanmakuFontName { get; set; }
    public int DanmakuFontSize { get; set; } = -1;
    public int DanmakuLineCount { get; set; } = -1;
    public DanmakuLayoutAlgorithm DanmakuLayoutAlgorithm { get; set; } = DanmakuLayoutAlgorithm.None;
}
