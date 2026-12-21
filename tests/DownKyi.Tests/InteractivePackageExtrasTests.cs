using System.Xml;
using DownKyi.Services.Download;

namespace DownKyi.Tests;

public sealed class InteractivePackageExtrasTests
{
    [Fact]
    public async Task DanmakuRetainsTextAndOrdersSupportedCommentsByTime()
    {
        var file = Path.Combine(Path.GetTempPath(), $"downkyi-danmaku-{Guid.NewGuid():N}.xml");
        try
        {
            await File.WriteAllTextAsync(file, """
                <i><d p="3.500,5,25,255">later</d><d p="1.000,1,25,16777215">&lt;script&gt;first&lt;/script&gt;</d><d p="2,7,25,0">advanced</d></i>
                """, TestContext.Current.CancellationToken);
            var entries = await InteractivePackageExtras.ReadDanmakuAsync(file, TestContext.Current.CancellationToken);
            Assert.Equal(2, entries.Count);
            Assert.Equal((1d, 1, 0xFFFFFF, "<script>first</script>"),
                (entries[0].Time, entries[0].Mode, entries[0].Color, entries[0].Text));
            Assert.Equal((3.5d, 5, 255, "later"),
                (entries[1].Time, entries[1].Mode, entries[1].Color, entries[1].Text));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task DanmakuParserRejectsDocumentTypeDeclarations()
    {
        var file = Path.Combine(Path.GetTempPath(), $"downkyi-danmaku-{Guid.NewGuid():N}.xml");
        try
        {
            await File.WriteAllTextAsync(file, "<!DOCTYPE i [<!ENTITY x 'unsafe'>]><i>&x;</i>",
                TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<XmlException>(() => InteractivePackageExtras.ReadDanmakuAsync(
                file, TestContext.Current.CancellationToken));
        }
        finally
        {
            File.Delete(file);
        }
    }
}
