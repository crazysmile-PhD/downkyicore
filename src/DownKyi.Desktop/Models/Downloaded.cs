namespace DownKyi.Models;

internal class Downloaded
{
    public string Id { get; set; } = null!;

    public string? MaxSpeedDisplay { get; set; }

    public long FinishedTimestamp { get; set; }

    public string FinishedTime { get; set; } = string.Empty;

    public DownloadBase? DownloadBase { get; set; }
}
