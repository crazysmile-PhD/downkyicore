using DownKyi.Application.Settings;
namespace DownKyi.Infrastructure.Settings;

public partial class SettingsManager
{
    private const DanmakuOutputFormat DefaultDanmakuOutputFormat = DanmakuOutputFormat.Ass;

    public DanmakuOutputFormat GetDanmakuOutputFormat()
    {
        return Enum.IsDefined(_appSettings.Danmaku.OutputFormat)
            ? _appSettings.Danmaku.OutputFormat
            : DefaultDanmakuOutputFormat;
    }

    public bool SetDanmakuOutputFormat(DanmakuOutputFormat outputFormat)
    {
        var validated = Enum.IsDefined(outputFormat)
            ? outputFormat
            : DefaultDanmakuOutputFormat;
        return SetProperty(
            _appSettings.Danmaku.OutputFormat,
            validated,
            value => _appSettings.Danmaku.OutputFormat = value);
    }

    private const AllowStatus DanmakuTopFilter = AllowStatus.No;

    private const AllowStatus DanmakuBottomFilter = AllowStatus.No;

    private const AllowStatus DanmakuScrollFilter = AllowStatus.No;

    private const AllowStatus DanmakuRemoveEmojiAndSpecialCharacters = AllowStatus.No;

    private const AllowStatus IsCustomDanmakuResolution = AllowStatus.No;

    private const int DanmakuScreenWidth = 1920;

    private const int DanmakuScreenHeight = 1080;

    private const string DanmakuFontName = "黑体";

    private const int DanmakuFontSize = 50;

    private const int DanmakuLineCount = 0;

    private const DanmakuLayoutAlgorithm DanmakuLayoutAlgorithm = DownKyi.Application.Settings.DanmakuLayoutAlgorithm.Sync;


    public AllowStatus GetDanmakuTopFilter()
    {
        if (_appSettings.Danmaku.DanmakuTopFilter == AllowStatus.None)
        {
            SetDanmakuTopFilter(DanmakuTopFilter);
            return DanmakuTopFilter;
        }

        return _appSettings.Danmaku.DanmakuTopFilter;
    }

    public bool SetDanmakuTopFilter(AllowStatus danmakuFilter)
    {
        return SetProperty(
            _appSettings.Danmaku.DanmakuTopFilter,
            danmakuFilter,
            v => _appSettings.Danmaku.DanmakuTopFilter = v);
    }

    public AllowStatus GetDanmakuBottomFilter()
    {
        if (_appSettings.Danmaku.DanmakuBottomFilter == AllowStatus.None)
        {
            SetDanmakuBottomFilter(DanmakuBottomFilter);
            return DanmakuBottomFilter;
        }

        return _appSettings.Danmaku.DanmakuBottomFilter;
    }

    public bool SetDanmakuBottomFilter(AllowStatus danmakuFilter)
    {
        return SetProperty(
            _appSettings.Danmaku.DanmakuBottomFilter,
            danmakuFilter,
            v => _appSettings.Danmaku.DanmakuBottomFilter = v);
    }

    public AllowStatus GetDanmakuScrollFilter()
    {
        if (_appSettings.Danmaku.DanmakuScrollFilter == AllowStatus.None)
        {
            SetDanmakuScrollFilter(DanmakuScrollFilter);
            return DanmakuScrollFilter;
        }

        return _appSettings.Danmaku.DanmakuScrollFilter;
    }

    public bool SetDanmakuScrollFilter(AllowStatus danmakuFilter)
    {
        return SetProperty(
            _appSettings.Danmaku.DanmakuScrollFilter,
            danmakuFilter,
            v => _appSettings.Danmaku.DanmakuScrollFilter = v);
    }

    public AllowStatus GetDanmakuRemoveEmojiAndSpecialCharacters()
    {
        if (_appSettings.Danmaku.DanmakuRemoveEmojiAndSpecialCharacters == AllowStatus.None)
        {
            SetDanmakuRemoveEmojiAndSpecialCharacters(DanmakuRemoveEmojiAndSpecialCharacters);
            return DanmakuRemoveEmojiAndSpecialCharacters;
        }

        return _appSettings.Danmaku.DanmakuRemoveEmojiAndSpecialCharacters;
    }

    public bool SetDanmakuRemoveEmojiAndSpecialCharacters(AllowStatus value)
    {
        return SetProperty(
            _appSettings.Danmaku.DanmakuRemoveEmojiAndSpecialCharacters,
            value,
            current => _appSettings.Danmaku.DanmakuRemoveEmojiAndSpecialCharacters = current);
    }

    private IReadOnlyList<string> GetDanmakuBlockedKeywords()
    {
        return _appSettings.Danmaku.DanmakuBlockedKeywords ?? [];
    }

    private bool SetDanmakuBlockedKeywords(IEnumerable<string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return SetProperty(
            _appSettings.Danmaku.DanmakuBlockedKeywords,
            values.ToList(),
            current => _appSettings.Danmaku.DanmakuBlockedKeywords = current);
    }

