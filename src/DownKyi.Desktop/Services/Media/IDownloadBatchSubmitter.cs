using System;
using System.Threading;
using System.Threading.Tasks;

namespace DownKyi.Services.Media;

internal interface IDownloadBatchSubmitter
{
    Task SubmitAsync(
        string title,
        Func<IProgress<ContentDownloadBatchProgress>, CancellationToken, Task<ContentDownloadBatchResult?>> execute,
        CancellationToken cancellationToken);
}
