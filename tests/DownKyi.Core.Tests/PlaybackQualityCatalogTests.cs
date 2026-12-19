using DownKyi.Core.BiliApi.BiliUtils;

namespace DownKyi.Core.Tests;

public sealed class PlaybackQualityCatalogTests
{
    [Fact]
    public void LargeView4KIsAvailableAsADistinctPreference()
    {
        var options = PlaybackQualityCatalog.GetResolutions();

        Assert.Contains(options, option => option.Id == 120 && option.Name == "4K 超清");
        Assert.Contains(options, option => option.Id == 122 && option.Name == "大视界 4K · SDR 增强");
    }

    [Theory]
    [InlineData(120, PlaybackQualityMatchKind.Higher)]
    [InlineData(122, PlaybackQualityMatchKind.Exact)]
    [InlineData(125, PlaybackQualityMatchKind.Lower)]
    [InlineData(127, PlaybackQualityMatchKind.Lower)]
    public void LargeView4KParticipatesInQualityRanking(
        int requestedQuality,
        PlaybackQualityMatchKind expectedKind)
    {
        var match = PlaybackQualityCatalog.SelectVideoQuality([122, 80], requestedQuality);

        Assert.Equal(122, match.SelectedQuality);
        Assert.Equal(expectedKind, match.Kind);
    }

    [Fact]
    public void RestoredVideoIsAnExplicitPreferenceRatherThanAnOrdinaryQualityFallback()
    {
        Assert.Contains(PlaybackQualityCatalog.GetResolutions(), option => option.Id == 100 && option.Name == "智能修复");
        Assert.Equal(100, PlaybackQualityCatalog.SelectVideoQuality([64, 100], 100).SelectedQuality);
        Assert.Equal(PlaybackQualityMatchKind.Unavailable, PlaybackQualityCatalog.SelectVideoQuality([64, 112], 100).Kind);
        Assert.Equal(64, PlaybackQualityCatalog.SelectVideoQuality([64, 100], 80).SelectedQuality);
    }

    [Fact]
    public void SdrPreferenceDoesNotSilentlySelectHdr()
    {
        var match = PlaybackQualityCatalog.SelectVideoQuality([120, 125, 126], 122);

        Assert.Equal(120, match.SelectedQuality);
        Assert.Equal(PlaybackQualityMatchKind.Lower, match.Kind);
        Assert.Equal(PlaybackQualityMatchKind.Unavailable, PlaybackQualityCatalog.SelectVideoQuality([125], 120).Kind);
        Assert.Equal(125, PlaybackQualityCatalog.SelectVideoQuality([120, 125], 125).SelectedQuality);
    }
}
