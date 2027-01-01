using System.Text.RegularExpressions;

namespace DownKyi.Architecture.Tests;

public sealed class MediaAndHttpRuntimeArchitectureTests
{
    private static readonly string RepositoryRoot = FindRepositoryRoot();
    private static readonly string[] VideoDetailBindingViewNames =
    [
        "VideoDetailSummaryView.axaml",
        "VideoDetailSelectionView.axaml",
        "VideoDetailActionsView.axaml"
    ];

    [Fact]
    public void CoreDanmakuConversionDoesNotOpenPhysicalOutputFiles()
    {
        var sources = Directory.EnumerateFiles(
                Path.Combine(RepositoryRoot, "src", "DownKyi.Core", "Danmaku2Ass"), "*.cs")
            .Append(Path.Combine(RepositoryRoot, "src", "DownKyi.Core", "BiliApi", "DanmakuApi",
                "BilibiliDanmakuXmlWriter.cs"))
            .Select(File.ReadAllText);

        Assert.All(sources, source =>
        {
            Assert.DoesNotContain("File.", source, StringComparison.Ordinal);
            Assert.DoesNotContain("FileStream", source, StringComparison.Ordinal);
            Assert.DoesNotContain("StreamWriter", source, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void VideoMetadataDoesNotCaptureAnOperationTokenInLazyState()
    {
        var videoInfoSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Services",
            "VideoInfoService.cs"));
        var pageSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Presentation",
            "VideoPage.cs"));
        var metadataSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Services",
            "Download",
            "Artifacts", "DownloadMovieMetadataBuilder.cs"));

        Assert.DoesNotContain("LazyTags", videoInfoSource, StringComparison.Ordinal);
        Assert.DoesNotContain("_cancellationToken", videoInfoSource, StringComparison.Ordinal);
        Assert.Contains("LoadTagsAsync = currentToken =>", videoInfoSource, StringComparison.Ordinal);
        Assert.Contains("Func<CancellationToken, Task<IReadOnlyList<string>>> LoadTagsAsync", pageSource,
            StringComparison.Ordinal);
        Assert.Contains("Task<DownloadNfoRequest> BuildAsync(", metadataSource, StringComparison.Ordinal);
        Assert.Contains("page.LoadTagsAsync(cancellationToken)", metadataSource, StringComparison.Ordinal);
    }

    [Fact]
    public void AddToDownloadSessionDelegatesAdmissionDraftAndMetadataOwnership()
    {
        var downloadDirectory = Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Services",
            "Download");
        var sessionPath = Path.Combine(downloadDirectory, "Planning", "AddToDownloadService.cs");
        var sessionSource = File.ReadAllText(sessionPath);
        var admissionSource = File.ReadAllText(Path.Combine(
            downloadDirectory,
            "Planning", "DownloadTaskAdmissionService.cs"));
        var draftSource = File.ReadAllText(Path.Combine(
            downloadDirectory,
            "Planning", "DownloadTaskDraftFactory.cs"));
        var metadataSource = File.ReadAllText(Path.Combine(
            downloadDirectory,
            "Artifacts", "DownloadMovieMetadataBuilder.cs"));

        Assert.Contains("DownloadTaskAdmissionService", sessionSource, StringComparison.Ordinal);
        Assert.Contains("DownloadTaskDraftFactory.Create", sessionSource, StringComparison.Ordinal);
        Assert.Contains("DownloadMovieMetadataBuilder", sessionSource, StringComparison.Ordinal);
        Assert.Contains("_admission", sessionSource, StringComparison.Ordinal);
        Assert.DoesNotContain("DownloadListState", sessionSource, StringComparison.Ordinal);
        Assert.DoesNotContain("DownloadTaskProjectionStore", sessionSource, StringComparison.Ordinal);
        Assert.DoesNotContain("IUserNotificationService", sessionSource, StringComparison.Ordinal);
        Assert.DoesNotContain("FileNameBuilder", sessionSource, StringComparison.Ordinal);
        Assert.DoesNotContain("FileNameParts", sessionSource, StringComparison.Ordinal);
        Assert.DoesNotContain("VideoZone.Instance", sessionSource, StringComparison.Ordinal);
        Assert.DoesNotContain("new DownloadBase", sessionSource, StringComparison.Ordinal);
        Assert.DoesNotContain("page.LoadTagsAsync", sessionSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Lazy<Task<List<DownloadedItem>>>", sessionSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Lazy<Task<List<DownloadingItem>>>", sessionSource, StringComparison.Ordinal);
        Assert.DoesNotContain("LoadCompletedCandidatesAsync", sessionSource, StringComparison.Ordinal);
        Assert.DoesNotContain("LoadActiveCandidatesAsync", sessionSource, StringComparison.Ordinal);

        Assert.Contains("DownloadListState", admissionSource, StringComparison.Ordinal);
        Assert.Contains("DownloadTaskProjectionStore", admissionSource, StringComparison.Ordinal);
        Assert.Contains("IDownloadDuplicateLookup", admissionSource, StringComparison.Ordinal);
        Assert.Contains("_duplicates.FindDuplicateAsync(", admissionSource, StringComparison.Ordinal);
        Assert.Contains("DownloadDuplicateKey.From", admissionSource, StringComparison.Ordinal);
        Assert.DoesNotContain("GetActiveKeysAsync", admissionSource, StringComparison.Ordinal);
        Assert.DoesNotContain("GetCompletedKeysAsync", admissionSource, StringComparison.Ordinal);
        Assert.DoesNotContain("IDownloadDuplicateLookup", sessionSource, StringComparison.Ordinal);
        Assert.DoesNotContain("FindDuplicateAsync", sessionSource, StringComparison.Ordinal);
        Assert.DoesNotContain("IUserNotificationService", admissionSource, StringComparison.Ordinal);
        Assert.DoesNotContain("IAppDialogService", admissionSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ISettingsStore", admissionSource, StringComparison.Ordinal);

        Assert.Contains("ApplicationSettings settings", draftSource, StringComparison.Ordinal);
        Assert.Contains("settings.Video.FileNameParts", draftSource, StringComparison.Ordinal);
        Assert.Contains("new DownloadBase", draftSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ISettingsStore", draftSource, StringComparison.Ordinal);
        Assert.DoesNotContain("IAppDialogService", draftSource, StringComparison.Ordinal);
        Assert.DoesNotContain("DownloadListState", draftSource, StringComparison.Ordinal);

        Assert.Contains("page.LoadTagsAsync(cancellationToken)", metadataSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ISettingsStore", metadataSource, StringComparison.Ordinal);
        Assert.DoesNotContain("DownloadListState", metadataSource, StringComparison.Ordinal);
        Assert.DoesNotContain("IAppDialogService", metadataSource, StringComparison.Ordinal);
    }

    [Fact]
    public void FfmpegRuntimeDoesNotRestoreSynchronousProcessWaits()
    {
        var runtimeDirectory = Path.Combine(RepositoryRoot, "src", "DownKyi.Infrastructure", "FFmpeg");
        var forbidden = new[]
        {
            "WaitForExit(",
            ".ReadToEnd()",
            "Monitor.Wait",
            ".GetAwaiter().GetResult()"
        };
        var violations = Directory
            .EnumerateFiles(runtimeDirectory, "*.cs", SearchOption.TopDirectoryOnly)
            .SelectMany(path => forbidden
                .Where(token => File.ReadAllText(path).Contains(token, StringComparison.Ordinal))
                .Select(token => $"{Path.GetRelativePath(RepositoryRoot, path)} -> {token}"))
            .ToArray();

        Assert.True(violations.Length == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void FfmpegRuntimeUsesInjectedTypedLogging()
    {
        var runtimeDirectory = Path.Combine(RepositoryRoot, "src", "DownKyi.Infrastructure", "FFmpeg");
        var runtimeFiles = Directory
            .EnumerateFiles(runtimeDirectory, "*.cs", SearchOption.TopDirectoryOnly)
            .ToArray();
        var violations = runtimeFiles
            .Where(path => File.ReadAllText(path).Contains("LogManager.", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(RepositoryRoot, path))
            .ToArray();
        var processorSource = File.ReadAllText(Path.Combine(runtimeDirectory, "FfmpegProcessor.cs"));
        var concatSource = File.ReadAllText(Path.Combine(runtimeDirectory, "FfmpegConcatRuntime.cs"));
        var detectorSource = File.ReadAllText(Path.Combine(runtimeDirectory, "FfmpegHardwareEncoderDetector.cs"));

        Assert.True(violations.Length == 0, string.Join(Environment.NewLine, violations));
        Assert.Contains("ILoggerFactory loggerFactory", processorSource, StringComparison.Ordinal);
        Assert.Contains("ILogger<FfmpegConcatRuntime> logger", concatSource, StringComparison.Ordinal);
        Assert.Contains("_operationGate", processorSource, StringComparison.Ordinal);
        Assert.DoesNotContain("new AsyncConcurrencyGate", concatSource, StringComparison.Ordinal);
        Assert.Contains("ILogger<FfmpegHardwareEncoderDetector> logger", detectorSource, StringComparison.Ordinal);
        Assert.DoesNotContain("static class FfmpegHardwareEncoderDetector", detectorSource, StringComparison.Ordinal);
    }

    [Fact]
    public void DesktopHostRegistersTheTypedBilibiliClient()
    {
        var appSource = File.ReadAllText(Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "App.axaml.cs"));
        var compositionSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Composition",
            "DesktopComposition.cs"));
        var registrationSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src",
            "DownKyi.Infrastructure",
            "Bilibili",
            "BilibiliServiceCollectionExtensions.cs"));

        Assert.DoesNotContain("AddDownKyiBilibiliInfrastructure", appSource, StringComparison.Ordinal);
        Assert.Contains("AddDownKyiBilibiliInfrastructure", compositionSource, StringComparison.Ordinal);
        Assert.Contains("AddHttpClient(HttpClientName", registrationSource, StringComparison.Ordinal);
        Assert.Contains("ConfigurePrimaryHttpMessageHandler", registrationSource, StringComparison.Ordinal);
        Assert.Contains("IBilibiliApiClient", registrationSource, StringComparison.Ordinal);
        Assert.Contains("IBuvidProvider", registrationSource, StringComparison.Ordinal);
    }

    [Fact]
    public void BilibiliCoreLeavesSanitizedDiagnosticsToInjectedCoordinators()
    {
        var apiDirectory = Path.Combine(RepositoryRoot, "src", "DownKyi.Core", "BiliApi");
        var violations = Directory
            .EnumerateFiles(apiDirectory, "*.cs", SearchOption.AllDirectories)
            .Where(path =>
            {
                var source = File.ReadAllText(path);
                return source.Contains("LogManager.", StringComparison.Ordinal)
                       || source.Contains("Console.Print", StringComparison.Ordinal);
            })
            .Select(path => Path.GetRelativePath(RepositoryRoot, path))
            .ToArray();
        var transportSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src",
            "DownKyi.Infrastructure",
            "Bilibili",
            "BilibiliHttpTransport.cs"));
        var loginCoordinatorSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Services",
            "Account",
            "LoginCoordinator.cs"));
        var userSpaceCoordinatorSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Services",
            "UserSpace",
            "UserSpacePageCoordinator.cs"));

        Assert.True(violations.Length == 0, string.Join(Environment.NewLine, violations));
        Assert.Contains("SendAsync(", transportSource, StringComparison.Ordinal);
        Assert.Contains("BilibiliHttpRequestException", transportSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Console.", transportSource, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(apiDirectory, "WebClient.cs")));
        Assert.Contains("ILogger<LoginCoordinator>", loginCoordinatorSource, StringComparison.Ordinal);
        Assert.Contains("ILogger<UserSpacePageCoordinator>", userSpaceCoordinatorSource, StringComparison.Ordinal);
    }

    [Fact]
    public void BilibiliApiBoundaryUsesTypedFailuresInsteadOfNullFallbacks()
    {
        var source = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src",
            "DownKyi.Core",
            "BiliApi",
            "BiliApiRequest.cs"));

        Assert.Contains("BilibiliApiResponseException", source, StringComparison.Ordinal);
        Assert.DoesNotContain("return null", source, StringComparison.Ordinal);
        Assert.DoesNotContain("return default", source, StringComparison.Ordinal);
    }

    [Fact]
    public void WbiSigningUsesExplicitRuntimeKeysInsteadOfSettingsSnapshots()
    {
        var signSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src",
            "DownKyi.Core",
            "BiliApi",
            "Sign",
            "WbiSign.cs"));
        var endpointPaths = new[]
        {
            Path.Combine(RepositoryRoot, "src", "DownKyi.Core", "BiliApi", "Video", "VideoInfo.cs"),
            Path.Combine(RepositoryRoot, "src", "DownKyi.Core", "BiliApi", "VideoStream", "VideoStreamApi.cs"),
            Path.Combine(RepositoryRoot, "src", "DownKyi.Core", "BiliApi", "Users", "UserInfo.cs"),
            Path.Combine(RepositoryRoot, "src", "DownKyi.Core", "BiliApi", "Users", "UserSpace.cs")
        };

        Assert.DoesNotContain("ISettingsStore", signSource, StringComparison.Ordinal);
        Assert.DoesNotContain("DateTimeOffset.Now", signSource, StringComparison.Ordinal);
        foreach (var path in endpointPaths)
        {
            var source = File.ReadAllText(path);
            Assert.DoesNotContain("ISettingsStore", source, StringComparison.Ordinal);
            Assert.Contains("WbiKeys", source, StringComparison.Ordinal);
        }

        var navigationModel = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src",
            "DownKyi.Core",
            "BiliApi",
            "Users",
            "Models",
            "UserInfoForNavigation.cs"));
        Assert.Contains("public Wbi? Wbi", navigationModel, StringComparison.Ordinal);
    }

    [Fact]
    public void JsonEnvelopeFieldsCannotHideMissingPayloadsWithDefaultInitializers()
    {
        const string defaultEnvelopePattern =
            @"\[JsonProperty(?:Name)?\(\""(?:data|result|error|payload)\""\)\]\s*" +
            @"public[^\{\r\n]+\{\s*get;\s*set;\s*\}\s*=\s*(?:new\b|Array\.Empty)";
        var roots = new[] { Path.Combine(RepositoryRoot, "src", "DownKyi.Core", "BiliApi") };
        var violations = roots
            .SelectMany(root => Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
            .Where(path => Regex.IsMatch(
                File.ReadAllText(path),
                defaultEnvelopePattern,
                RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(2)))
            .Select(path => Path.GetRelativePath(RepositoryRoot, path))
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.True(violations.Length == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void VideoDetailSearchDoesNotMaintainAClonedMediaGraph()
    {
        var paths = new[]
        {
            Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "ViewModels", "VideoDetailViewModel.cs"),
            Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "Presentation", "VideoSection.cs"),
            Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "Presentation", "VideoPage.cs"),
            Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "Presentation", "VideoQuality.cs"),
            Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "Services", "Video", "VideoDetailWorkflowCoordinator.cs")
        };
        var source = string.Join(Environment.NewLine, paths.Select(File.ReadAllText));

        Assert.DoesNotContain("CaCheVideoSections", source, StringComparison.Ordinal);
        Assert.DoesNotContain("CloneForCache", source, StringComparison.Ordinal);
        Assert.Contains("VideoSearchState", source, StringComparison.Ordinal);
    }

    [Fact]
    public void VideoDetailViewModelDoesNotOwnAvaloniaControls()
    {
        var viewModelSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "ViewModels",
            "VideoDetailViewModel.cs"));
        var viewSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Views",
            "VideoDetailSelectionView.axaml"));

        Assert.DoesNotContain("Avalonia.Controls", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("DataGrid", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ResetGridSplitterBehavior", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("VideoPageSelectionBehavior", viewSource, StringComparison.Ordinal);
        Assert.Contains("ResetGridSplitterBehavior", viewSource, StringComparison.Ordinal);
    }

    [Fact]
    public void VideoDetailViewModelRetainsOnlyBindingCommandsNavigationAndProjection()
    {
        var viewModelPath = Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "ViewModels",
            "VideoDetailViewModel.cs");
        var viewModelSource = File.ReadAllText(viewModelPath);
        var workflowSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Services",
            "Video",
            "VideoDetailWorkflowCoordinator.cs"));
        var downloadSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Services",
            "Video",
            "VideoDetailDownloadCoordinator.cs"));
        var viewSource = string.Join(
            Environment.NewLine,
            VideoDetailBindingViewNames.Select(name => File.ReadAllText(Path.Combine(
                RepositoryRoot,
                "src", "DownKyi.Desktop",
                "Views",
                name))));

        Assert.Contains("IVideoDetailWorkflowCoordinator", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("IVideoDetailDownloadCoordinator", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("VideoParseCoordinator", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("VideoSearchState", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("IAddToDownloadServiceFactory", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("CancellationTokenSource", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Regex.Replace", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("VideoParseCoordinator", workflowSource, StringComparison.Ordinal);
        Assert.Contains("VideoSearchState", workflowSource, StringComparison.Ordinal);
        Assert.Contains("DownloadAddCoordinator", downloadSource, StringComparison.Ordinal);
        Assert.Contains("UiState.VideoInfoView", viewSource, StringComparison.Ordinal);
        Assert.Contains("UiState.IsSelectAll", viewSource, StringComparison.Ordinal);
    }

    [Fact]
    public void VideoDetailServicesDoNotQueuePartiallyBuiltViews()
    {
        var servicePaths = new[]
        {
            Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "Services", "VideoInfoService.cs"),
            Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "Services", "BangumiInfoService.cs"),
            Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "Services", "CheeseInfoService.cs")
        };

        foreach (var path in servicePaths)
        {
            var source = File.ReadAllText(path);
            Assert.DoesNotContain("App.PropertyChangeAsync", source, StringComparison.Ordinal);
            Assert.DoesNotContain("Dispatcher.UIThread", source, StringComparison.Ordinal);
        }

        var viewModelSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "ViewModels",
            "VideoDetailViewModel.cs"));
        Assert.Contains("LoadDetailAsync", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("new DownKyiAsyncCommandGate(UiDispatcher)", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("executionGate: _operationCommandGate", viewModelSource, StringComparison.Ordinal);

        var commandSource = File.ReadAllText(Path.Combine(
            RepositoryRoot, "src", "DownKyi.Desktop", "Commands", "DownKyiAsyncDelegateCommand.cs"));
        Assert.Contains("_executionGate.Dispatcher", commandSource, StringComparison.Ordinal);
        Assert.Contains("dispatcher.CheckAccess()", commandSource, StringComparison.Ordinal);
        Assert.Contains("dispatcher.Post(() => ExecuteCore(", commandSource, StringComparison.Ordinal);
    }

    [Fact]
    public void BiliHelperCpuWorkIsCancellableAndOutsideTheViewModel()
    {
        var viewModelSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "ViewModels",
            "Toolbox",
            "BiliHelperViewModel.cs"));
        var coordinatorSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Services",
            "Toolbox",
            "BiliHelperCoordinator.cs"));
        var coreSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src",
            "DownKyi.Core",
            "BiliApi",
            "BiliUtils",
            "DanmakuSender.cs"));

        Assert.DoesNotContain("Task.Run", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("IBiliHelperCoordinator", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("Task.Run", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("CancellationToken", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("cancellationToken.ThrowIfCancellationRequested()", coreSource, StringComparison.Ordinal);
    }

    [Fact]
    public void AccountNetworkWorkIsCancellableAndOutsideViewModels()
    {
        var viewModelPaths = new[]
        {
            Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "ViewModels", "IndexViewModel.cs"),
            Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "ViewModels", "LoginViewModel.cs")
        };
        var coordinatorPaths = new[]
        {
            Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "Services", "Account", "UserSessionCoordinator.cs"),
            Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "Services", "Account", "LoginCoordinator.cs")
        };

        foreach (var path in viewModelPaths)
        {
            Assert.DoesNotContain("Task.Run", File.ReadAllText(path), StringComparison.Ordinal);
        }

        var coordinatorSource = string.Join(
            Environment.NewLine,
            coordinatorPaths.Select(File.ReadAllText));
        Assert.DoesNotContain("Task.Run(async", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("GetUserInfoForNavigationAsync", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("GetLoginUrlAsync", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("CancellationToken", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("IUserSessionCoordinator", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("ILoginCoordinator", coordinatorSource, StringComparison.Ordinal);
    }

    [Fact]
    public void FriendRelationWorkReturnsSnapshotsAndBatchesUiProjection()
    {
        var viewModelPaths = new[]
        {
            Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "ViewModels", "Friends", "FollowingViewModel.cs"),
            Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "ViewModels", "Friends", "FollowerViewModel.cs")
        };
        var viewModelSource = string.Join(
            Environment.NewLine,
            viewModelPaths.Select(File.ReadAllText));
        var coordinatorSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Services",
            "Friends",
            "FriendRelationCoordinator.cs"));

        Assert.DoesNotContain("Task.Run", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("PropertyChangeAsync", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Dispatcher.UIThread", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("Contents.AddRange", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("CurrentChanging -=", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("OnNavigatedFrom", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("CancelAndDispose(ref _loadCancellation)", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("IsEnabled = true", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Task.Run", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("await _client.", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("CancellationToken", coordinatorSource, StringComparison.Ordinal);
    }

    [Fact]
    public void SeasonsSeriesWorkUsesOneCancellableSnapshotPipeline()
    {
        var viewModelSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "ViewModels",
            "SeasonsSeriesDetailViewModel.cs"));
        var coordinatorSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Services",
            "UserSpace",
            "SeasonsSeriesCoordinator.cs"));

        Assert.DoesNotContain("Task.Run", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("App.PropertyChangeAsync", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("UpdateSeasonsAsync", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("UpdateSeriesAsync", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("UpdateChannelAsync", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("Medias.AddRange", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("ISeasonsSeriesCoordinator", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("SeriesNavigationPayload", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("SeasonNavigationPayload", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Dictionary<string, object>", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("IAddToDownloadServiceFactory", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("SetDirectory", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Task.Run", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("await _client.", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("CancellationToken", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("_downloadCoordinator.AddAsync", coordinatorSource, StringComparison.Ordinal);
    }

    [Fact]
    public void FavoritesWorkUsesCancellableSnapshotsAndSharedDownloadCoordination()
    {
        var viewModelPaths = new[]
        {
            Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "ViewModels", "MyFavoritesViewModel.cs"),
            Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "ViewModels", "PublicFavoritesViewModel.cs")
        };
        var viewModelSource = string.Join(Environment.NewLine, viewModelPaths.Select(File.ReadAllText));
        var favoritesServiceSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Services",
            "FavoritesService.cs"));
        var favoritesCoordinatorSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Services",
            "FavoritesCoordinator.cs"));
        var downloadCoordinatorSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Services",
            "Media",
            "ContentDownloadCoordinator.cs"));

        Assert.DoesNotContain("Task.Run", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("App.PropertyChangeAsync", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("App.PropertyChangeAsync", favoritesServiceSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ObservableCollection", favoritesServiceSource, StringComparison.Ordinal);
        Assert.Contains("AddRange", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("IFavoritesCoordinator", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("IContentDownloadCoordinator", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Task.Run", favoritesCoordinatorSource, StringComparison.Ordinal);
        Assert.Contains("await _favoritesService.", favoritesCoordinatorSource, StringComparison.Ordinal);
        Assert.Contains("CancellationToken", favoritesCoordinatorSource, StringComparison.Ordinal);
        Assert.Contains("Task.Run", downloadCoordinatorSource, StringComparison.Ordinal);
        Assert.Contains("_serviceFactory.Create", downloadCoordinatorSource, StringComparison.Ordinal);
        Assert.Contains("SelectBatchAsync", downloadCoordinatorSource, StringComparison.Ordinal);
        Assert.Contains("ExecuteBatchAsync", downloadCoordinatorSource, StringComparison.Ordinal);

        foreach (var source in viewModelPaths.Select(File.ReadAllText))
        {
            Assert.DoesNotContain("IAddToDownloadServiceFactory", source, StringComparison.Ordinal);
            Assert.DoesNotContain("SetDirectory", source, StringComparison.Ordinal);
            Assert.Contains("_downloadCoordinator.AddAsync(", source, StringComparison.Ordinal);
        }

        var publicView = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Views",
            "ViewPublicFavorites.axaml"));
        var privateView = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Views",
            "ViewMyFavorites.axaml"));
        Assert.Contains("SelectionMode=\"Multiple,Toggle\"", publicView, StringComparison.Ordinal);
        Assert.Contains("SelectionMode=\"Multiple,Toggle\"", privateView, StringComparison.Ordinal);
    }

    [Fact]
    public void PersonalMediaPagesUseCancellableSnapshotsAndSharedDownloadCoordination()
    {
        var viewModelPaths = new[]
        {
            Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "ViewModels", "MyToViewVideoViewModel.cs"),
            Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "ViewModels", "MyHistoryViewModel.cs")
        };
        var viewModelSource = string.Join(Environment.NewLine, viewModelPaths.Select(File.ReadAllText));
        var coordinatorSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Services",
            "Media",
            "PersonalMediaCoordinator.cs"));
        var toViewApiSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src",
            "DownKyi.Core",
            "BiliApi",
            "History",
            "ToView.cs"));

        Assert.DoesNotContain("Task.Run", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("App.PropertyChangeAsync", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("IPersonalMediaCoordinator", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("IContentDownloadCoordinator", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("AddRange", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Task.Run", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("await _client.", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("CancellationToken", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("CancellationToken cancellationToken = default", toViewApiSource, StringComparison.Ordinal);
        Assert.Contains("cancellationToken: cancellationToken", toViewApiSource, StringComparison.Ordinal);
        Assert.DoesNotContain("LoadMoreCommand => new(", viewModelSource, StringComparison.Ordinal);

        foreach (var source in viewModelPaths.Select(File.ReadAllText))
        {
            Assert.DoesNotContain("IAddToDownloadServiceFactory", source, StringComparison.Ordinal);
            Assert.DoesNotContain("SetDirectory", source, StringComparison.Ordinal);
            Assert.Contains("_downloadCoordinator.AddAsync(", source, StringComparison.Ordinal);
        }

        foreach (var viewName in new[] { "ViewMyToViewVideo.axaml", "ViewMyHistory.axaml" })
        {
            var viewSource = File.ReadAllText(Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "Views", viewName));
            Assert.Contains("SelectionMode=\"Multiple,Toggle\"", viewSource, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void UserSpacePagesUseCancellableSnapshotsWithoutWorkerThreadUiMutation()
    {
        var publicationPath = Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "ViewModels",
            "PublicationViewModel.cs");
        var publicationSearchPath = Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "ViewModels",
            "PublicationViewModel.Search.cs");
        var mySpacePath = Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "ViewModels",
            "MySpaceViewModel.cs");
        var bangumiPath = Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "ViewModels",
            "MyBangumiFollowViewModel.cs");
        var publicationSource = string.Join(
            Environment.NewLine,
            File.ReadAllText(publicationPath),
            File.ReadAllText(publicationSearchPath));
        var viewModelSource = string.Join(
            Environment.NewLine,
            publicationSource,
            File.ReadAllText(mySpacePath),
            File.ReadAllText(bangumiPath));
        var coordinatorSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Services",
            "UserSpace",
            "UserSpacePageCoordinator.cs"));

        Assert.DoesNotContain("Task.Run", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("App.PropertyChangeAsync", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("PropertyChangeAsync(", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("IUserSpacePageCoordinator", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("IContentDownloadCoordinator", File.ReadAllText(publicationPath), StringComparison.Ordinal);
        Assert.Contains("Medias.AddRange", publicationSource, StringComparison.Ordinal);
        Assert.Contains("CurrentChanging -=", publicationSource, StringComparison.Ordinal);
        Assert.Contains("LoadMyProfileAsync", File.ReadAllText(mySpacePath), StringComparison.Ordinal);
        Assert.Contains("LoadMyStatsAsync", File.ReadAllText(mySpacePath), StringComparison.Ordinal);
        Assert.Contains("LoadBangumiFollowPageAsync", File.ReadAllText(bangumiPath), StringComparison.Ordinal);
        Assert.DoesNotContain("Task.Run(async", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("await _client.", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("CancellationToken", coordinatorSource, StringComparison.Ordinal);

        foreach (var source in new[] { File.ReadAllText(publicationPath), File.ReadAllText(bangumiPath) })
        {
            Assert.DoesNotContain("IAddToDownloadServiceFactory", source, StringComparison.Ordinal);
            Assert.DoesNotContain("SetDirectory", source, StringComparison.Ordinal);
            Assert.Contains("_downloadCoordinator.AddAsync(", source, StringComparison.Ordinal);
        }

        var publicationView = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Views",
            "ViewPublication.axaml"));
        Assert.Contains("SelectionMode=\"Multiple,Toggle\"", publicationView, StringComparison.Ordinal);
        var bangumiView = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Views",
            "ViewMyBangumiFollow.axaml"));
        Assert.Contains("SelectionMode=\"Multiple,Toggle\"", bangumiView, StringComparison.Ordinal);

        foreach (var apiPath in new[]
                 {
                     Path.Combine(RepositoryRoot, "src", "DownKyi.Core", "BiliApi", "Users", "UserSpace.cs"),
                     Path.Combine(RepositoryRoot, "src", "DownKyi.Core", "BiliApi", "Users", "UserInfo.cs"),
                     Path.Combine(RepositoryRoot, "src", "DownKyi.Core", "BiliApi", "Users", "UserStatus.cs")
                 })
        {
            Assert.Contains("CancellationToken cancellationToken = default", File.ReadAllText(apiPath), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void MySpaceBindingStateRemainsSeparateFromItsWorkflowOwner()
    {
        var viewModelSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "ViewModels",
            "MySpaceViewModel.cs"));
        var stateSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "ViewModels",
            "MySpaceViewModel.State.cs"));

        Assert.Contains("IUserSpacePageCoordinator", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("ISettingsStore", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("ExecuteBackSpace", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("UpdateSpaceInfoAsync", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("OnNavigatedTo", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("_arrowBack", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "private ObservableCollection<SpaceItem> _statusList",
            viewModelSource,
            StringComparison.Ordinal);
        Assert.Contains("_arrowBack", stateSource, StringComparison.Ordinal);
        Assert.Contains(
            "private ObservableCollection<SpaceItem> _statusList",
            stateSource,
            StringComparison.Ordinal);
        Assert.Contains("ObservableCollection<SpaceItem>", stateSource, StringComparison.Ordinal);
        Assert.DoesNotContain("IUserSpacePageCoordinator", stateSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ISettingsStore", stateSource, StringComparison.Ordinal);
        Assert.DoesNotContain("CancellationTokenSource", stateSource, StringComparison.Ordinal);
    }

    [Fact]
    public void LegacyUpgradeDialogDelegatesMigrationAndOwnsCancellation()
    {
        var viewModelSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "ViewModels",
            "Dialogs",
            "UpgradingDialogViewModel.cs"));
        var coordinatorSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Services",
            "Migration",
            "LegacyUpgradeCoordinator.cs"));
        var dialogServiceSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Platform",
            "AvaloniaDialogService.cs"));

        Assert.Contains("ILegacyUpgradeCoordinator", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("CancellationTokenSource", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("_upgradeTask = UpgradeAsync", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("Task.WhenAll", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("cancellation.CancelAsync()", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("override async Task OnDialogClosedAsync()", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("_ = UpgradeAsync", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Task.Run", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("NrbfDecoder", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("SqliteDatabase", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ApplicationStorage", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Dispatcher.UIThread", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("DownloadListState", viewModelSource, StringComparison.Ordinal);

        Assert.Contains("await CompleteViewModelLifecycleAsync(viewModel)", dialogServiceSource,
            StringComparison.Ordinal);
        Assert.Contains("await viewModel.OnDialogClosedAsync()", dialogServiceSource,
            StringComparison.Ordinal);
        Assert.Contains("await asyncDisposable.DisposeAsync()", dialogServiceSource,
            StringComparison.Ordinal);

        Assert.Contains("Task.Run", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("CancellationToken", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("using var database", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("LegacyDownloadHistoryTaskFactory.Create", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("IDownloadHistoryService", coordinatorSource, StringComparison.Ordinal);
        Assert.DoesNotContain("DownloadTaskProjectionStore", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("ILogger<LegacyUpgradeCoordinator>", coordinatorSource, StringComparison.Ordinal);
        Assert.DoesNotContain("GetDownloadedAsync", coordinatorSource, StringComparison.Ordinal);
        Assert.DoesNotContain("LogManager.", coordinatorSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Console.", coordinatorSource, StringComparison.Ordinal);

        var databaseSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Infrastructure",
            "Storage",
            "Database",
            "SqliteDatabase.cs"));
        Assert.DoesNotContain("LogManager.", databaseSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Console.", databaseSource, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "DownKyi.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate the repository root.");
    }
}
