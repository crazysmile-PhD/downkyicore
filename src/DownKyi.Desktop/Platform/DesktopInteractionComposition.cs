using System;
using DownKyi.Application.Desktop;
using DownKyi.Services.Media;
using DownKyi.Views.Dialogs;
using Microsoft.Extensions.DependencyInjection;

namespace DownKyi.Platform;

internal static class DesktopInteractionComposition
{
    public static IServiceCollection AddDesktopInteractions(this IServiceCollection services)
    {
        services.AddSingleton<NavigationViewModelFactory>();
        services.AddSingleton<IAppNavigationService, AvaloniaNavigationService>();
        services.AddSingleton<DialogContentFactory>();
        services.AddSingleton<IInlineDialogContentFactory>(GetInlineDialogContentFactory);
        services.AddTransient<DownloadConfirmationContent>();
        services.AddSingleton<ContentDownloadBatchDialogScope>();
        services.AddSingleton<IBackgroundDialogDeferral>(GetBackgroundDialogDeferral);
        services.AddSingleton<IAppDialogService, AvaloniaDialogService>();
        services.AddSingleton<IUserNotificationService, DesktopNotificationService>();
        services.AddSingleton<IDesktopInteractionContext, DesktopInteractionContext>();

        foreach (var route in Enum.GetValues<AppRoute>())
        {
            services.AddTransient(NavigationViewModelFactory.GetViewModelType(route));
        }

        foreach (var dialog in Enum.GetValues<AppDialog>())
        {
            var (view, viewModel) = DialogContentFactory.GetDialogTypes(dialog);
            services.AddTransient(view);
            services.AddTransient(viewModel);
        }

        return services;
    }

    private static IBackgroundDialogDeferral GetBackgroundDialogDeferral(IServiceProvider provider) =>
        provider.GetRequiredService<ContentDownloadBatchDialogScope>();

    private static IInlineDialogContentFactory GetInlineDialogContentFactory(IServiceProvider provider) =>
        provider.GetRequiredService<DialogContentFactory>();
}
