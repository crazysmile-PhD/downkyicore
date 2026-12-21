using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using DownKyi.Application.Settings;
using DownKyi.Core.BiliApi.Video;
using DownKyi.Domain.Results;

namespace DownKyi.Services.Download;

internal sealed class InteractivePackageExtras(DownloadArtifactWriter writer)
{
    public async Task<OperationResult<InteractivePlayerAssets>> DownloadAsync(
        DownloadExecutionContext context,
        InteractiveVideoGraph graph,
        string packageDirectory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentException.ThrowIfNullOrWhiteSpace(packageDirectory);
        var segments = new Dictionary<long, InteractiveSegmentAssets>();
        string? cover = null;
        if (context.NeedsCover)
        {
            foreach (var address in new[] { context.Input.Metadata.CoverAddress, context.Input.Metadata.PageCoverAddress })
            {
                if (string.IsNullOrWhiteSpace(address)) continue;
                var extension = DownloadOutputLayout.GetSourceExtension(address);
                if (!DownloadOutputLayout.IsImageExtension("." + extension)) extension = "img";
                var name = "cover." + extension;
                var result = await writer.DownloadCoverAsync(context.TaskId, address,
                    Path.Combine(packageDirectory, name), "interactive-cover", cancellationToken).ConfigureAwait(false);
                if (!result.TryGetValue(out var image)) return OperationResult.Failure<InteractivePlayerAssets>(result.Error!);
                if (image.Files.Count == 0) continue;
                cover = name;
                break;
            }
        }

        if (context.Input.NfoRequest != null)
        {
            var metadata = await writer.GenerateNfoFileAsync(context.TaskId, Path.Combine(packageDirectory, "video.nfo"),
                context.Input.NfoRequest, cancellationToken).ConfigureAwait(false);
            if (!metadata.IsSuccess) return OperationResult.Failure<InteractivePlayerAssets>(metadata.Error!);
        }

        if (context.NeedsDanmaku || context.Input.RequestedContent.HasSubtitleAction)
        {
            foreach (var cid in graph.Nodes.Values.Select(node => node.Cid).Distinct())
            {
                context.EnsureActive(cancellationToken);
                var name = cid.ToString(CultureInfo.InvariantCulture);
                var basePath = Path.Combine(packageDirectory, "videos", name);
                var keyPrefix = "interactive-" + name + "-";
                var metadata = context.Input.Metadata with { Media = context.Input.Metadata.Media with { Cid = cid } };
                IReadOnlyList<InteractiveDanmaku> danmaku = [];
                string? subtitle = null;
                if (context.NeedsDanmaku)
                {
                    var outputs = DownloadOutputLayout.GetDanmakuOutputPaths(basePath, context.Input.DanmakuSettings.OutputFormat).ToList();
                    var xml = basePath + ".xml";
                    if (outputs.All(output => output.Kind != DownloadDanmakuOutputKind.Xml))
                        outputs.Add(new DownloadDanmakuOutputPath(DownloadDanmakuOutputKind.Xml, xml));
                    var result = await writer.DownloadDanmakuAsync(context.TaskId, metadata, outputs,
                        context.Input.DanmakuSettings, cancellationToken, keyPrefix).ConfigureAwait(false);
                    if (!result.IsSuccess) return OperationResult.Failure<InteractivePlayerAssets>(result.Error!);
                    danmaku = await ReadDanmakuAsync(xml, cancellationToken).ConfigureAwait(false);
                    if (!context.Input.DanmakuSettings.OutputFormat.IncludesXml()) File.Delete(xml);
                }

                if (context.Input.RequestedContent.HasSubtitleAction)
                {
                    var selection = cid == context.Input.Metadata.Media.Cid
                        ? context.Input.RequestedContent
                        : context.Input.RequestedContent with { SelectedSubtitleTrackIds = null, DefaultSubtitleTrackId = null };
                    var result = await writer.DownloadSubtitleAsync(context.TaskId, metadata, basePath,
                        selection, cancellationToken, keyPrefix).ConfigureAwait(false);
                    if (!result.TryGetValue(out var tracks)) return OperationResult.Failure<InteractivePlayerAssets>(result.Error!);
                    if (tracks.DefaultFile != null)
                        subtitle = await File.ReadAllTextAsync(tracks.DefaultFile, cancellationToken).ConfigureAwait(false);
                }
                segments.Add(cid, new InteractiveSegmentAssets(subtitle, danmaku));
            }
        }

        return OperationResult.Success(new InteractivePlayerAssets(cover, segments));
    }

    internal static async Task<IReadOnlyList<InteractiveDanmaku>> ReadDanmakuAsync(
        string file, CancellationToken cancellationToken)
    {
        var settings = new XmlReaderSettings { Async = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        using var reader = XmlReader.Create(file, settings);
        var document = await XDocument.LoadAsync(reader, LoadOptions.None, cancellationToken).ConfigureAwait(false);
        var entries = new List<InteractiveDanmaku>();
        foreach (var element in document.Root?.Elements("d") ?? [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fields = ((string?)element.Attribute("p"))?.Split(',');
            if (fields is not { Length: >= 4 } ||
                !double.TryParse(fields[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var time) ||
                !double.IsFinite(time) || time < 0 ||
                !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var mode) || mode is < 1 or > 6 ||
                !int.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var color) || color is < 0 or > 0xFFFFFF)
                continue;
            entries.Add(new InteractiveDanmaku(time, mode, color, element.Value));
        }
        return entries.OrderBy(entry => entry.Time).ToArray();
    }
}
