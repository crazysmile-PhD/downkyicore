using Avalonia.Controls;
using DownKyi.Application.Desktop;
using DownKyi.Application.FileName;
using DownKyi.Application.Settings;
using DownKyi.Infrastructure.Settings;
using DownKyi.Platform;
using DownKyi.Utils;
using DownKyi.ViewModels.Settings;
using DownKyi.Views.Settings;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Desktop.Tests;

public sealed class VideoSettingsPersistenceTests
{
    [AvaloniaFact]
    public async Task CoverAndMetadataEditsKeepLegacySubtitleChoiceUntilExplicitOptIn()
    {
        DesktopTestResources.EnsureDownloadProjectionResources();
        DesktopTestResources.EnsureProductThemeResources();
        var path = Path.Combine(Path.GetTempPath(), $"downkyi-legacy-subtitles-{Guid.NewGuid():N}.json");
        try
        {
            using var store = new SettingsStore(path);
            store.Update(s => s with
            {
                Video = s.Video with
                {
                    ShowDownloadSettings = false,
                    Content = s.Video.Content with
                    {
                        DownloadSubtitle = true,
                        PreferredSubtitleLanguage = DownKyi.Domain.Downloads.SubtitleLanguagePreference.Unspecified,
                        PreferredSubtitleType = DownKyi.Domain.Downloads.SubtitleTypePreference.Ai
                    }
                }
            });
            var original = store.Current.Video.Content;
            using var navigation = new AvaloniaNavigationService(
                _ => throw new InvalidOperationException("Unexpected navigation."), action => action());
            using var vm = new VideoViewModel(
                new DesktopInteractionContext(new RecordingNotificationService(), navigation, new DialogStub()),
                new SelectedFolderFilePicker("D:/DownKyi"), store, NullLogger<VideoViewModel>.Instance);
            vm.OnNavigatedTo(new AppNavigationContext(AppNavigationRegion.Settings, AppRoute.SettingsVideo,
                AppRoute.Settings, null, new AppNavigationParameters()));
            var view = new ViewVideo { DataContext = vm };
            Assert.False(vm.DownloadSubtitle);
            vm.DownloadCover = !original.DownloadCover;
            vm.ContentSelectionChangedCommand.Execute(null);
            vm.GenerateMovieMetadata = !original.GenerateMovieMetadata;
            vm.GenerateMovieMetadataCommand.Execute(null);
            var expected = original with
            {
                DownloadCover = !original.DownloadCover,
                GenerateMovieMetadata = !original.GenerateMovieMetadata
            };
            Assert.Equal(expected, store.Current.Video.Content);
            await store.FlushAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
            using var reopened = new SettingsStore(path);
            Assert.Equal(expected, reopened.Current.Video.Content);

            vm.DownloadSubtitle = true;
            vm.ContentSelectionChangedCommand.Execute(null);
            Assert.True(store.Current.Video.Content.DownloadSubtitle);
            Assert.NotEqual(original.PreferredSubtitleLanguage, store.Current.Video.Content.PreferredSubtitleLanguage);
            vm.DownloadSubtitle = false;
            vm.ContentSelectionChangedCommand.Execute(null);
            Assert.False(store.Current.Video.Content.DownloadSubtitle);
            view.DataContext = null;
        }
        finally
        {
            File.Delete(path);
        }
    }

