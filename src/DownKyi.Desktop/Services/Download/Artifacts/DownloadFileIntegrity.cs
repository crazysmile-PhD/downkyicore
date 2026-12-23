using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Xml;
using System.Xml.Linq;
using DownKyi.Core.BiliApi.Video;

namespace DownKyi.Services.Download;

internal static class DownloadFileIntegrity
{
    public static DownloadFileIntegrityResult Check(
        string? file,
        long expectedBytes = 0,
        long receivedBytes = 0,
        long totalBytesToReceive = 0,
        bool published = false)
    {
        if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
        {
            return DownloadFileIntegrityResult.Invalid("File is missing.");
        }

        var path = file;
        if (!published && File.Exists($"{path}.download"))
        {
            return DownloadFileIntegrityResult.Invalid("Downloaded media file still has an unfinished sidecar.");
        }

        var actualBytes = new FileInfo(path).Length;
        var requiredBytes = expectedBytes > 0 ? expectedBytes : totalBytesToReceive;
        if (actualBytes <= 0 ||
            requiredBytes > 0 && actualBytes != requiredBytes ||
            requiredBytes > 0 && receivedBytes > 0 && receivedBytes != requiredBytes)
        {
            return DownloadFileIntegrityResult.Invalid(
                $"Downloaded media file length does not match the server. expectedBytes={requiredBytes}; receivedBytes={receivedBytes}; actualBytes={actualBytes}");
        }

        if (LooksLikeErrorPayload(path, published))
        {
            return DownloadFileIntegrityResult.Invalid("Downloaded media file looks like an error payload instead of media.");
        }

        return DownloadFileIntegrityResult.Valid();
    }

    public static bool IsUsable(
        string? file,
        long expectedBytes = 0,
        long receivedBytes = 0,
        long totalBytesToReceive = 0)
    {
        return Check(file, expectedBytes, receivedBytes, totalBytesToReceive).IsUsable;
    }

    public static DownloadFileIntegrityResult CheckXml(
        string? file,
        XName expectedRoot,
        bool published = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expectedRoot);
        cancellationToken.ThrowIfCancellationRequested();
        var basicIntegrity = Check(file, published: published);
        if (!basicIntegrity.IsUsable)
        {
            return basicIntegrity;
        }

        try
        {
            using var stream = File.OpenRead(file!);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            });
            XName? rootName = null;
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (reader.NodeType == XmlNodeType.Element && reader.Depth == 0)
                {
                    rootName = XName.Get(reader.LocalName, reader.NamespaceURI);
                }
            }

            return rootName == expectedRoot
                ? DownloadFileIntegrityResult.Valid()
                : DownloadFileIntegrityResult.Invalid("XML file has an unexpected root element.");
        }
        catch (XmlException)
        {
            return DownloadFileIntegrityResult.Invalid("XML file is malformed.");
        }
        catch (IOException)
        {
            return DownloadFileIntegrityResult.Invalid("XML file could not be read.");
        }
        catch (UnauthorizedAccessException)
        {
            return DownloadFileIntegrityResult.Invalid("XML file could not be read.");
        }
    }

    private static bool LooksLikeErrorPayload(string file, bool requireReadable)
    {
        try
        {
            var buffer = new byte[256];
            using var stream = File.OpenRead(file);
            var read = stream.Read(buffer, 0, buffer.Length);
            if (read <= 0)
            {
                return true;
            }

            var sample = Encoding.UTF8.GetString(buffer, 0, read)
                .TrimStart('\uFEFF', ' ', '\t', '\r', '\n');

            return sample.StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) ||
                   sample.StartsWith("<html", StringComparison.OrdinalIgnoreCase) ||
                   sample.StartsWith("{\"code\"", StringComparison.OrdinalIgnoreCase) ||
                   sample.StartsWith("{\"error\"", StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException) when (!requireReadable)
        {
            return false;
        }
        catch (UnauthorizedAccessException) when (!requireReadable)
        {
            return false;
        }
    }
}

internal readonly record struct DownloadFileStamp(long Length, DateTime LastWriteUtc)
{
    private Dictionary<string, DownloadFileStamp>? Segments { get; init; }

    public static DownloadFileStamp? Read(string path, bool isPackage = false)
    {
        if (isPackage)
        {
            return ReadPackage(path);
        }

        var file = new FileInfo(path);
        return file.Exists && file.Length > 0 && (file.Attributes & FileAttributes.ReparsePoint) == 0
            ? new DownloadFileStamp(file.Length, file.LastWriteTimeUtc)
            : null;
    }

    public bool Matches(string path)
    {
        if (Segments == null)
        {
            return Read(path) == this;
        }

        var videos = Path.Combine(path, "videos");
        return IsDirectory(path) && IsDirectory(videos) &&
            Read(Path.Combine(path, "index.html")) == new DownloadFileStamp(Length, LastWriteUtc) &&
            Segments.All(pair => Read(Path.Combine(videos, pair.Key)) == pair.Value);
    }

    private static DownloadFileStamp? ReadPackage(string path)
    {
        try
        {
            var videos = Path.Combine(path, "videos");
            var page = Path.Combine(path, "index.html");
            if (!IsDirectory(path) || !IsDirectory(videos) || Read(page) is not { } index)
            {
                return null;
            }

            using var html = File.OpenText(page);
            var segments = new Dictionary<string, DownloadFileStamp>(StringComparer.Ordinal);
            foreach (var name in InteractiveVideoPlayer.ReadSegmentFiles(html))
            {
                var file = Path.Combine(videos, name);
                if (Read(file) is not { } stamp || !DownloadFileIntegrity.Check(file, published: true).IsUsable)
                {
                    return null;
                }

                segments.Add(name, stamp);
            }

            return index with { Segments = segments };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or InvalidDataException or JsonException)
        {
            return null;
        }
    }

    private static bool IsDirectory(string path)
    {
        var directory = new DirectoryInfo(path);
        return directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) == 0;
    }
}

internal readonly record struct DownloadFileIntegrityResult(bool IsUsable, string? Reason)
{
    public static DownloadFileIntegrityResult Valid()
    {
        return new DownloadFileIntegrityResult(true, null);
    }

    public static DownloadFileIntegrityResult Invalid(string reason)
    {
        return new DownloadFileIntegrityResult(false, reason);
    }
}
