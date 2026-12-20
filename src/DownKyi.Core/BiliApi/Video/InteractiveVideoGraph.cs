using System.Globalization;
using DownKyi.Application.Bilibili;
using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.Video;

public sealed record InteractiveVideoGraph(
    long GraphVersion,
    long StartEdgeId,
    IReadOnlyDictionary<long, InteractiveVideoNode> Nodes);

public sealed record InteractiveVideoNode(
    long EdgeId,
    long Cid,
    string Title,
    bool IsLeaf,
    IReadOnlyList<InteractiveVideoQuestion> Questions,
    bool HasHiddenVariables,
    IReadOnlyList<InteractiveVideoVariable>? Variables = null,
    bool NoBacktracking = false,
    bool NoTutorial = false);

public sealed record InteractiveVideoVariable(
    string Id,
    double Value,
    int Type,
    bool IsShown,
    string Name,
    int SkipOverwrite);

public sealed record InteractiveVideoQuestion(
    int Type,
    long Duration,
    int PauseVideo,
    IReadOnlyList<InteractiveVideoChoice> Choices,
    int Width = 0,
    int Height = 0,
    long StartTimeR = 0);

public sealed record InteractiveVideoChoice(
    long EdgeId,
    long Cid,
    string Text,
    string Condition,
    string NativeAction,
    bool IsHidden,
    bool IsDefault,
    double? X = null,
    double? Y = null);

public static class InteractiveVideoGraphApi
{
    private const int MaximumNodes = 2000;

    public static async Task<InteractiveVideoGraph> GetInteractiveVideoGraphAsync(
        this IBilibiliApiClient client,
        string bvid,
        long graphVersion,
        long initialCid,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(bvid);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(graphVersion);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(initialCid);

        var pending = new Queue<(long EdgeId, long Cid)>();
        var scheduled = new Dictionary<long, long>();
        var nodes = new Dictionary<long, InteractiveVideoNode>();
        var root = await GetNodeAsync(client, bvid, graphVersion, null, initialCid, cancellationToken)
            .ConfigureAwait(false);
        pending.Enqueue((root.EdgeId, initialCid));
        scheduled.Add(root.EdgeId, initialCid);

        while (pending.TryDequeue(out var item))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var node = item.EdgeId == root.EdgeId
                ? root
                : await GetNodeAsync(client, bvid, graphVersion, item.EdgeId, item.Cid, cancellationToken)
                    .ConfigureAwait(false);
            if (node.EdgeId != item.EdgeId || node.Cid != item.Cid)
            {
                throw new BilibiliApiResponseException(nameof(GetInteractiveVideoGraphAsync),
                    "The interactive graph contained conflicting node identifiers.");
            }

            nodes.Add(node.EdgeId, node);
            foreach (var choice in node.Questions.SelectMany(question => question.Choices))
            {
                if (scheduled.TryGetValue(choice.EdgeId, out var existingCid))
                {
                    if (existingCid != choice.Cid)
                    {
                        throw new BilibiliApiResponseException(nameof(GetInteractiveVideoGraphAsync),
                            "An interactive node pointed to conflicting media identifiers.");
                    }
                    continue;
                }

                if (scheduled.Count >= MaximumNodes)
                {
                    throw new BilibiliApiResponseException(nameof(GetInteractiveVideoGraphAsync),
                        "The interactive graph exceeded the node limit.");
                }

                scheduled.Add(choice.EdgeId, choice.Cid);
                pending.Enqueue((choice.EdgeId, choice.Cid));
            }
        }

