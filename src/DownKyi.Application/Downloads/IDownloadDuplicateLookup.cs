namespace DownKyi.Application.Downloads;

public interface IDownloadDuplicateLookup
{
    Task WarmHistoryAsync(CancellationToken cancellationToken);

    ValueTask<DownloadDuplicateKind> FindDuplicateAsync(
        DownloadDuplicateKey key,
        CancellationToken cancellationToken);
}

public enum DownloadDuplicateKind
{
    None,
    Active,
    Completed
}
