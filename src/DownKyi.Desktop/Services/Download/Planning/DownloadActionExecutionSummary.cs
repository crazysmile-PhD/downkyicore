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

internal enum DownloadActionResultStatus
{
    Succeeded,
    NoResource
}

internal sealed record ValidatedDownloadArtifact(string Key, string Path, bool AlreadyPublished)
{
    public DownloadActionKind? Action => Key switch
    {
        "media" or DownloadArtifactIdentity.InteractivePackageKey => DownloadActionKind.Media,
        DownloadArtifactIdentity.DanmakuAssTransferKey or DownloadArtifactIdentity.DanmakuXmlTransferKey =>
            DownloadActionKind.Danmaku,
        DownloadArtifactIdentity.MainCoverTransferKey or DownloadArtifactIdentity.PageCoverTransferKey =>
            DownloadActionKind.Cover,
        _ when Key.StartsWith("subtitle:", StringComparison.Ordinal) => DownloadActionKind.Subtitle,
        _ => null
    };
}

internal sealed record DownloadActionExecutionSummary(
    ImmutableDictionary<DownloadActionKind, DownloadActionResultStatus> Results,
    ImmutableArray<ValidatedDownloadArtifact> Artifacts)
{
    public static DownloadActionExecutionSummary InteractivePackage(string path, bool alreadyPublished) =>
        new(ImmutableDictionary<DownloadActionKind, DownloadActionResultStatus>.Empty
                .Add(DownloadActionKind.Media, DownloadActionResultStatus.Succeeded),
            [new ValidatedDownloadArtifact(DownloadArtifactIdentity.InteractivePackageKey, path, alreadyPublished)]);

    public IEnumerable<ValidatedDownloadArtifact> PendingArtifacts =>
        Artifacts.Where(artifact => !artifact.AlreadyPublished);

    public bool HasUsableOutput(DownloadExecutionContext context) =>
        Results.Any(result => result.Value == DownloadActionResultStatus.Succeeded &&
            Artifacts.Where(artifact => artifact.Action == result.Key).All(artifact =>
                context.PublishedArtifacts.TryGetValue(artifact.Key, out var destination)
                    ? context.CheckPublishedFile(destination).IsUsable
                    : !artifact.AlreadyPublished && DownloadFileIntegrity.CheckArtifact(artifact.Key, artifact.Path).IsUsable));
}