    [AvaloniaFact]
    public async Task RemovingTheLastFileNameFieldPreservesTheLastValidTemplate()
    {
        DesktopTestResources.EnsureDownloadProjectionResources();
        var path = Path.Combine(Path.GetTempPath(), $"downkyi-template-review-{Guid.NewGuid():N}.json");
        try
        {
            using var store = new SettingsStore(path);
            store.Update(s => s with { Video = s.Video with { FileNameParts = [FileNamePart.MainTitle] } });
            using var navigation = new AvaloniaNavigationService(
                _ => throw new InvalidOperationException("Unexpected navigation."), action => action());
            using var vm = new VideoViewModel(
                new DesktopInteractionContext(new RecordingNotificationService(), navigation, new DialogStub()),
                new SelectedFolderFilePicker("D:/DownKyi"), store, NullLogger<VideoViewModel>.Instance);
            var nav = new AppNavigationContext(AppNavigationRegion.Settings, AppRoute.SettingsVideo,
                AppRoute.Settings, null, new AppNavigationParameters());
            vm.OnNavigatedTo(nav);
            var part = Assert.Single(vm.SelectedFileName);
            Assert.Equal(FileNamePart.MainTitle, part.Id);
            vm.SelectedFileNameRightCommand.Execute(part);
            Assert.Equal(FileNamePart.MainTitle, Assert.Single(vm.SelectedFileName).Id);
            Assert.Equal([FileNamePart.MainTitle], store.Current.Video.FileNameParts);
            await store.FlushAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
            using var reopened = new SettingsStore(path);
            Assert.Equal([FileNamePart.MainTitle], reopened.Current.Video.FileNameParts);
            vm.OnNavigatedTo(nav);
            Assert.Equal(FileNamePart.MainTitle, Assert.Single(vm.SelectedFileName).Id);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [AvaloniaFact]
    public void FileNameTemplateLoadsWithoutWritingAndSavesEachEditOnce()
    {
        DesktopTestResources.EnsureDownloadProjectionResources();
        var settingsPath = Path.Combine(Path.GetTempPath(), $"downkyi-template-{Guid.NewGuid():N}.json");
        try
        {
            using var persistedStore = new SettingsStore(settingsPath);
            persistedStore.Update(settings => settings with
            {
                Video = settings.Video with { FileNameParts = [FileNamePart.MainTitle, FileNamePart.PageTitle] }
            });
            using var store = new RejectingSettingsStore(persistedStore);
            var notifications = new RecordingNotificationService();
            var tips = 0;
            notifications.NotificationRaised += (_, _) => tips++;
            using var navigation = new AvaloniaNavigationService(
                _ => throw new InvalidOperationException("Navigation is not expected."), action => action());
            using var viewModel = new VideoViewModel(
                new DesktopInteractionContext(notifications, navigation, new DialogStub()),
                new SelectedFolderFilePicker("D:/DownKyi"), store, NullLogger<VideoViewModel>.Instance);
            var templates = new List<FileNamePart[]>();
            viewModel.SelectedFileName.CollectionChanged += (_, _) =>
                templates.Add(viewModel.SelectedFileName.Select(part => part.Id).ToArray());

            viewModel.OnNavigatedTo(new AppNavigationContext(AppNavigationRegion.Settings, AppRoute.SettingsVideo,
                AppRoute.Settings, null, new AppNavigationParameters()));
            Assert.Equal(0, store.UpdateCount);
            Assert.Equal([FileNamePart.MainTitle, FileNamePart.PageTitle], Assert.Single(templates));

            var field = viewModel.OptionalFields.Single(part => part.Id == FileNamePart.Order);
            viewModel.SelectedOptionalField = viewModel.OptionalFields.IndexOf(field);
            viewModel.OptionalFieldsCommand.Execute(field);
            Assert.Equal(1, store.UpdateCount);
            Assert.Equal([FileNamePart.MainTitle, FileNamePart.PageTitle, FileNamePart.Order], store.Current.Video.FileNameParts);

            templates.Clear();
            viewModel.ResetCommand.Execute(null);
            Assert.Equal(2, store.UpdateCount);
            Assert.Equal(ApplicationSettingsDefaults.FileNameParts, Assert.Single(templates));
            Assert.Equal(ApplicationSettingsDefaults.FileNameParts, store.Current.Video.FileNameParts);

            viewModel.SelectedFileName.Move(0, 1);
            Assert.Equal(3, store.UpdateCount);
            Assert.Equal(FileNamePart.Slash, store.Current.Video.FileNameParts[0]);
            viewModel.SelectedFileNameRightCommand.Execute(viewModel.SelectedFileName[0]);
            Assert.Equal(4, store.UpdateCount);
            Assert.Equal(ApplicationSettingsDefaults.FileNameParts.RemoveAt(1), store.Current.Video.FileNameParts);
            Assert.Equal(4, tips);
        }
        finally
        {
            File.Delete(settingsPath);
        }
    }

    [AvaloniaFact]
    public async Task AutomaticQualityFallbackSwitchDefaultsOffAndPersists()
    {
        DesktopTestResources.EnsureDownloadProjectionResources();
        DesktopTestResources.EnsureProductThemeResources();
        var settingsPath = Path.Combine(
            Path.GetTempPath(),
            $"downkyi-quality-fallback-settings-{Guid.NewGuid():N}.json");
        try
        {
            using var store = new SettingsStore(settingsPath);
            using var navigation = new AvaloniaNavigationService(
                _ => throw new InvalidOperationException("Navigation is not expected."),
                action => action());
            var interactions = new DesktopInteractionContext(
                new RecordingNotificationService(), navigation, new DialogStub());
            using var viewModel = new VideoViewModel(
                interactions, new SelectedFolderFilePicker("D:/DownKyi"), store,
                NullLogger<VideoViewModel>.Instance);
            var navigationContext = new AppNavigationContext(
                AppNavigationRegion.Settings, AppRoute.SettingsVideo, AppRoute.Settings,
                null, new AppNavigationParameters());
            viewModel.OnNavigatedTo(navigationContext);
            var view = new ViewVideo { DataContext = viewModel };
            var fallback = Assert.IsType<CheckBox>(view.FindControl<CheckBox>("NameAutoAcceptLowerQuality"));
            Assert.False(fallback.IsChecked);
            Assert.False(store.Current.Video.AutoAcceptLowerQuality);
            Assert.Same(viewModel.AutoAcceptLowerQualityCommand, fallback.Command);

            fallback.IsChecked = true;
            fallback.Command!.Execute(null);
            Assert.True(store.Current.Video.AutoAcceptLowerQuality);
            await store.FlushAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

            using var reopened = new SettingsStore(settingsPath);
            using var restoredViewModel = new VideoViewModel(
                interactions, new SelectedFolderFilePicker("D:/DownKyi"), reopened,
                NullLogger<VideoViewModel>.Instance);
            restoredViewModel.OnNavigatedTo(navigationContext);
            Assert.True(restoredViewModel.AutoAcceptLowerQuality);
        }
        finally
        {
            File.Delete(settingsPath);
        }
    }

    [AvaloniaFact]
    public async Task DownloadSettingsSwitchDefaultsOnAndPersists()
    {
        DesktopTestResources.EnsureDownloadProjectionResources();
        DesktopTestResources.EnsureProductThemeResources();
        var settingsPath = Path.Combine(Path.GetTempPath(), $"downkyi-download-settings-{Guid.NewGuid():N}.json");
        try
        {
            using var store = new SettingsStore(settingsPath);
            using var navigation = new AvaloniaNavigationService(
                _ => throw new InvalidOperationException("Navigation is not expected."), action => action());
            var interactions = new DesktopInteractionContext(
                new RecordingNotificationService(), navigation, new DialogStub());
            using var viewModel = new VideoViewModel(interactions, new SelectedFolderFilePicker("D:/DownKyi"),
                store, NullLogger<VideoViewModel>.Instance);
            var context = new AppNavigationContext(AppNavigationRegion.Settings, AppRoute.SettingsVideo,
                AppRoute.Settings, null, new AppNavigationParameters());
            viewModel.OnNavigatedTo(context);
            var view = new ViewVideo { DataContext = viewModel };
            var checkBox = Assert.IsType<CheckBox>(view.FindControl<CheckBox>("NameShowDownloadSettings"));
            Assert.True(checkBox.IsChecked);
            Assert.True(store.Current.Video.ShowDownloadSettings);
            Assert.Same(viewModel.ShowDownloadSettingsCommand, checkBox.Command);

            checkBox.IsChecked = false;
            checkBox.Command!.Execute(null);
            Assert.False(store.Current.Video.ShowDownloadSettings);
            await store.FlushAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);

            using var reopened = new SettingsStore(settingsPath);
            Assert.False(reopened.Current.Video.ShowDownloadSettings);
        }
        finally
        {
            File.Delete(settingsPath);
        }
    }

    [AvaloniaFact]
    public async Task EmbeddedCoverSwitchPersistsWithoutChangingCoverDownloadSelection()
    {
        DesktopTestResources.EnsureDownloadProjectionResources();
        DesktopTestResources.EnsureProductThemeResources();
        var settingsPath = Path.Combine(
            Path.GetTempPath(),
            $"downkyi-embedded-cover-settings-{Guid.NewGuid():N}.json");
        try
        {
            using var store = new SettingsStore(settingsPath);
            using var navigation = new AvaloniaNavigationService(
                _ => throw new InvalidOperationException("Navigation is not expected."),
                action => action());
            var interactions = new DesktopInteractionContext(
                new RecordingNotificationService(),
                navigation,
                new DialogStub());
            using var viewModel = new VideoViewModel(
                interactions,
                new SelectedFolderFilePicker("D:/DownKyi"),
                store,
                NullLogger<VideoViewModel>.Instance);
            var navigationContext = new AppNavigationContext(
                AppNavigationRegion.Settings,
                AppRoute.SettingsVideo,
                AppRoute.Settings,
                null,
                new AppNavigationParameters());
            viewModel.OnNavigatedTo(navigationContext);
            var view = new ViewVideo { DataContext = viewModel };
            var embedCover = Assert.IsType<CheckBox>(view.FindControl<CheckBox>("NameEmbedCover"));
            Assert.True(embedCover.IsChecked);
            Assert.Same(viewModel.EmbedCoverCommand, embedCover.Command);

            foreach (var enabled in new[] { false, true, false })
            {
                embedCover.IsChecked = enabled;
                embedCover.Command!.Execute(null);

                Assert.Equal(enabled, viewModel.EmbedCover);
                Assert.Equal(enabled, store.Current.Video.EmbedCover);
                Assert.True(store.Current.Video.Content.DownloadCover);
            }

            await store.FlushAsync(TestContext.Current.CancellationToken).ConfigureAwait(true);
            using var reopened = new SettingsStore(settingsPath);
            using var restoredViewModel = new VideoViewModel(
                interactions,
                new SelectedFolderFilePicker("D:/DownKyi"),
                reopened,
                NullLogger<VideoViewModel>.Instance);
            restoredViewModel.OnNavigatedTo(navigationContext);

            Assert.False(restoredViewModel.EmbedCover);
            Assert.True(restoredViewModel.DownloadCover);
        }
        finally
        {
            File.Delete(settingsPath);
        }
    }

    [AvaloniaFact]
    public async Task DownloadDirectoryCommitFailureKeepsTheOldValueAndShowsFailure()
    {
        DesktopTestResources.EnsureDownloadProjectionResources();
        var settingsPath = Path.Combine(
            Path.GetTempPath(),
            $"downkyi-video-settings-{Guid.NewGuid():N}.json");
        try
        {
            using var persistedStore = new SettingsStore(settingsPath);
            using var store = new RejectingSettingsStore(persistedStore);
            var notifications = new RecordingNotificationService();
            using var navigation = new AvaloniaNavigationService(
                _ => throw new InvalidOperationException("Navigation is not expected."),
                action => action());
            var interactions = new DesktopInteractionContext(
                notifications,
                navigation,
                new DialogStub());
            const string selectedDirectory = "D:/DownKyi/Rejected";
            using var viewModel = new VideoViewModel(
                interactions,
                new SelectedFolderFilePicker(selectedDirectory),
                store,
                NullLogger<VideoViewModel>.Instance);
            var originalDirectory = store.Current.Video.SaveVideoRootPath;
            viewModel.SaveVideoDirectory = originalDirectory;

            viewModel.ChangeSaveVideoDirectoryCommand.Execute(null);
            var message = await notifications.Message.Task.WaitAsync(
                TestContext.Current.CancellationToken).ConfigureAwait(true);

            Assert.Equal(DictionaryResource.GetString("TipSettingFailed"), message);
            Assert.NotEqual(DictionaryResource.GetString("TipSettingUpdated"), message);
            Assert.Equal(originalDirectory, store.Current.Video.SaveVideoRootPath);
            Assert.Equal(originalDirectory, viewModel.SaveVideoDirectory);
        }
        finally
        {
            File.Delete(settingsPath);
        }
    }

    private sealed class RejectingSettingsStore(ISettingsStore inner) : ISettingsStore
    {
        public ApplicationSettings Current => inner.Current;

        public int UpdateCount { get; private set; }

        public ApplicationSettings Update(Func<ApplicationSettings, ApplicationSettings> update)
        {
            UpdateCount++;
            return inner.Update(update);
        }

        public Task<SettingsCommitResult> CommitAsync(
            Func<ApplicationSettings, ApplicationSettings> update,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new SettingsCommitResult(
                Current,
                SettingsCommitFailure.WriteFailed));
        }

        public Task FlushAsync(CancellationToken cancellationToken = default) =>
            inner.FlushAsync(cancellationToken);

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SelectedFolderFilePicker(string selectedDirectory) : IFilePickerService
    {
        public Task<string?> SelectFolderAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<string?>(selectedDirectory);
        }

        public Task<string?> SelectVideoAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        public Task<IReadOnlyList<string>> SelectVideosAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }

    private sealed class RecordingNotificationService : IUserNotificationService
    {
        public TaskCompletionSource<string> Message { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public event EventHandler<UserNotificationEventArgs>? NotificationRaised;

        public void Show(string message)
        {
            NotificationRaised?.Invoke(this, new UserNotificationEventArgs(message));
            Message.TrySetResult(message);
        }
    }

    private sealed class DialogStub : IAppDialogService
    {
        public Task<AppDialogResult> ShowAsync(
            AppDialogRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new AppDialogResult(
                AppDialogOutcome.Canceled,
                new Dictionary<string, object?>()));
        }
    }
}
