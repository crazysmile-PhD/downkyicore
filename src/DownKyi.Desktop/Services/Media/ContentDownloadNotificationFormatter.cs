using DownKyi.Services.Download;
using DownKyi.Utils;

namespace DownKyi.Services.Media;

internal static class ContentDownloadNotificationFormatter
{
    public static string Format(ContentDownloadBatchResult result)
    {
        if (result.Summary is { } summary)
        {
            return summary;
        }

        if (result.Submitted)
        {
            return DictionaryResource.GetString("DownloadPreparationSubmitted", "Download preparation queued");
        }

        return DownloadAddNotificationFormatter.FormatCounts(
            result.AddedCount,
            result.DuplicateCount,
            result.FailedCount,
            result.SkippedCount);
    }
}
