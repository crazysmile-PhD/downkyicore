using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Desktop;

namespace DownKyi.Platform;

internal interface IBackgroundDialogDeferral
{
    Task<AppDialogResult?> WaitAsync(AppDialogRequest request, CancellationToken cancellationToken);
}