        return new InteractiveVideoGraph(graphVersion, root.EdgeId, nodes);
    }

    private static async Task<InteractiveVideoNode> GetNodeAsync(
        IBilibiliApiClient client,
        string bvid,
        long graphVersion,
        long? edgeId,
        long cid,
        CancellationToken cancellationToken)
    {
        var query = $"bvid={Uri.EscapeDataString(bvid)}&graph_version={graphVersion.ToString(CultureInfo.InvariantCulture)}";
        if (edgeId.HasValue)
        {
            query += $"&edge_id={edgeId.Value.ToString(CultureInfo.InvariantCulture)}";
        }

        var response = await BiliApiRequest.RequestJsonAsync<InteractiveEdgeResponse>(
            client, $"https://api.bilibili.com/x/stein/edgeinfo_v2?{query}",
            "https://www.bilibili.com", nameof(GetInteractiveVideoGraphAsync), "InteractiveVideoGraph",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var data = BiliApiRequest.RequirePayload(response.Data);
        if (data.EdgeId <= 0 || data.IsLeaf is not (0 or 1))
        {
            throw new BilibiliApiResponseException(nameof(GetInteractiveVideoGraphAsync),
                "The interactive graph response did not contain a valid node.");
        }

        var questions = (data.Edges?.Questions ?? []).Select(question =>
            new InteractiveVideoQuestion(question.Type, question.Duration, question.PauseVideo,
                (question.Choices ?? []).Select(choice =>
                {
                    if (choice.Id <= 0 || choice.Cid <= 0)
                    {
                        throw new BilibiliApiResponseException(nameof(GetInteractiveVideoGraphAsync),
                            "An interactive choice did not contain a valid destination.");
                    }
                    return new InteractiveVideoChoice(choice.Id, choice.Cid, choice.Option ?? string.Empty,
                        choice.Condition ?? string.Empty, choice.NativeAction ?? string.Empty,
                        choice.IsHidden == 1, choice.IsDefault == 1, choice.X, choice.Y);
                }).ToArray(), data.Edges?.Dimension?.Width ?? 0, data.Edges?.Dimension?.Height ?? 0,
                question.StartTimeR)).ToArray();
        if (data.IsLeaf == 0 && questions.All(question => question.Choices.Count == 0))
        {
            throw new BilibiliApiResponseException(nameof(GetInteractiveVideoGraphAsync),
                "A non-terminal interactive node contained no choices.");
        }

        var variables = (data.HiddenVars ?? []).Select(variable => new InteractiveVideoVariable(
            variable.IdV2 ?? string.Empty, variable.Value, variable.Type, variable.IsShow == 1,
            variable.Name ?? string.Empty, variable.SkipOverwrite)).ToArray();
        return new InteractiveVideoNode(data.EdgeId, cid, data.Title ?? string.Empty,
            data.IsLeaf == 1, questions, variables.Length > 0, variables,
            data.NoBacktracking == 1, data.NoTutorial == 1);
    }

    private sealed class InteractiveEdgeResponse
    {
        [JsonProperty("data")] public InteractiveEdgeData? Data { get; set; }
    }

    private sealed class InteractiveEdgeData
    {
        [JsonProperty("edge_id")] public long EdgeId { get; set; }
        [JsonProperty("title")] public string? Title { get; set; }
        [JsonProperty("is_leaf")] public int? IsLeaf { get; set; }
        [JsonProperty("edges")] public InteractiveEdges? Edges { get; set; }
        [JsonProperty("hidden_vars")] public List<InteractiveVariable>? HiddenVars { get; set; }
        [JsonProperty("no_backtracking")] public int NoBacktracking { get; set; }
        [JsonProperty("no_tutorial")] public int NoTutorial { get; set; }
    }

    private sealed class InteractiveVariable
    {
        [JsonProperty("id_v2")] public string? IdV2 { get; set; }
        [JsonProperty("value")] public double Value { get; set; }
        [JsonProperty("type")] public int Type { get; set; }
        [JsonProperty("is_show")] public int IsShow { get; set; }
        [JsonProperty("name")] public string? Name { get; set; }
        [JsonProperty("skip_overwrite")] public int SkipOverwrite { get; set; }
    }

    private sealed class InteractiveEdges
    {
        [JsonProperty("questions")] public List<InteractiveQuestion>? Questions { get; set; }
        [JsonProperty("dimension")] public InteractiveDimension? Dimension { get; set; }
    }

    private sealed class InteractiveDimension
    {
        [JsonProperty("width")] public int Width { get; set; }
        [JsonProperty("height")] public int Height { get; set; }
    }

    private sealed class InteractiveQuestion
    {
        [JsonProperty("type")] public int Type { get; set; }
        [JsonProperty("duration")] public long Duration { get; set; }
        [JsonProperty("pause_video")] public int PauseVideo { get; set; }
        [JsonProperty("start_time_r")] public long StartTimeR { get; set; }
        [JsonProperty("choices")] public List<InteractiveChoice>? Choices { get; set; }
    }

    private sealed class InteractiveChoice
    {
        [JsonProperty("id")] public long Id { get; set; }
        [JsonProperty("cid")] public long Cid { get; set; }
        [JsonProperty("option")] public string? Option { get; set; }
        [JsonProperty("condition")] public string? Condition { get; set; }
        [JsonProperty("native_action")] public string? NativeAction { get; set; }
        [JsonProperty("is_hidden")] public int IsHidden { get; set; }
        [JsonProperty("is_default")] public int IsDefault { get; set; }
        [JsonProperty("x")] public double? X { get; set; }
        [JsonProperty("y")] public double? Y { get; set; }
    }
}
