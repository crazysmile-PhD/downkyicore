using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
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
        Func<long, string, CancellationToken, Task<OperationResult>> downloadMedia,
        CancellationToken cancellationToken,
        bool is360 = false)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingDirectory);
        ArgumentNullException.ThrowIfNull(downloadMedia);
        cancellationToken.ThrowIfCancellationRequested();

        if (!Directory.Exists(stagingDirectory) ||
            (File.GetAttributes(stagingDirectory) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException("The task staging directory is unavailable or redirected.");
        }

        var mediaPaths = graph.Nodes.Values.Select(node => node.Cid).Distinct().ToDictionary(
            cid => cid,
            cid => $"videos/{cid.ToString(CultureInfo.InvariantCulture)}.mp4");
        var html = InteractiveVideoPlayer.CreateHtml(graph, mediaPaths, is360);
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
                var result = await downloadMedia(cid, destination, cancellationToken).ConfigureAwait(false);
                if (!result.IsSuccess)
                {
                    Directory.Delete(packagePath, recursive: true);
                    return OperationResult.Failure<string>(result.Error ?? OperationError.Unexpected(
                        "download.interactive.segment", "An interactive video segment failed."));
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (!DownloadFileIntegrity.Check(destination).IsUsable ||
                    (File.GetAttributes(destination) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new IOException("An interactive video segment did not pass validation.");
                }
            }

            var htmlPath = Path.Combine(packagePath, "index.html");
            using (var stream = new FileStream(htmlPath, FileMode.CreateNew, FileAccess.Write,
                             FileShare.None, 81920, FileOptions.Asynchronous))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                await writer.WriteAsync(html.AsMemory(), cancellationToken).ConfigureAwait(false);
            }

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
