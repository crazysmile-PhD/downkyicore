using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Desktop;
using DownKyi.Images;
using DownKyi.Utils;

namespace DownKyi.Services;

internal class AlertService
{
    private readonly IAppDialogService _dialogService;

    public AlertService(IAppDialogService dialogService)
    {
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
    }

    public Task<AppDialogOutcome> ShowInfo(
        string message,
        int buttonNumber = 2,
        CancellationToken cancellationToken = default)
    {
        var image = SystemIcon.Current.Info;
        var title = DictionaryResource.GetString("Info");
        return ShowMessage(image, title, message, buttonNumber, cancellationToken: cancellationToken);
    }

    public Task<AppDialogOutcome> ShowWarning(
        string message,
        int buttonNumber = 1,
        CancellationToken cancellationToken = default)
    {
        var image = SystemIcon.Current.Warning;
        var title = DictionaryResource.GetString("Warning");
        return ShowMessage(image, title, message, buttonNumber, cancellationToken: cancellationToken);
    }

    public Task<AppDialogOutcome> ShowError(
        string message,
        CancellationToken cancellationToken = default)
    {
        var image = SystemIcon.Current.Error;
        var title = DictionaryResource.GetString("Error");
        return ShowMessage(image, title, message, 1, cancellationToken: cancellationToken);
    }

    public async Task<AppDialogOutcome> ShowMessage(
        VectorImage image,
        string title,
        string message,
        int buttonNumber,
        string? confirmLabel = null,
        string? cancelLabel = null,
        CancellationToken cancellationToken = default)
    {
        var parameters = new Dictionary<string, object?>
        {
            ["image"] = image,
            ["title"] = title,
            ["message"] = message,
            ["button_number"] = buttonNumber
        };
        if (confirmLabel != null) parameters["confirm_label"] = confirmLabel;
        if (cancelLabel != null) parameters["cancel_label"] = cancelLabel;
        var result = await _dialogService.ShowAsync(
            new AppDialogRequest(AppDialog.Alert, parameters),
            cancellationToken).ConfigureAwait(true);
        return result.Outcome;
    }
}