    private IReadOnlyList<long> GetDanmakuBlockedSenderUids()
    {
        return _appSettings.Danmaku.DanmakuBlockedSenderUids ?? [];
    }

    private bool SetDanmakuBlockedSenderUids(IEnumerable<long> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return SetProperty(
            _appSettings.Danmaku.DanmakuBlockedSenderUids,
            values.ToList(),
            current => _appSettings.Danmaku.DanmakuBlockedSenderUids = current);
    }

    public AllowStatus GetIsCustomDanmakuResolution()
    {
        if (_appSettings.Danmaku.IsCustomDanmakuResolution == AllowStatus.None)
        {
            SetIsCustomDanmakuResolution(IsCustomDanmakuResolution);
            return IsCustomDanmakuResolution;
        }

        return _appSettings.Danmaku.IsCustomDanmakuResolution;
    }

    public bool SetIsCustomDanmakuResolution(AllowStatus isCustomResolution)
    {
        return SetProperty(
            _appSettings.Danmaku.IsCustomDanmakuResolution,
            isCustomResolution,
            v => _appSettings.Danmaku.IsCustomDanmakuResolution = v);
    }

    public int GetDanmakuScreenWidth()
    {
        if (_appSettings.Danmaku.DanmakuScreenWidth == -1)
        {
            SetDanmakuScreenWidth(DanmakuScreenWidth);
            return DanmakuScreenWidth;
        }

        return _appSettings.Danmaku.DanmakuScreenWidth;
    }

    public bool SetDanmakuScreenWidth(int screenWidth)
    {
        return SetProperty(
            _appSettings.Danmaku.DanmakuScreenWidth,
            screenWidth,
            v => _appSettings.Danmaku.DanmakuScreenWidth = v);
    }

    public int GetDanmakuScreenHeight()
    {
        if (_appSettings.Danmaku.DanmakuScreenHeight == -1)
        {
            SetDanmakuScreenHeight(DanmakuScreenHeight);
            return DanmakuScreenHeight;
        }

        return _appSettings.Danmaku.DanmakuScreenHeight;
    }

    public bool SetDanmakuScreenHeight(int screenHeight)
    {
        return SetProperty(
            _appSettings.Danmaku.DanmakuScreenHeight,
            screenHeight,
            v => _appSettings.Danmaku.DanmakuScreenHeight = v);
    }

    public string GetDanmakuFontName()
    {
        if (_appSettings.Danmaku.DanmakuFontName == null)
        {
            SetDanmakuFontName(DanmakuFontName);
            return DanmakuFontName;
        }

        return _appSettings.Danmaku.DanmakuFontName;
    }

    public bool SetDanmakuFontName(string danmakuFontName)
    {
        return SetProperty(
            _appSettings.Danmaku.DanmakuFontName,
            danmakuFontName,
            v => _appSettings.Danmaku.DanmakuFontName = v);
    }

    public int GetDanmakuFontSize()
    {
        if (_appSettings.Danmaku.DanmakuFontSize == -1)
        {
            SetDanmakuFontSize(DanmakuFontSize);
            return DanmakuFontSize;
        }

        return _appSettings.Danmaku.DanmakuFontSize;
    }

    public bool SetDanmakuFontSize(int danmakuFontSize)
    {
        return SetProperty(
            _appSettings.Danmaku.DanmakuFontSize,
            danmakuFontSize,
            v => _appSettings.Danmaku.DanmakuFontSize = v);
    }

    public int GetDanmakuLineCount()
    {
        if (_appSettings.Danmaku.DanmakuLineCount == -1)
        {
            SetDanmakuLineCount(DanmakuLineCount);
            return DanmakuLineCount;
        }

        return _appSettings.Danmaku.DanmakuLineCount;
    }

    public bool SetDanmakuLineCount(int danmakuLineCount)
    {
        return SetProperty(
            _appSettings.Danmaku.DanmakuLineCount,
            danmakuLineCount,
            v => _appSettings.Danmaku.DanmakuLineCount = v);
    }

    public DanmakuLayoutAlgorithm GetDanmakuLayoutAlgorithm()
    {
        if (_appSettings.Danmaku.DanmakuLayoutAlgorithm == DanmakuLayoutAlgorithm.None)
        {
            SetDanmakuLayoutAlgorithm(DanmakuLayoutAlgorithm);
            return DanmakuLayoutAlgorithm;
        }

        return _appSettings.Danmaku.DanmakuLayoutAlgorithm;
    }

    public bool SetDanmakuLayoutAlgorithm(DanmakuLayoutAlgorithm danmakuLayoutAlgorithm)
    {
        return SetProperty(
            _appSettings.Danmaku.DanmakuLayoutAlgorithm,
            danmakuLayoutAlgorithm,
            v => _appSettings.Danmaku.DanmakuLayoutAlgorithm = v);

    }
}
