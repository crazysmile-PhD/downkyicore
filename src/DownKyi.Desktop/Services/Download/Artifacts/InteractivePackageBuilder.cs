using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Core.BiliApi.Video;
using DownKyi.Domain.Results;

namespace DownKyi.Services.Download;

internal static class InteractivePackageBuilder
{
    public static async Task<OperationResult<string>> BuildAsync(
        InteractiveVideoGraph graph,
        string stagingDirectory,
        Func<long, string, CancellationToken, Task<OperationResult<InteractiveSegmentAssets>>> downloadSegment,
        CancellationToken cancellationToken,
        bool is360 = false,
        string? coverFile = null,
        string? nfoFile = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingDirectory);
        ArgumentNullException.ThrowIfNull(downloadSegment);
        cancellationToken.ThrowIfCancellationRequested();

        if (!Directory.Exists(stagingDirectory) ||
            (File.GetAttributes(stagingDirectory) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException("The task staging directory is unavailable or redirected.");
        }

        var mediaPaths = graph.Nodes.Values.Select(node => node.Cid).Distinct().ToDictionary(
            cid => cid,
            cid => $"videos/{cid.ToString(CultureInfo.InvariantCulture)}.mp4");
        var player = new InteractiveVideoPlayer(graph, mediaPaths);
        var segments = new Dictionary<long, InteractiveSegmentAssets>();
        var packagePath = Path.Combine(stagingDirectory, $"interactive-{Guid.NewGuid():N}");
        if (Directory.Exists(packagePath) || File.Exists(packagePath))
        {
            throw new IOException("The task package directory already exists.");
        }

        Directory.CreateDirectory(packagePath);
        try
        {
            var mediaDirectory = Path.Combine(packagePath, "videos");
            Directory.CreateDirectory(mediaDirectory);
            foreach (var (cid, relativePath) in mediaPaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var destination = Path.Combine(mediaDirectory, Path.GetFileName(relativePath));
                var result = await downloadSegment(cid, destination, cancellationToken).ConfigureAwait(false);
                if (!result.TryGetValue(out var assets))
                {
                    Directory.Delete(packagePath, recursive: true);
                    return OperationResult.Failure<string>(result.Error!);
                }

                segments.Add(cid, assets);
                cancellationToken.ThrowIfCancellationRequested();
                if (!DownloadFileIntegrity.Check(destination).IsUsable ||
                    (File.GetAttributes(destination) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new IOException("An interactive video segment did not pass validation.");
                }
            }

            string? cover = null;
            if (coverFile != null)
            {
                var extension = Path.GetExtension(coverFile);
                cover = "cover" + (DownloadOutputLayout.IsImageExtension(extension) ? extension : ".img");
                File.Move(coverFile, Path.Combine(packagePath, cover));
            }
            if (nfoFile != null)
            {
                File.Move(nfoFile, Path.Combine(packagePath, "video.nfo"));
            }

            var html = player.CreateHtml(is360, new InteractivePlayerAssets(cover, segments));
            await DownloadArtifactWriter.WriteStagedTextAsync(
                Path.Combine(packagePath, "index.html"), html, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return OperationResult.Success(packagePath);
        }
        catch (Exception failure)
        {
            try
            {
                Directory.Delete(packagePath, recursive: true);
            }
            catch (Exception cleanupFailure) when (cleanupFailure is IOException or UnauthorizedAccessException)
            {
                throw new AggregateException("The interactive package failed and its staging directory could not be removed.",
                    failure, cleanupFailure);
            }
            throw;
        }
    }

}
