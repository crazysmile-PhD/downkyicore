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
    public DownloadFileStamp? PackageStamp { get; init; }

    public DownloadFileIntegrityResult CheckStaged() =>
        Key != DownloadArtifactIdentity.InteractivePackageKey
            ? DownloadFileIntegrity.Check(Path)
            : PackageStamp?.Matches(Path) == true
                ? DownloadFileIntegrityResult.Valid()
                : DownloadFileIntegrityResult.Invalid("The interactive package is incomplete or has changed.");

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
    public static DownloadActionExecutionSummary? InteractivePackage(string path, bool alreadyPublished)
    {
        var stamp = alreadyPublished ? null : DownloadFileStamp.Read(path, isPackage: true);
        if (!alreadyPublished && stamp == null) return null;

        var package = new ValidatedDownloadArtifact(DownloadArtifactIdentity.InteractivePackageKey, path, alreadyPublished)
        {
            PackageStamp = stamp
        };
        return new DownloadActionExecutionSummary(ImmutableDictionary<DownloadActionKind, DownloadActionResultStatus>.Empty
            .Add(DownloadActionKind.Media, DownloadActionResultStatus.Succeeded), [package]);
    }

    public IEnumerable<ValidatedDownloadArtifact> PendingArtifacts =>
        Artifacts.Where(artifact => !artifact.AlreadyPublished);

    public bool HasUsableOutput(DownloadExecutionContext context) =>
        Results.Any(result => result.Value == DownloadActionResultStatus.Succeeded &&
            Artifacts.Where(artifact => artifact.Action == result.Key).All(artifact =>
                context.PublishedArtifacts.TryGetValue(artifact.Key, out var destination)
                    ? context.CheckPublishedFile(destination).IsUsable
                    : !artifact.AlreadyPublished && artifact.CheckStaged().IsUsable));
}
