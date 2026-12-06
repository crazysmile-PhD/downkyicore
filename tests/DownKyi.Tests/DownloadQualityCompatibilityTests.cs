using DownKyi.Core.BiliApi.BiliUtils;
using DownKyi.Core.BiliApi.VideoStream.Models;
using DownKyi.Domain.Downloads;
using DownKyi.Presentation;
using DownKyi.Services.Download;

namespace DownKyi.Tests;

public sealed class DownloadQualityCompatibilityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OfferedVideoQualitiesCanSupplyRequestedAudio(bool separateAudio)
    {
        var selected = new VideoQuality
        {
            Quality = 80,
            QualityFormat = "1080P",
            IsDurl = true,
            SelectedVideoCodec = "H.264/AVC"
        };
        var page = new VideoPage
        {
            PlaybackAvailability = new PlayUrlAvailability(
                [new(80, 7, PlayUrlStreamKind.Durl, "1080P"), new(64, 7, PlayUrlStreamKind.Dash, "720P")],
                separateAudio ? [30280] : []),
            AudioQualityFormat = separateAudio ? "高质量" : string.Empty
        };
        page.SetAutomaticVideoQuality(selected, new PlaybackQualityMatch(127, 80, PlaybackQualityMatchKind.Lower));
        var prepared = PreparedDownloadPage.Create(page, new VideoInfoView());
        var requested = DownloadContentSelection.None with { Video = true, Audio = true };
        var conflict = Assert.IsType<DownloadContentConflict>(DownloadContentConflict.Find(
            requested, prepared.AvailableMedia, prepared.QualitySubstitutions));
        var prompt = DownloadQualityChoices.CreatePrompt("page", conflict, prepared, 7);

        var offered = Assert.IsAssignableFrom<IReadOnlyList<VideoQuality>>(prompt.VideoOptions);
        Assert.Contains(offered, option => option.IsDurl);
        Assert.Equal(separateAudio, offered.Any(option => !option.IsDurl));
        foreach (var option in offered)
        {
            var choice = new DownloadQualityChoice(0, option, separateAudio ? 30280 : null);
            var applied = DownloadQualityChoices.Apply(prepared, prompt, choice);
            Assert.True(applied.AvailableMedia.Supports(requested));
        }
    }
}
