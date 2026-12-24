using DownKyi.Application.Bilibili;
using DownKyi.Core.BiliApi;
using DownKyi.Core.BiliApi.Video;
using DownKyi.Core.BiliApi.VideoStream.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.Tests;

public sealed class InteractiveVideoGraphTests
{
    [Fact]
    public async Task TraversesNodesWithSharedMediaAndCycles()
    {
        var requests = new List<string>();
        IBilibiliApiClient client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request.RequestAddress);
            return Task.FromResult(request.RequestAddress switch
            {
                var url when url.Contains("edge_id=2", StringComparison.Ordinal) =>
                    """{"code":0,"data":{"edge_id":2,"title":"second","is_leaf":0,"edges":{"questions":[{"type":1,"duration":-1,"choices":[{"id":1,"cid":10,"option":"back"}]}]}}}""",
                var url when url.Contains("edge_id=3", StringComparison.Ordinal) =>
                    """{"code":0,"data":{"edge_id":3,"title":"ending","is_leaf":1}}""",
                _ => """{"code":0,"data":{"edge_id":1,"title":"start","is_leaf":0,"no_backtracking":1,"no_tutorial":1,"edges":{"questions":[{"type":1,"duration":-1,"choices":[{"id":2,"cid":20,"option":"left"},{"id":3,"cid":20,"option":"right"}]}]}}}"""
            });
        });

        var graph = await client.GetInteractiveVideoGraphAsync("BVtest", 123, 10,
            TestContext.Current.CancellationToken);

        Assert.Equal(1, graph.StartEdgeId);
        Assert.True(graph.Nodes[1].NoBacktracking);
        Assert.True(graph.Nodes[1].NoTutorial);
        Assert.Equal(3, graph.Nodes.Count);
        Assert.Equal(3, requests.Count);
        Assert.Equal(20, graph.Nodes[2].Cid);
        Assert.Equal(20, graph.Nodes[3].Cid);
        Assert.Equal("back", graph.Nodes[2].Questions[0].Choices[0].Text);
        Assert.True(graph.Nodes[3].IsLeaf);
    }

    [Fact]
    public async Task RejectsConflictingNodeMedia()
    {
        IBilibiliApiClient client = new StubBilibiliApiClient((_, _) => Task.FromResult(
            """{"code":0,"data":{"edge_id":1,"is_leaf":0,"edges":{"questions":[{"choices":[{"id":2,"cid":20},{"id":2,"cid":30}]}]}}}"""));
        await Assert.ThrowsAsync<BilibiliApiResponseException>(() =>
            client.GetInteractiveVideoGraphAsync("BVtest", 1, 10, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task PreservesUnsupportedChoiceConditionsForCaller()
    {
        IBilibiliApiClient client = new StubBilibiliApiClient((request, _) => Task.FromResult(
            request.RequestAddress.Contains("edge_id=2", StringComparison.Ordinal)
                ? """{"code":0,"data":{"edge_id":2,"is_leaf":1}}"""
                : """{"code":0,"data":{"edge_id":1,"is_leaf":0,"hidden_vars":[{"id_v2":"$x","value":3,"type":1,"is_show":1,"name":"score","skip_overwrite":0}],"edges":{"dimension":{"width":1920,"height":1080},"questions":[{"type":2,"duration":1000,"start_time_r":300,"pause_video":1,"choices":[{"id":2,"cid":20,"x":480,"y":270,"option":"go","condition":"x > 0","native_action":"x=1","is_hidden":1,"is_default":1}]}]}}}"""));
        var graph = await client.GetInteractiveVideoGraphAsync("BVtest", 1, 10,
            TestContext.Current.CancellationToken);
        var question = Assert.Single(graph.Nodes[1].Questions);
        var choice = Assert.Single(question.Choices);
        Assert.True(graph.Nodes[1].HasHiddenVariables);
        var variable = Assert.Single(graph.Nodes[1].Variables!);
        Assert.Equal("$x", variable.Id);
        Assert.Equal(3, variable.Value);
        Assert.Equal(1, variable.Type);
        Assert.True(variable.IsShown);
        Assert.Equal("x > 0", choice.Condition);
        Assert.Equal("x=1", choice.NativeAction);
        Assert.True(choice.IsHidden);
        Assert.True(choice.IsDefault);
        Assert.Equal(1000, question.Duration);
        Assert.Equal(300, question.StartTimeR);
        Assert.Equal(1920, question.Width);
        Assert.Equal(1080, question.Height);
        Assert.Equal(480, choice.X);
        Assert.Equal(270, choice.Y);
    }

    [Fact]
    public void PlayerPayloadRetainsGraphVersion()
    {
        var player = JsonConvert.DeserializeObject<PlayerV2>("""{"interaction":{"graph_version":123}}""");
        Assert.Equal(123, player?.Interaction?.GraphVersion);
    }
}
