using DownKyi.Domain.Downloads;

namespace DownKyi.Application.Downloads;

public readonly record struct DownloadDuplicateKey(
    long Cid,
    bool Audio,
    bool Video,
    bool Danmaku,
    bool Subtitle,
    bool Cover)
{
    public static DownloadDuplicateKey From(long cid, DownloadContentSelection content)
    {
        ArgumentNullException.ThrowIfNull(content);
        return new DownloadDuplicateKey(
            cid,
            content.Audio,
            content.Video,
            content.Danmaku,
            content.Subtitle,
            content.Cover);
    }
}
