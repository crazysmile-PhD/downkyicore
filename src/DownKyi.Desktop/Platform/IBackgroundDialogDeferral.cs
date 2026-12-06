using System;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Desktop;

namespace DownKyi.Platform;

internal interface IBackgroundDialogDeferral
{
    Task<AppDialogResult> ShowAsync(AppDialogRequest request,
        Func<CancellationToken, Task<AppDialogResult>> showDialog, CancellationToken cancellationToken);
}
