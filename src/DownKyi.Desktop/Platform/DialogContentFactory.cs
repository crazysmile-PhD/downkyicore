using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using DownKyi.Application.Desktop;
using DownKyi.ViewModels.Dialogs;
using DownKyi.Views.Dialogs;
using Microsoft.Extensions.DependencyInjection;

namespace DownKyi.Platform;

internal sealed class DialogContentFactory(IServiceProvider services) : IInlineDialogContentFactory
{
    private readonly IServiceProvider _services = services
        ?? throw new ArgumentNullException(nameof(services));

    public (Control Content, BaseDialogViewModel ViewModel) Create(AppDialog dialog) => Create(dialog, inline: false);

    private (Control Content, BaseDialogViewModel ViewModel) Create(AppDialog dialog, bool inline)
    {
        var (viewType, viewModelType) = GetDialogTypes(dialog);
        if (inline && dialog is AppDialog.DownloadContentConflict or AppDialog.DownloadDuplicateBatch or AppDialog.DownloadUnavailableBatch)
            viewType = typeof(DownloadConfirmationContent);
        var content = _services.GetRequiredService(viewType) as Control
            ?? throw new InvalidOperationException($"Dialog view '{viewType.Name}' is not a Control.");
        var viewModel = ActivatorUtilities.CreateInstance(_services, viewModelType) as BaseDialogViewModel
            ?? throw new InvalidOperationException(
                $"Dialog ViewModel '{viewModelType.Name}' does not derive from BaseDialogViewModel.");
        return (content, viewModel);
    }

    public IInlineDialogContent CreateInline(AppDialog dialog)
    {
        var (content, viewModel) = Create(dialog, inline: true);
        content.Classes.Add("inline-confirmation");
        content.DataContext = viewModel;
        return new InlineDialogContent(content, viewModel);
    }

    private sealed class InlineDialogContent(Control content, BaseDialogViewModel viewModel) : IInlineDialogContent
    {
        public object Content => content;

        public event EventHandler<AppDialogResult>? CloseRequested
        {
            add => viewModel.CloseRequested += value;
            remove => viewModel.CloseRequested -= value;
        }

        public void Open(AppDialogRequest request) => viewModel.OnDialogOpened(request);

        public async ValueTask DisposeAsync() =>
            await AvaloniaDialogService.CompleteViewModelLifecycleAsync(viewModel).ConfigureAwait(true);
    }

    internal static (Type View, Type ViewModel) GetDialogTypes(AppDialog dialog)
    {
        return dialog switch
        {
            AppDialog.Alert => (typeof(AlertDialog), typeof(AlertDialogViewModel)),
            AppDialog.DownloadSettings => (typeof(DownloadSetterDialog), typeof(DownloadSetterViewModel)),
            AppDialog.NewVersionAvailable => (
                typeof(NewVersionAvailableDialog),
                typeof(NewVersionAvailableDialogViewModel)),
            AppDialog.LegacyUpgrade => (typeof(UpgradingDialog), typeof(UpgradingDialogViewModel)),
            AppDialog.StartupDiagnostics => (
                typeof(StartupDiagnosticsDialog),
                typeof(StartupDiagnosticsDialogViewModel)),
            AppDialog.DownloadContentConflict => (
                typeof(DownloadContentConflictDialog),
                typeof(DownloadContentConflictDialogViewModel)),
            AppDialog.DownloadDuplicateBatch => (
                typeof(DownloadDuplicateBatchDialog),
                typeof(DownloadDuplicateBatchDialogViewModel)),
            AppDialog.DownloadUnavailableBatch => (
                typeof(DownloadUnavailableBatchDialog),
                typeof(DownloadUnavailableBatchDialogViewModel)),
            _ => throw new ArgumentOutOfRangeException(nameof(dialog), dialog, null)
        };
    }
}
