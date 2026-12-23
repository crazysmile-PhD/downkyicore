using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace DownKyi.Services.Download;

internal enum DownloadActionKind
{
    Media,
    Subtitle,
    Danmaku,
    Cover
}

internal static class DownloadActionResultEvaluator
{
    public static ImmutableDictionary<DownloadActionKind, DownloadActionResultStatus> Evaluate(DownloadExecutionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var results = ImmutableDictionary.CreateBuilder<DownloadActionKind, DownloadActionResultStatus>();

        Add(DownloadActionKind.Media, context.NeedsMedia, DownloadActionResultStatus.Failed);
        Add(DownloadActionKind.Danmaku, context.NeedsDanmaku, DownloadActionResultStatus.Failed);
        Add(DownloadActionKind.Subtitle, context.NeedsSubtitle, DownloadActionResultStatus.NoResource);
        Add(DownloadActionKind.Cover, context.NeedsCover, DownloadActionResultStatus.NoResource);
        return results.ToImmutable();

        void Add(DownloadActionKind action, bool requested, DownloadActionResultStatus unavailable)
        {
            if (requested)
            {
                results.Add(action, HasOutput(context, action) ? DownloadActionResultStatus.Succeeded : unavailable);
            }
        }
    }

    public static bool HasOutput(DownloadExecutionContext context, DownloadActionKind action) =>
        action switch
        {
            DownloadActionKind.Media => context.HasUsablePublishedMedia()
                                        || context.MediaSucceeded && DownloadFileIntegrity.Check(context.OutputMedia).IsUsable,
            DownloadActionKind.Danmaku => DownloadOutputLayout.GetDanmakuOutputPaths(
                    context.WorkingBasePath,
                    context.Input.DanmakuSettings.OutputFormat)
                .All(output => context.HasPublished(DownloadArtifactIdentity.GetDanmakuTransferKey(output.Kind))
                               || DownloadFileIntegrity.Check(output.File).IsUsable),
            DownloadActionKind.Subtitle => HasUsableSubtitle(context),
            DownloadActionKind.Cover => context.HasPublished("cover")
                                        || context.HasPublished("page-cover")
                                        || DownloadFileIntegrity.Check(context.CoverFile).IsUsable
                                        || DownloadFileIntegrity.Check(context.PageCoverFile).IsUsable,
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };

    private static bool HasUsableSubtitle(DownloadExecutionContext context) =>
        context.PublishedArtifacts.Any(artifact =>
            artifact.Key.StartsWith("subtitle:", StringComparison.Ordinal)
            && DownloadFileIntegrity.Check(artifact.Value).IsUsable)
        || context.SubtitleFiles?.Any(file => DownloadFileIntegrity.Check(file).IsUsable) == true;
}

internal enum DownloadActionResultStatus
{
    Succeeded,
    NoResource,
    Failed
}

internal sealed record DownloadActionExecutionSummary(
    ImmutableDictionary<DownloadActionKind, DownloadActionResultStatus> Results,
    ImmutableArray<KeyValuePair<string, string>> PendingArtifacts)
{
    public bool HasUsableOutput(DownloadExecutionContext context) =>
        Results.Any(result => result.Value == DownloadActionResultStatus.Succeeded
                              && DownloadActionResultEvaluator.HasOutput(context, result.Key));
}
