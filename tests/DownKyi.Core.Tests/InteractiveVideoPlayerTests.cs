using System.Text.Json;
using DownKyi.Core.BiliApi.Video;

namespace DownKyi.Core.Tests;

public sealed class InteractiveVideoPlayerTests
{
    [Fact]
    public void EmbedsEscapedChoicesAndLocalMediaReferences()
    {
        var graph = CreateGraph("</script><script>alert(1)</script>");
        var html = InteractiveVideoPlayer.CreateHtml(graph, new Dictionary<long, string>
        {
            [10] = "视频/开 场.mp4",
            [20] = "视频/结束.mp4"
        });
        Assert.Contains("%E5%BC%80%20%E5%9C%BA.mp4", html, StringComparison.Ordinal);
        Assert.DoesNotContain("</script><script>alert(1)</script>", html, StringComparison.Ordinal);
        Assert.Contains("textContent=choice.text", html, StringComparison.Ordinal);
        Assert.Contains("openNode(choice.target,true)", html, StringComparison.Ordinal);
    }

    [Fact]
    public void EmbedsSidecarsBySegmentWithoutExecutingTheirContents()
    {
        const string untrusted = "</script><script>alert(1)</script>";
        var assets = new InteractivePlayerAssets("cover.jpg", new Dictionary<long, InteractiveSegmentAssets>
        {
            [10] = new("1\n00:00:00,000 --> 00:00:01,000\n" + untrusted,
                [new InteractiveDanmaku(0.5, 1, 0xFFFFFF, untrusted)]),
            [20] = new("second segment", [])
        });
        var html = InteractiveVideoPlayer.CreateHtml(CreateGraph("go"),
            new Dictionary<long, string> { [10] = "videos/10.mp4", [20] = "videos/20.mp4" }, assets: assets);
        Assert.DoesNotContain(untrusted, html, StringComparison.Ordinal);
        html = html.Replace("\r\n", "\n", StringComparison.Ordinal);
        var start = html.IndexOf("const story =", StringComparison.Ordinal) + "const story =".Length;
        var end = html.IndexOf(";\nconst video=", start, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(html[start..end]);
        var model = json.RootElement;
        Assert.Equal("cover.jpg", model.GetProperty("cover").GetString());
        Assert.Contains(untrusted, model.GetProperty("sidecars").GetProperty("10").GetProperty("subtitle").GetString(),
            StringComparison.Ordinal);
        Assert.Equal(untrusted, model.GetProperty("sidecars").GetProperty("10").GetProperty("danmaku")[0]
            .GetProperty("text").GetString());
        Assert.Equal("second segment", model.GetProperty("sidecars").GetProperty("20").GetProperty("subtitle").GetString());
        Assert.Throws<ArgumentException>(() => InteractiveVideoPlayer.CreateHtml(CreateGraph("go"),
            new Dictionary<long, string> { [10] = "10.mp4", [20] = "20.mp4" },
            assets: assets with { CoverPath = "../outside.jpg" }));
    }

    [Theory]
    [InlineData("../outside.mp4")]
    [InlineData("https://example.com/video.mp4")]
    [InlineData("C:/video.mp4")]
    public void RejectsPathsOutsideThePlayerFolder(string path)
    {
        Assert.Throws<ArgumentException>(() => InteractiveVideoPlayer.CreateHtml(CreateGraph("go"),
            new Dictionary<long, string> { [10] = path, [20] = "ending.mp4" }));
    }

    [Fact]
    public void RejectsConditionalChoicesInsteadOfPresentingWrongStory()
    {
        var graph = CreateGraph("go", "x > 0");
        Assert.Throws<NotSupportedException>(() => InteractiveVideoPlayer.CreateHtml(graph,
            new Dictionary<long, string> { [10] = "start.mp4", [20] = "ending.mp4" }));
    }

    [Fact]
    public void FullscreenPlayerContainsMediaAndBothChoiceSurfaces()
    {
        var html = InteractiveVideoPlayer.CreateHtml(CreateGraph("go"),
            new Dictionary<long, string> { [10] = "start.mp4", [20] = "ending.mp4" });
        var start = html.IndexOf("<div id=\"player\">", StringComparison.Ordinal);
        var end = html.IndexOf("<button id=\"resume\"", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var player = html[start..end];
        Assert.Contains("controlslist=\"nofullscreen\"", player, StringComparison.Ordinal);
        Assert.Contains("id=\"panorama\"", player, StringComparison.Ordinal);
        Assert.Contains("id=\"overlay\"", player, StringComparison.Ordinal);
        Assert.Contains("id=\"choices\"", player, StringComparison.Ordinal);
        Assert.Contains("player.requestFullscreen()", html, StringComparison.Ordinal);
    }

    [Fact]
    public void PositionedChoicesKeepTheirLocationAndDestination()
    {
        var graph = new InteractiveVideoGraph(1, 1, new Dictionary<long, InteractiveVideoNode>
        {
            [1] = new(1, 10, "start", false,
                [new InteractiveVideoQuestion(2, -1, 1,
                    [new InteractiveVideoChoice(2, 20, "go", "", "", false, false, 480, 270)], 1920, 1080)], false),
            [2] = new(2, 20, "end", true, [], false)
        });
        var html = InteractiveVideoPlayer.CreateHtml(graph, new Dictionary<long, string>
        { [10] = "start.mp4", [20] = "ending.mp4" });
        Assert.Contains("\"x\":25,\"y\":25", html, StringComparison.Ordinal);
        Assert.Contains("overlay.append(button)", html, StringComparison.Ordinal);
        Assert.Contains("choices.append(choiceButton(choice))", html, StringComparison.Ordinal);
    }

    [Fact]
    public void PositionedChoicesWithoutDimensionsAreRejected()
    {
        var graph = new InteractiveVideoGraph(1, 1, new Dictionary<long, InteractiveVideoNode>
        {
            [1] = new(1, 10, "start", false,
                [new InteractiveVideoQuestion(2, -1, 1,
                    [new InteractiveVideoChoice(2, 20, "go", "", "", false, false, 10, 10)])], false),
            [2] = new(2, 20, "end", true, [], false)
        });
        Assert.Throws<NotSupportedException>(() => InteractiveVideoPlayer.CreateHtml(graph,
            new Dictionary<long, string> { [10] = "start.mp4", [20] = "ending.mp4" }));
    }

    [Fact]
    public void CompilesVariablesConditionsActionsAndTimedDefault()
    {
        var variables = new[] { new InteractiveVideoVariable("$score", 0, 1, true, "score", 0) };
        var graph = new InteractiveVideoGraph(1, 1, new Dictionary<long, InteractiveVideoNode>
        {
            [1] = new(1, 10, "start", false,
                [new InteractiveVideoQuestion(1, 3000, 1,
                    [new InteractiveVideoChoice(2, 20, "go", "$score < 2 && ($score + 1) == 1", "$score=$score+1", false, true)])], true, variables),
            [2] = new(2, 20, "end", true, [], true, variables)
        });
        var html = InteractiveVideoPlayer.CreateHtml(graph, new Dictionary<long, string>
        { [10] = "start.mp4", [20] = "ending.mp4" });
        Assert.Contains("\"isDefault\":true", html, StringComparison.Ordinal);
        Assert.Contains("\"duration\":3000", html, StringComparison.Ordinal);
        Assert.Contains("\"$score\",\"=\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("eval(", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("$score > 0; alert(1)")]
    [InlineData("$unknown > 0")]
    [InlineData("$score.constructor")]
    public void RejectsUnknownOrUnsafeExpressions(string condition)
    {
        var variables = new[] { new InteractiveVideoVariable("$score", 0, 1, false, "", 0) };
        var graph = new InteractiveVideoGraph(1, 1, new Dictionary<long, InteractiveVideoNode>
        {
            [1] = new(1, 10, "start", false,
                [new InteractiveVideoQuestion(1, -1, 1,
                    [new InteractiveVideoChoice(2, 20, "go", condition, "", false, false)])], true, variables),
            [2] = new(2, 20, "end", true, [], true, variables)
        });
        Assert.Throws<NotSupportedException>(() => InteractiveVideoPlayer.CreateHtml(graph,
            new Dictionary<long, string> { [10] = "start.mp4", [20] = "ending.mp4" }));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void TimedQuestionOnlyAutoSelectsAnEligibleDefault(int pause)
    {
        var graph = new InteractiveVideoGraph(1, 1, new Dictionary<long, InteractiveVideoNode>
        {
            [1] = new(1, 10, "start", false,
                [new InteractiveVideoQuestion(1, 1000, pause,
                    [new InteractiveVideoChoice(2, 20, "blocked", "0", "", false, true),
                     new InteractiveVideoChoice(3, 20, "manual", "", "", false, false)], StartTimeR: 1000)], false),
            [2] = new(2, 20, "blocked", true, [], false),
            [3] = new(3, 20, "manual", true, [], false)
        });
        var html = InteractiveVideoPlayer.CreateHtml(graph,
            new Dictionary<long, string> { [10] = "start.mp4", [20] = "ending.mp4" });
        Assert.Contains("visible.find(choice=>choice.isDefault)", html, StringComparison.Ordinal);
        Assert.Contains(pause == 1 ? "if(timedDefault&&current.pause)" : "if(timedDefault&&!current.pause)",
            html, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsTimedQuestionWithoutDefault()
    {
        var graph = new InteractiveVideoGraph(1, 1, new Dictionary<long, InteractiveVideoNode>
        {
            [1] = new(1, 10, "start", false,
                [new InteractiveVideoQuestion(1, 1000, 1,
                    [new InteractiveVideoChoice(2, 20, "go", "", "", false, false)])], false),
            [2] = new(2, 20, "end", true, [], false)
        });
        Assert.Throws<NotSupportedException>(() => InteractiveVideoPlayer.CreateHtml(graph,
            new Dictionary<long, string> { [10] = "start.mp4", [20] = "ending.mp4" }));
    }

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, true)]
    public void PreservesStoryRestrictions(bool noBacktracking, bool noTutorial, bool allowBacktracking, bool allowProgress)
    {
        var original = CreateGraph("go");
        var nodes = original.Nodes.ToDictionary(pair => pair.Key, pair => pair.Value);
        nodes[2] = nodes[2] with { NoBacktracking = noBacktracking, NoTutorial = noTutorial };
        var html = InteractiveVideoPlayer.CreateHtml(original with { Nodes = nodes },
            new Dictionary<long, string> { [10] = "start.mp4", [20] = "ending.mp4" });
        Assert.Contains($"\"allowBacktracking\":{(allowBacktracking ? "true" : "false")}", html, StringComparison.Ordinal);
        Assert.Contains($"\"allowProgress\":{(allowProgress ? "true" : "false")}", html, StringComparison.Ordinal);
    }

    private static InteractiveVideoGraph CreateGraph(string text, string condition = "") => new(
        1, 1, new Dictionary<long, InteractiveVideoNode>
        {
            [1] = new(1, 10, "start", false,
                [new InteractiveVideoQuestion(1, -1, 1,
                    [new InteractiveVideoChoice(2, 20, text, condition, "", false, false)])], false),
            [2] = new(2, 20, "end", true, [], false)
        });
}
