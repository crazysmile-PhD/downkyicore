using DownKyi.Core.BiliApi.DanmakuApi.Models;
using DownKyi.Core.BiliApi.Video;

namespace DownKyi.Tests;

public sealed class InteractivePackageExtrasTests
{
    [Fact]
    public void PlayerUsesFilteredCommentsAndKeepsOnlySupportedModes()
    {
        var entries = InteractiveDanmaku.FromComments(
        [
            new BiliDanmaku { Progress = 1000, Mode = 1, Color = 0xFFFFFF, Content = "<script>first</script>" },
            new BiliDanmaku { Progress = 2000, Mode = 7, Content = "advanced" },
            new BiliDanmaku { Progress = 3500, Mode = 5, Color = 255, Content = "later" },
            new BiliDanmaku { Progress = -1, Mode = 1 },
            new BiliDanmaku { Progress = 1000, Mode = 1, Color = 0x1000000 }
        ]);

        Assert.Equal([new InteractiveDanmaku(1, 1, 0xFFFFFF, "<script>first</script>"),
            new InteractiveDanmaku(3.5, 5, 255, "later")], entries);
    }
}
