using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using DownKyi.Services.Download;

namespace DownKyi.Tests;

public sealed class DownloadFileIntegrityTests : IDisposable
{
    private readonly string _directory;

    public DownloadFileIntegrityTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"downkyi-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
    }

    [Fact]
    public void IsUsableRejectsEmptyFile()
    {
        var file = CreateFile("empty.mp4", Array.Empty<byte>());

        Assert.False(DownloadFileIntegrity.IsUsable(file));
    }

    [Theory]
    [InlineData("<!DOCTYPE html><html><body>blocked</body></html>")]
    [InlineData("<html><body>blocked</body></html>")]
    [InlineData("{\"code\":-403,\"message\":\"forbidden\"}")]
    [InlineData("{\"error\":\"forbidden\"}")]
    public void IsUsableRejectsErrorPayloads(string payload)
    {
        var file = CreateFile("error.mp4", payload);

        Assert.False(DownloadFileIntegrity.IsUsable(file));
    }

    [Fact]
    public void IsUsableRejectsBuiltinCheckpointSidecar()
    {
        var file = CreateFile("video.mp4", new byte[] { 0, 1, 2, 3 });
        File.WriteAllText($"{file}.download", "unfinished");

        Assert.False(DownloadFileIntegrity.IsUsable(file));
    }

    [Fact]
    public void IsUsableRejectsIncompleteExpectedLength()
    {
        var file = CreateFile("short.mp4", new byte[] { 0, 1, 2, 3 });

        Assert.False(DownloadFileIntegrity.IsUsable(file, expectedBytes: 8, receivedBytes: 4));
    }

    [Fact]
    public void IsUsableRejectsOversizedExpectedLength()
    {
        var file = CreateFile("long.mp4", new byte[] { 0, 1, 2, 3, 4 });

        Assert.False(DownloadFileIntegrity.IsUsable(file, expectedBytes: 4, receivedBytes: 4));
    }

    [Fact]
    public void IsUsableAcceptsNonEmptyMediaLikeFile()
    {
        var file = CreateFile("video.mp4", new byte[] { 0, 1, 2, 3 });

        Assert.True(DownloadFileIntegrity.IsUsable(file, expectedBytes: 4, receivedBytes: 4));
    }

    [Theory]
    [InlineData("<i/>", "")]
    [InlineData("<?xml version=\"1.0\"?><i><d p=\"0,1,25\">测试 &amp; text</d></i>", "")]
    [InlineData("<!--before--><?fixture ok?><i/><!--after-->", "")]
    [InlineData("<i><![CDATA[<test>]]></i>", "")]
    [InlineData("<i xmlns=\"urn:fixture\"/>", "urn:fixture")]
    [InlineData("<x:i xmlns:x=\"urn:fixture\"/>", "urn:fixture")]
    public void CheckXmlAcceptsCompleteDocumentsWithTheExpectedExpandedRoot(
        string xml,
        string rootNamespace)
    {
        var file = CreateFile("valid.xml", xml);

        var result = DownloadFileIntegrity.CheckXml(file, XName.Get("i", rootNamespace), cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.IsUsable, result.Reason);
        Assert.Null(result.Reason);
    }

    [Theory]
    [InlineData("<other/>")]
    [InlineData("<I/>")]
    [InlineData("<i xmlns=\"urn:unexpected\"/>")]
    public void CheckXmlRejectsAnUnexpectedRootNameOrNamespace(string xml)
    {
        var file = CreateFile("wrong-root.xml", xml);

        var result = DownloadFileIntegrity.CheckXml(file, "i", cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.IsUsable);
        Assert.Equal("XML file has an unexpected root element.", result.Reason);
    }

    [Theory]
    [InlineData("<i><d>unfinished")]
    [InlineData("<i><d></i>")]
    [InlineData("<i/>broken")]
    [InlineData("<other/>broken")]
    [InlineData("<i/><i/>")]
    [InlineData(" \r\n ")]
    [InlineData("<!--empty-->")]
    [InlineData("<!--before--><!DOCTYPE i [<!ENTITY x 'text'>]><i>&x;</i>")]
    [InlineData("<!--before--><!DOCTYPE i SYSTEM 'https://example.invalid/unused'><i/>")]
    [InlineData("<i>&missing;</i>")]
    [InlineData("<i>\u0001</i>")]
    [InlineData("<i p=\"a\" p=\"b\"/>")]
    [InlineData("<i><d p=\"&#x1;\"/></i>")]
    public void CheckXmlRejectsMalformedContentAnywhereInTheDocument(string xml)
    {
        var file = CreateFile("malformed.xml", xml);

        var result = DownloadFileIntegrity.CheckXml(file, "i", cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.IsUsable);
        Assert.Equal("XML file is malformed.", result.Reason);
    }

    [Fact]
    public void CheckXmlPreservesTheBasicIntegrityFailure()
    {
        var file = CreateFile("unfinished.xml", "<i/>");
        File.WriteAllText($"{file}.download", "unfinished");

        Assert.Equal(DownloadFileIntegrity.Check(file), DownloadFileIntegrity.CheckXml(file, "i", cancellationToken: TestContext.Current.CancellationToken));
        var missing = Path.Combine(_directory, "missing.xml");
        Assert.Equal(DownloadFileIntegrity.Check(missing), DownloadFileIntegrity.CheckXml(missing, "i", cancellationToken: TestContext.Current.CancellationToken));
        var empty = CreateFile("empty.xml", string.Empty);
        Assert.Equal(DownloadFileIntegrity.Check(empty), DownloadFileIntegrity.CheckXml(empty, "i", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void CheckXmlHonorsCancellation()
    {
        var file = CreateFile("canceled.xml", "<i/>");
        using var source = new CancellationTokenSource();
        source.Cancel();
        var error = Assert.Throws<OperationCanceledException>(() =>
            DownloadFileIntegrity.CheckXml(file, "i", cancellationToken: source.Token));
        Assert.Equal(source.Token, error.CancellationToken);
    }

    [Fact]
    public void CheckXmlValidatesALargeDocumentThroughItsTailWithoutMaterializingItsTree()
    {
        var file = Path.Combine(_directory, "large.xml");
        using (var writer = XmlWriter.Create(file))
        {
            writer.WriteStartElement("i");
            for (var index = 0; index < 20_000; index++)
            {
                writer.WriteStartElement("d");
                writer.WriteAttributeString("p", index.ToString(CultureInfo.InvariantCulture));
                writer.WriteString("synthetic danmaku content");
                writer.WriteEndElement();
            }

            writer.WriteEndElement();
        }

        DownloadFileIntegrity.CheckXml(file, "i", cancellationToken: TestContext.Current.CancellationToken);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = DownloadFileIntegrity.CheckXml(file, "i", cancellationToken: TestContext.Current.CancellationToken);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(result.IsUsable, result.Reason);
        Assert.True(allocated < 1024 * 1024, $"XML validation allocated {allocated} bytes.");

        File.AppendAllText(file, "<second-root/>");
        var invalidTail = DownloadFileIntegrity.CheckXml(file, "i", cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(invalidTail.IsUsable);
        Assert.Equal("XML file is malformed.", invalidTail.Reason);
    }

    private string CreateFile(string name, string content)
    {
        var file = Path.Combine(_directory, name);
        File.WriteAllText(file, content);
        return file;
    }

    private string CreateFile(string name, byte[] content)
    {
        var file = Path.Combine(_directory, name);
        File.WriteAllBytes(file, content);
        return file;
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
