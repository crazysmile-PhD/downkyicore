using DownKyi.Core.BiliApi.VideoStream;
using DownKyi.Core.BiliApi.VideoStream.Models;

namespace DownKyi.Core.Tests;

public sealed class PlaybackDiscoveryExactQualityTests
{
    [Fact]
    public void ExactSelectionRequestsSupplementWhenOnlyHigherQualityWasObserved()
    {
        var availability = new PlayUrlAvailability(
            [new PlayUrlVideoAvailability(127, 7, PlayUrlStreamKind.Dash, "8K")], [30251]);
        var request = new PlaybackDiscoveryRequest(80, 31251, true, true) { RequireExactMatch = true };

        Assert.True(request.NeedsApiSupplement(availability));
        Assert.False((request with { PreferredVideoQuality = 127 }).NeedsApiSupplement(availability));
    }
}
