using System;
using DownKyi.Application.Desktop;

namespace DownKyi.Platform;

internal interface IInlineDialogContentFactory
{
    IInlineDialogContent CreateInline(AppDialog dialog);
}

internal interface IInlineDialogContent : IAsyncDisposable
{
    object Content { get; }
    event EventHandler<AppDialogResult>? CloseRequested;
    void Open(AppDialogRequest request);
}
