namespace DownKyi.Application.Downloads;

public interface IDownloadDuplicateLookup
{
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
