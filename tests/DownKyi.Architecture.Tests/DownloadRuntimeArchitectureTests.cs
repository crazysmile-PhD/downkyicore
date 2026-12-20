namespace DownKyi.Architecture.Tests;

public sealed class DownloadRuntimeArchitectureTests
{
    private static readonly string RepositoryRoot = FindRepositoryRoot();
    private static readonly string[] sourceArray = new[]
        {
            "DownloadArtifactWriter.cs", "DownloadDanmakuWriter.cs",
            "DownloadSubtitleWriter.cs", "DownloadMetadataWriter.cs"
        };

    [Fact]
    public void DownloadRuntimeDoesNotUseSynchronousAsyncWaits()
    {
        var files = Directory.EnumerateFiles(
            Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "Services", "Download"),
            "*.cs",
            SearchOption.AllDirectories);
        var forbidden = new[]
        {
            ".GetAwaiter().GetResult()",
            ".Wait()",
            "Task.Run(async",
            "HttpClient.Send(",
            "Request(url, parameters, retry - 1)"
        };

        var violations = files
            .SelectMany(path => forbidden
                .Where(token => File.ReadAllText(path).Contains(token, StringComparison.Ordinal))
                .Select(token => $"{Path.GetRelativePath(RepositoryRoot, path)} -> {token}"))
            .ToArray();

        Assert.True(violations.Length == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void DownloadRuntimeUsesOnlyTheBuiltinTransferBackend()
    {
        var directory = Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Services",
            "Download");
        var factorySource = File.ReadAllText(Path.Combine(directory, "DownloadRuntimeFactory.cs"));

        Assert.Contains("new BuiltinTransferBackend(", factorySource, StringComparison.Ordinal);
        Assert.DoesNotContain("Aria2TransferBackend", factorySource, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(directory, "Aria2TransferBackend.cs")));
        Assert.False(File.Exists(Path.Combine(directory, "CustomAriaDownloadService.cs")));
    }
    [Fact]
    public void OrchestratorUsesBoundedWorkersAndHasNoSynchronousPersistenceBridge()
    {
        var source = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Services",
            "Download",
            "Runtime", "DownloadOrchestrator.cs"));

        Assert.Contains("Channel.CreateBounded<DownloadTaskId>", source, StringComparison.Ordinal);
        Assert.Contains("Channel.CreateUnbounded<DownloadTaskId>", source, StringComparison.Ordinal);
        Assert.Contains("ForwardAdmissionsAsync", source, StringComparison.Ordinal);
        Assert.Contains("DownloadWorkerAsync", source, StringComparison.Ordinal);
        Assert.Contains("_executor.ExecuteAsync(taskId", source, StringComparison.Ordinal);
        Assert.DoesNotContain("_executor.ExecuteAsync(downloading", source, StringComparison.Ordinal);
        Assert.DoesNotContain("void PersistDownloadingState(", source, StringComparison.Ordinal);
        Assert.DoesNotContain("DownloadingItem", source, StringComparison.Ordinal);
        Assert.DoesNotContain("DispatchAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("_queuedDownloads", source, StringComparison.Ordinal);
        Assert.DoesNotContain("_downloadLists", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Task.Delay", source, StringComparison.Ordinal);

        var recoverySource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Services",
            "Download",
            "Runtime", "DownloadTaskShutdownRecovery.cs"));
        Assert.Contains("IDownloadTaskLookup", recoverySource, StringComparison.Ordinal);
        Assert.DoesNotContain("DownloadListState", recoverySource, StringComparison.Ordinal);
        Assert.DoesNotContain("DownloadingItem", recoverySource, StringComparison.Ordinal);
    }

    [Fact]
    public void SchedulerPauseGateHasOneRuntimeOwner()
    {
        var directory = Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Services", "Download");
        var orchestratorSource = File.ReadAllText(Path.Combine(
            directory,
            "Runtime", "DownloadOrchestrator.cs"));
        var coordinatorSource = File.ReadAllText(Path.Combine(
            directory,
            "Presentation", "DownloadManagerCoordinator.cs"));
        var gatewaySource = File.ReadAllText(Path.Combine(
            directory,
            "Runtime", "DownloadTaskQueueGateway.cs"));

        Assert.Contains("BeginPauseIntent", orchestratorSource, StringComparison.Ordinal);
        Assert.Contains("WaitForExecutionAdmissionAsync", orchestratorSource, StringComparison.Ordinal);
        Assert.Contains("_pauseOwnedTasks", orchestratorSource, StringComparison.Ordinal);
        Assert.Contains("_schedulerControl.PauseAllAsync", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("_schedulerControl.ResumeAllAsync", coordinatorSource, StringComparison.Ordinal);
        Assert.DoesNotContain("_dispatchBlocked", coordinatorSource, StringComparison.Ordinal);
        Assert.DoesNotContain("_pauseOwnedTasks", coordinatorSource, StringComparison.Ordinal);
        Assert.DoesNotContain("_dispatchBlocked", gatewaySource, StringComparison.Ordinal);
        Assert.DoesNotContain("_pauseOwnedTasks", gatewaySource, StringComparison.Ordinal);
    }

    [Fact]
    public void CommittedQueueHandoffCompensationHasOneDesktopOwner()
    {
        var directory = Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop", "Services", "Download");
        var dispatcherSource = File.ReadAllText(Path.Combine(
            directory,
            "Runtime", "DownloadCommittedTaskDispatcher.cs"));
        var admissionSource = File.ReadAllText(Path.Combine(
            directory,
            "Planning", "DownloadTaskAdmissionService.cs"));
        var managerSource = File.ReadAllText(Path.Combine(
            directory,
            "Presentation", "DownloadManagerCoordinator.cs"));
        var bootstrapSource = File.ReadAllText(Path.Combine(
            directory,
            "Runtime", "DownloadBootstrapHostedService.cs"));

        Assert.Contains("_taskQueue.EnqueueAsync(taskId, CancellationToken.None)", dispatcherSource,
            StringComparison.Ordinal);
        Assert.Contains("catch (DownloadRuntimeUnavailableException)", dispatcherSource,
            StringComparison.Ordinal);
        Assert.Contains("_stateWriter.FailRuntimeUnavailableAsync(", dispatcherSource,
            StringComparison.Ordinal);
        Assert.Contains("_runtimeAvailability.EnsureAcceptingTasks();", admissionSource,
            StringComparison.Ordinal);
        Assert.Contains("_runtimeAvailability.EnsureAcceptingTasks();", managerSource,
            StringComparison.Ordinal);
        Assert.Contains("_committedTaskDispatcher.EnqueueCommittedAsync(", admissionSource,
            StringComparison.Ordinal);
        Assert.Contains("_committedTaskDispatcher.EnqueueCommittedAsync(", managerSource,
            StringComparison.Ordinal);
        Assert.DoesNotContain("catch (DownloadRuntimeUnavailableException)", admissionSource,
            StringComparison.Ordinal);
        Assert.DoesNotContain("catch (DownloadRuntimeUnavailableException)", managerSource,
            StringComparison.Ordinal);
        Assert.DoesNotContain("FailRuntimeUnavailableAsync(", admissionSource,
            StringComparison.Ordinal);
        Assert.DoesNotContain("FailRuntimeUnavailableAsync(", managerSource,
            StringComparison.Ordinal);
        Assert.DoesNotContain("DownloadCommittedTaskDispatcher", bootstrapSource,
            StringComparison.Ordinal);
        Assert.Contains("FailRuntimeUnavailableIfDispatchableAsync(", bootstrapSource,
            StringComparison.Ordinal);
    }

    [Fact]
    public void DownloadArtifactsAndTaskStateHaveDedicatedOwners()
    {
        var directory = Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "Services", "Download");
        var pipelineSource = File.ReadAllText(Path.Combine(directory, "Runtime", "DownloadPipeline.cs"))
            .Replace("\r\n", "\n", StringComparison.Ordinal);
        var artifactSource = string.Join("\n", sourceArray.Select(file => File.ReadAllText(Path.Combine(directory, "Artifacts", file))));
        var artifactStageSource = File.ReadAllText(Path.Combine(
            directory,
            "Runtime", "DownloadArtifactsStage.cs"));
        var stateSource = File.ReadAllText(Path.Combine(directory, "Runtime", "DownloadTaskStateWriter.cs"));
        var factorySource = File.ReadAllText(Path.Combine(directory, "DownloadRuntimeFactory.cs"));

        Assert.Contains("IReadOnlyList<IDownloadPipelineStage>", pipelineSource, StringComparison.Ordinal);
        Assert.DoesNotContain("DownloadArtifactWriter", pipelineSource, StringComparison.Ordinal);
        Assert.DoesNotContain("VideoStreamApi.GetSubtitle", pipelineSource, StringComparison.Ordinal);
        Assert.DoesNotContain("BilibiliDanmakuConverter", pipelineSource, StringComparison.Ordinal);
        Assert.DoesNotContain("XmlWriter.Create", pipelineSource, StringComparison.Ordinal);
        Assert.DoesNotContain("UpdateDownloadingAsync", pipelineSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Microsoft.Data.Sqlite", pipelineSource, StringComparison.Ordinal);

        Assert.Contains("client.GetSubtitleSelectionAsync", artifactSource, StringComparison.Ordinal);
        Assert.Contains("new BilibiliDanmakuConverter()", artifactSource, StringComparison.Ordinal);
        Assert.Contains("XmlWriter.Create", artifactSource, StringComparison.Ordinal);
        Assert.Contains("DownloadArtifactWriter _artifactWriter", artifactStageSource, StringComparison.Ordinal);
        Assert.Contains("IDownloadTaskStateService _tasks", stateSource, StringComparison.Ordinal);
        Assert.DoesNotContain("DownloadingItem", stateSource, StringComparison.Ordinal);
        Assert.Contains("new DownloadArtifactWriter(", factorySource, StringComparison.Ordinal);
        Assert.Contains(
            "new DownloadArtifactsStage(artifactWriter, presenter)",
            factorySource,
            StringComparison.Ordinal);
        Assert.DoesNotContain("_fileService.PublishAsync", artifactStageSource, StringComparison.Ordinal);
    }

    [Fact]
    public void DownloadRuntimeUsesInjectedListAndStorageOwners()
    {
        var directory = Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "Services", "Download");
        var violations = Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories)
            .Select(path => new
            {
                Path = path,
                Source = File.ReadAllText(path)
            })
            .Where(file => file.Source.Contains("App.Current.Container.Resolve", StringComparison.Ordinal)
                || file.Source.Contains("App.DownloadingList", StringComparison.Ordinal)
                || file.Source.Contains("App.DownloadedList", StringComparison.Ordinal))
            .Select(file => Path.GetRelativePath(RepositoryRoot, file.Path))
            .ToArray();

        Assert.True(violations.Length == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void DesktopDownloadConsumersUseNarrowTaskCapabilities()
    {
        var directory = Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "Services", "Download");
        var violations = Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories)
            .Where(path => !string.Equals(
                Path.GetFileName(path),
                "DownloadComposition.cs",
                StringComparison.Ordinal))
            .Where(path => File.ReadAllText(path).Contains(
                "IDownloadTaskApplicationService",
                StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(RepositoryRoot, path))
            .ToArray();

        Assert.True(violations.Length == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void DesktopProjectionUsesTheApplicationStoreWithoutOwningSqlite()
    {
        var directory = Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "Services", "Download");
        var projectionSource = File.ReadAllText(Path.Combine(
            directory,
            "Presentation", "DownloadTaskProjectionStore.cs"));
        var reverseWrites = Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories)
            .Where(path =>
            {
                var source = File.ReadAllText(path);
                return source.Contains(".Downloading.DownloadStatus =", StringComparison.Ordinal)
                       || source.Contains(".Downloading.Gid =", StringComparison.Ordinal)
                       || source.Contains(".Downloading.DownloadFiles.", StringComparison.Ordinal)
                       || source.Contains(".Downloading.DownloadedFiles.", StringComparison.Ordinal);
            })
            .Select(path => Path.GetRelativePath(RepositoryRoot, path))
            .ToArray();
        var compositionSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Services", "Download",
            "DownloadComposition.cs"));

        Assert.False(File.Exists(Path.Combine(directory, "DownloadStorageService.cs")));
        Assert.Contains("IDownloadTaskCatalog _tasks", projectionSource, StringComparison.Ordinal);
        Assert.DoesNotContain("DownloadTask.Restore", projectionSource, StringComparison.Ordinal);
        Assert.DoesNotContain("SqliteConnection", projectionSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Microsoft.Data.Sqlite", projectionSource, StringComparison.Ordinal);
        Assert.True(reverseWrites.Length == 0, string.Join(Environment.NewLine, reverseWrites));
        Assert.Contains(
            "AddSingleton<DownloadTaskProjectionStore>()",
            compositionSource,
            StringComparison.Ordinal);
    }

    [Fact]
    public void DownloadRuntimeUsesInjectedSettingsAndDiagnosticOwners()
    {
        var directory = Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "Services", "Download");
        string[] runtimeOwners =
        [
            "DownloadRuntimeFactory.cs",
            "Runtime/DownloadOrchestrator.cs",
            "Runtime/DownloadPipeline.cs",
            "Artifacts/DownloadArtifactWriter.cs",
            "Artifacts/DownloadDanmakuWriter.cs",
            "Artifacts/DownloadSubtitleWriter.cs",
            "Artifacts/DownloadMetadataWriter.cs",
            "Runtime/DownloadTaskStateWriter.cs",
            "Transfer/BuiltinTransferBackend.cs",
            "Transfer/DownloadDiagnosticLogger.cs"
        ];
        var violations = runtimeOwners
            .Select(file => Path.Combine(directory, file))
            .Where(path => File.ReadAllText(path).Contains("SettingsManager.Instance", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(RepositoryRoot, path))
            .ToArray();
        var diagnosticSource = File.ReadAllText(Path.Combine(directory, "Transfer", "DownloadDiagnosticLogger.cs"));
        var compositionSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Services", "Download",
            "DownloadComposition.cs"));

        Assert.True(violations.Length == 0, string.Join(Environment.NewLine, violations));
        Assert.Contains("sealed class DownloadDiagnosticLogger", diagnosticSource, StringComparison.Ordinal);
        Assert.DoesNotContain("static class DownloadDiagnosticLogger", diagnosticSource, StringComparison.Ordinal);
        Assert.Contains("AddSingleton<DownloadDiagnosticLogger>()", compositionSource, StringComparison.Ordinal);
    }

    [Fact]
    public void DownloadManagerUsesCoordinatorAndInjectedRuntimeBoundaries()
    {
        var directory = Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "Services", "Download");
        var violations = Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories)
            .Where(path =>
            {
                var source = File.ReadAllText(path);
                return source.Contains("LogManager.", StringComparison.Ordinal)
                       || source.Contains("Console.Print", StringComparison.Ordinal);
            })
            .Select(path => Path.GetRelativePath(RepositoryRoot, path))
            .ToArray();
        var taskFileSource = File.ReadAllText(Path.Combine(directory, "Artifacts", "DownloadTaskFileService.cs"));
        var viewModelSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "ViewModels",
            "DownloadManager",
            "DownloadingViewModel.cs"));
        var finishedViewModelSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "ViewModels",
            "DownloadManager",
            "DownloadFinishedViewModel.cs"));
        var itemSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "ViewModels",
            "DownloadManager",
            "DownloadingItem.cs"));
        var viewSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Views",
            "DownloadManager",
            "ViewDownloading.axaml"));
        var coordinatorSource = File.ReadAllText(Path.Combine(
            directory,
            "Presentation", "DownloadManagerCoordinator.cs"));
        var compositionSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Services", "Download",
            "DownloadComposition.cs"));

        Assert.True(violations.Length == 0, string.Join(Environment.NewLine, violations));
        Assert.Contains("sealed class DownloadTaskFileService", taskFileSource, StringComparison.Ordinal);
        Assert.DoesNotContain("static class DownloadTaskFileService", taskFileSource, StringComparison.Ordinal);
        Assert.Contains("IDownloadManagerCoordinator _downloadManagerCoordinator", viewModelSource, StringComparison.Ordinal);
        Assert.Contains("IDownloadManagerCoordinator _downloadManagerCoordinator", finishedViewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("DownloadStorageService", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("DownloadTaskFileService", viewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("DownloadStorageService", finishedViewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("File.", finishedViewModelSource, StringComparison.Ordinal);
        Assert.DoesNotContain("StartOrPauseCommand", itemSource, StringComparison.Ordinal);
        Assert.Contains("ToggleDownloadingCommand", viewSource, StringComparison.Ordinal);
        Assert.Contains("DownloadFileDeletionResult", taskFileSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Downloading.DownloadStatus =", taskFileSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Downloading.Gid =", taskFileSource, StringComparison.Ordinal);
        Assert.Contains("_stateWriter.CancelAsync", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("_stateWriter.DeleteAsync", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("DeleteGeneratedFilesAsync", coordinatorSource, StringComparison.Ordinal);
        Assert.Contains("AddSingleton<DownloadTaskFileService>()", compositionSource, StringComparison.Ordinal);
        Assert.Contains(
            "AddSingleton<IDownloadManagerCoordinator, DownloadManagerCoordinator>()",
            compositionSource,
            StringComparison.Ordinal);
    }

    [Fact]
    public void BuiltinRuntimeUsesTypedLoggingAndNoopEmergencyCleanup()
    {
        var compositionSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Services", "Download",
            "DownloadComposition.cs"));
        var lifecycleSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Platform",
            "AvaloniaApplicationLifecycle.cs"));

        Assert.Contains("BuiltinDownloadEmergencyCleanup", compositionSource, StringComparison.Ordinal);
        Assert.Contains("IDownloadEmergencyCleanup", lifecycleSource, StringComparison.Ordinal);
        Assert.Contains("_downloadEmergencyCleanup.KillTrackedRuntime", lifecycleSource,
            StringComparison.Ordinal);
    }

    [Fact]
    public void DownloadBootstrapUsesExplicitRuntimeAndUiBoundaries()
    {
        var source = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Services",
            "Download",
            "Runtime", "DownloadBootstrapHostedService.cs"));

        Assert.Contains("IDownloadRuntimeFactory", source, StringComparison.Ordinal);
        Assert.Contains("QueueStartupTasksAsync", source, StringComparison.Ordinal);
        Assert.Contains("runtime.EnqueueAsync(taskId", source, StringComparison.Ordinal);
        Assert.Contains("IReadOnlyList<DownloadTask> tasks", source, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "new DownloadTaskId(item.DownloadBase.Id)",
            source,
            StringComparison.Ordinal);
        Assert.Contains("IUiDispatcher", source, StringComparison.Ordinal);
        Assert.Contains("Task.WhenAll(stopTasks)", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Dispatcher.UIThread", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Container.Resolve", source, StringComparison.Ordinal);
    }

    [Fact]
    public void DownloadRuntimeProjectsCollectionsThroughInjectedUiDispatcher()
    {
        var source = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Services",
            "Download",
            "Presentation", "DownloadCompletionProjector.cs"));

        Assert.Contains("IUiDispatcher", source, StringComparison.Ordinal);
        Assert.Contains("return _uiDispatcher.InvokeAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("App.PropertyChange", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Dispatcher.UIThread", source, StringComparison.Ordinal);
    }

    [Fact]
    public void RuntimeApisUseTaskIdentityAndTransferCallbacksInsteadOfUiItems()
    {
        var directory = Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "Services", "Download");
        var pipelineSource = File.ReadAllText(Path.Combine(directory, "Runtime", "DownloadPipeline.cs"))
            .Replace("\r\n", "\n", StringComparison.Ordinal);
        var transferSource = File.ReadAllText(Path.Combine(directory, "Transfer", "ITransferBackend.cs"));

        Assert.Contains("public async Task ExecuteAsync(\n        DownloadTaskId taskId", pipelineSource, StringComparison.Ordinal);
        Assert.Contains("public Task MarkFailedAsync(", pipelineSource, StringComparison.Ordinal);
        Assert.DoesNotContain("internal async Task ExecuteAsync(\n        DownloadingItem", pipelineSource, StringComparison.Ordinal);
        Assert.DoesNotContain("CancellationToken? CancellationToken", pipelineSource, StringComparison.Ordinal);
        Assert.DoesNotContain("CancellationToken.GetValueOrDefault", pipelineSource, StringComparison.Ordinal);
        Assert.DoesNotContain("DownloadingList.Any", pipelineSource, StringComparison.Ordinal);
        Assert.DoesNotContain("DownloadingItem Download", transferSource, StringComparison.Ordinal);
        Assert.Contains("DownloadTaskId TaskId", transferSource, StringComparison.Ordinal);
        Assert.Contains("Func<DownloadProgress, CancellationToken, Task> PersistProgressAsync", transferSource, StringComparison.Ordinal);
    }

    [Fact]
    public void ExecutionContextAndStagesUseImmutableInputInsteadOfUiOrFullSettingsGraphs()
    {
        var directory = Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "Services", "Download");
        string[] executionFiles =
        [
            "Runtime/DownloadExecutionContext.cs",
            "Runtime/ResolvePlaybackStage.cs",
            "Planning/DownloadPlaybackResolver.cs",
            "Runtime/DownloadMediaStage.cs",
            "Runtime/DownloadArtifactsStage.cs",
            "Artifacts/DownloadArtifactWriter.cs",
            "Artifacts/DownloadDanmakuWriter.cs",
            "Artifacts/DownloadSubtitleWriter.cs",
            "Artifacts/DownloadMetadataWriter.cs",
            "Runtime/MuxStage.cs",
            "Runtime/ValidateStage.cs",
            "Runtime/FinalizeStage.cs"
        ];
        var violations = executionFiles
            .Select(file => new
            {
                File = file,
                Source = File.ReadAllText(Path.Combine(directory, file))
            })
            .Where(item =>
                item.Source.Contains("DownloadingItem", StringComparison.Ordinal) ||
                System.Text.RegularExpressions.Regex.IsMatch(
                    item.Source,
                    @"\bApplicationSettings\b",
                    System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            .Select(item => item.File)
            .ToArray();
        var contextSource = File.ReadAllText(Path.Combine(directory, "Runtime", "DownloadExecutionContext.cs"));
        var factorySource = File.ReadAllText(Path.Combine(directory, "Runtime", "DownloadExecutionContextFactory.cs"));
        var resolverSource = File.ReadAllText(Path.Combine(directory, "Planning", "DownloadPlaybackResolver.cs"));
        var mediaContractSource = File.ReadAllText(Path.Combine(directory, "Planning", "DownloadMediaContract.cs"));

        Assert.Empty(violations);
        Assert.All(executionFiles, file =>
        {
            var source = File.ReadAllText(Path.Combine(directory, file));
            Assert.DoesNotContain("context.Downloading", source, StringComparison.Ordinal);
            Assert.DoesNotContain("context.Settings", source, StringComparison.Ordinal);
        });
        Assert.Contains("DownloadExecutionInput Input", contextSource, StringComparison.Ordinal);
        Assert.Contains("CompletedTransferKeys", contextSource, StringComparison.Ordinal);
        Assert.DoesNotContain("PlayUrl? playUrl", contextSource, StringComparison.Ordinal);
        Assert.Contains("GetRequiredSnapshot(taskId)", factorySource, StringComparison.Ordinal);
        Assert.Contains("task.Transfer.CompletedFileKeys", factorySource, StringComparison.Ordinal);
        Assert.DoesNotContain("GetRequiredDownloadingProjection", factorySource, StringComparison.Ordinal);
        Assert.DoesNotContain("projection.PlayUrl", factorySource, StringComparison.Ordinal);
        Assert.DoesNotContain("PlayUrl", factorySource, StringComparison.Ordinal);
        var resolveSource = File.ReadAllText(Path.Combine(directory, "Runtime", "ResolvePlaybackStage.cs"));
        Assert.Contains("context.PlayUrl = null;", resolveSource, StringComparison.Ordinal);
        Assert.Contains("RestoreCompletedDashTransfers(context);", resolveSource,
            StringComparison.Ordinal);
        Assert.True(
            resolveSource.IndexOf("RestoreCompletedDashTransfers(context);", StringComparison.Ordinal)
            < resolveSource.IndexOf("_playbackResolver.ResolveAsync(", StringComparison.Ordinal),
            "Completed DASH transfers must be restored before playback is resolved.");
        Assert.Contains("if (!context.NeedsPendingMedia)", resolveSource, StringComparison.Ordinal);
        Assert.Contains("_playbackResolver.ResolveAsync(", resolveSource, StringComparison.Ordinal);
        Assert.Contains("context.NeedsPendingAudio", resolverSource, StringComparison.Ordinal);
        Assert.Contains("context.NeedsPendingVideo", resolverSource, StringComparison.Ordinal);
        Assert.Contains("OperationResult<PlayUrl>", resolverSource, StringComparison.Ordinal);
        Assert.Contains("catch (PlaybackUnavailableException", resolverSource,
            StringComparison.Ordinal);
        Assert.Contains("DownloadMediaContract.SelectionUnavailable", resolverSource,
            StringComparison.Ordinal);
        Assert.Contains("\"download.playback.selection-unavailable\"", mediaContractSource,
            StringComparison.Ordinal);
        Assert.Contains("OperationResult.Failure<DownloadStageResult>(playback.Error!)", resolveSource,
            StringComparison.Ordinal);
        Assert.DoesNotContain("catch (BilibiliApiResponseException", resolverSource,
            StringComparison.Ordinal);
        Assert.DoesNotContain("context.PlayUrl != null", resolveSource, StringComparison.Ordinal);
        Assert.DoesNotContain("projection.DownloadBase", factorySource, StringComparison.Ordinal);
        Assert.DoesNotContain("projection.Downloading", factorySource, StringComparison.Ordinal);
        Assert.DoesNotContain("projection.Metadata", factorySource, StringComparison.Ordinal);
    }

    [Fact]
    public void RequestedContentMagicKeysStayInTheCompatibilityCodec()
    {
        var allowedFiles = new HashSet<string>(StringComparer.Ordinal)
        {
            "src/DownKyi.Domain/Downloads/DownloadContentSelection.cs"
        };
        var magicKeys = new[]
        {
            "\"downloadAudio\"",
            "\"downloadVideo\"",
            "\"downloadDanmaku\"",
            "\"downloadSubtitle\"",
            "\"downloadCover\""
        };
        var unexpectedFiles = Directory
            .EnumerateFiles(Path.Combine(RepositoryRoot, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(file => magicKeys.Any(key => File.ReadAllText(file).Contains(key, StringComparison.Ordinal)))
            .Select(file => Path.GetRelativePath(RepositoryRoot, file).Replace('\\', '/'))
            .Where(file => !allowedFiles.Contains(file))
            .Order(StringComparer.Ordinal)
            .ToArray();
        var planSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src",
            "DownKyi.Domain",
            "Downloads",
            "DownloadPlan.cs"));
        var addSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src",
            "DownKyi.Desktop",
            "Services",
            "Download",
            "Planning", "AddToDownloadService.cs"));
        var dialogSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src",
            "DownKyi.Desktop",
            "ViewModels",
            "Dialogs",
            "DownloadSetterViewModel.cs"));
        var dialogContractSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src",
            "DownKyi.Desktop",
            "Services",
            "Download",
            "Presentation", "DownloadSettingsDialog.cs"));

        Assert.Empty(unexpectedFiles);
        Assert.Contains("DownloadContentSelection RequestedContent", planSource, StringComparison.Ordinal);
        Assert.DoesNotContain("RequestedAssets", planSource, StringComparison.Ordinal);
        Assert.Contains("DownloadSettingsDialog.DecodeResult", addSource, StringComparison.Ordinal);
        Assert.DoesNotContain("FromLegacyMap", addSource, StringComparison.Ordinal);
        Assert.Contains("DownloadSettingsDialog.EncodeResult", dialogSource, StringComparison.Ordinal);
        Assert.DoesNotContain(".ToLegacyMap()", dialogSource, StringComparison.Ordinal);
        Assert.Contains("SubtitleDiscoveryParameter", dialogContractSource, StringComparison.Ordinal);
        Assert.Contains("SubtitleTrackDiscoveryStatus", dialogContractSource, StringComparison.Ordinal);
        Assert.Contains("ResultParameter", dialogContractSource, StringComparison.Ordinal);
    }

    [Fact]
    public void PauseIsAcknowledgedOnlyAfterTheTransferWorkerStops()
    {
        var directory = Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "Services", "Download");
        var stateSource = File.ReadAllText(Path.Combine(directory, "Runtime", "DownloadTaskStateWriter.cs"));
        var orchestratorSource = File.ReadAllText(Path.Combine(directory, "Runtime", "DownloadOrchestrator.cs"));
        var pipelineSource = File.ReadAllText(Path.Combine(directory, "Runtime", "DownloadPipeline.cs"));
        var mediaStageSource = File.ReadAllText(Path.Combine(directory, "Runtime", "DownloadMediaStage.cs"));
        var builtinSource = File.ReadAllText(Path.Combine(directory, "Transfer", "BuiltinTransferBackend.cs"));
        var attemptSource = File.ReadAllText(Path.Combine(directory, "Transfer", "DownloadTransferAttempt.cs"));

        Assert.DoesNotContain("paused.Phase == DownloadPhase.Pausing", stateSource, StringComparison.Ordinal);
        Assert.Contains("ConfirmPauseAfterWorkerStopsAsync", orchestratorSource, StringComparison.Ordinal);
        Assert.Contains("_stateWriter.ConfirmPausedIfPausingAsync", orchestratorSource, StringComparison.Ordinal);
        Assert.DoesNotContain("_tasks.FindAsync(taskId, CancellationToken.None)", orchestratorSource,
            StringComparison.Ordinal);
        Assert.Contains("_stateWriter.FailIfRunnableAsync", pipelineSource, StringComparison.Ordinal);
        Assert.Contains("result.Outcome == DownloadTransferOutcome.Paused", mediaStageSource, StringComparison.Ordinal);
        Assert.Contains("return DownloadTransferResult.Paused()", builtinSource, StringComparison.Ordinal);
        Assert.True(
            attemptSource.IndexOf("if (request.IsPauseRequested())", StringComparison.Ordinal) <
            attemptSource.IndexOf("request.EnsureActive();", StringComparison.Ordinal));
        Assert.DoesNotContain("request.PersistProgressAsync", builtinSource, StringComparison.Ordinal);
    }

    [Fact]
    public void DownloadPipelineOnlyOrdersTypedStages()
    {
        var directory = Path.Combine(RepositoryRoot, "src", "DownKyi.Desktop", "Services", "Download");
        var pipelineSource = File.ReadAllText(Path.Combine(directory, "Runtime", "DownloadPipeline.cs"));
        var factorySource = File.ReadAllText(Path.Combine(directory, "DownloadRuntimeFactory.cs"));
        var compositionSource = File.ReadAllText(Path.Combine(directory, "DownloadComposition.cs"));
        var mediaSource = File.ReadAllText(Path.Combine(directory, "Runtime", "DownloadMediaStage.cs"));
        var muxSource = File.ReadAllText(Path.Combine(directory, "Runtime", "MuxStage.cs"));
        var artifactInvalidatorSource = File.ReadAllText(Path.Combine(
            directory,
            "Artifacts", "DownloadTransferArtifactInvalidator.cs"));
        var transferKeySource = File.ReadAllText(Path.Combine(directory, "Transfer", "DownloadTransferKey.cs"));
        string[] stageNames =
        [
            "ResolvePlaybackStage",
            "DownloadMediaStage",
            "DownloadArtifactsStage",
            "MuxStage",
            "ValidateStage",
            "FinalizeStage",
            "InteractiveDownloadStage"
        ];

        Assert.Contains("foreach (var stage in stages)", pipelineSource, StringComparison.Ordinal);
        Assert.Contains("if (!result.IsSuccess)", pipelineSource, StringComparison.Ordinal);
        Assert.Contains(
            "return new DownloadStageRunResult(result, stage.Name);",
            pipelineSource,
            StringComparison.Ordinal);
        Assert.Contains("OperationResult<DownloadStageResult>", File.ReadAllText(Path.Combine(
            directory,
            "Runtime", "IDownloadPipelineStage.cs")), StringComparison.Ordinal);
        Assert.DoesNotContain("DownloadingItem", pipelineSource, StringComparison.Ordinal);
        Assert.DoesNotContain("DictionaryResource", pipelineSource, StringComparison.Ordinal);
        Assert.DoesNotContain("FfmpegProcessor", pipelineSource, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop",
            "Models",
            "VideoPlayUrlBasic.cs")));
        Assert.Contains("DownloadTransferKey.Create", mediaSource, StringComparison.Ordinal);
        Assert.DoesNotContain("GetHashCode", mediaSource, StringComparison.Ordinal);
        Assert.DoesNotContain("GetHashCode", transferKeySource, StringComparison.Ordinal);
        Assert.Equal(
            3,
            System.Text.RegularExpressions.Regex.Count(
                muxSource,
                "overwriteDestination: false",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant));
        Assert.Contains(
            "_artifactInvalidator.InvalidateAsync",
            mediaSource,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "InvalidateCompletedFilesAsync",
            muxSource,
            StringComparison.Ordinal);
        Assert.Contains("GetPreferredUsableCoverFile", muxSource, StringComparison.Ordinal);
        Assert.Contains("\"download.cover.convert\"", muxSource, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "InvalidateCompletedFileAsync",
            mediaSource,
            StringComparison.Ordinal);
        Assert.Contains(
            "DownloadTransferFileCleanup.DeleteInvalidArtifacts",
            artifactInvalidatorSource,
            StringComparison.Ordinal);
        Assert.Contains(
            "_stateWriter.InvalidateCompletedFilesAsync",
            artifactInvalidatorSource,
            StringComparison.Ordinal);
        Assert.Contains(
            "services.AddSingleton<DownloadTransferArtifactInvalidator>()",
            compositionSource,
            StringComparison.Ordinal);
        Assert.Contains(
            "DownloadTransferArtifactInvalidator artifactInvalidator",
            factorySource,
            StringComparison.Ordinal);
        Assert.True(
            artifactInvalidatorSource.IndexOf(
                "DownloadTransferFileCleanup.DeleteInvalidArtifacts",
                StringComparison.Ordinal) <
            artifactInvalidatorSource.IndexOf(
                "_stateWriter.InvalidateCompletedFilesAsync",
                StringComparison.Ordinal));

        foreach (var stageName in stageNames)
        {
            var stagePath = Path.Combine(directory, "Runtime", $"{stageName}.cs");
            Assert.True(File.Exists(stagePath), $"Missing pipeline stage: {stageName}");
            var stageSource = File.ReadAllText(stagePath);
            Assert.DoesNotContain("DictionaryResource", stageSource, StringComparison.Ordinal);
            Assert.DoesNotContain("DownloadListState", stageSource, StringComparison.Ordinal);
            Assert.DoesNotContain("ImmutableObservableCollection", stageSource, StringComparison.Ordinal);
            Assert.DoesNotContain("DownKyi.ViewModels", stageSource, StringComparison.Ordinal);
            Assert.DoesNotContain("Microsoft.Data.Sqlite", stageSource, StringComparison.Ordinal);

        }

        Assert.Contains("var mediaStage = new DownloadMediaStage(", factorySource, StringComparison.Ordinal);
        Assert.Contains("var muxStage = new MuxStage(", factorySource, StringComparison.Ordinal);
        Assert.Contains("new InteractiveDownloadStage(", factorySource, StringComparison.Ordinal);
        Assert.Contains("_interactive.ExecuteAsync(context, cancellationToken)", pipelineSource, StringComparison.Ordinal);
        var stagesStart = factorySource.IndexOf("IDownloadPipelineStage[] stages =", StringComparison.Ordinal);
        Assert.True(stagesStart >= 0, "Missing pipeline stage list.");
        var stagesEnd = factorySource.IndexOf("];", stagesStart, StringComparison.Ordinal);
        Assert.True(stagesEnd > stagesStart, "Missing pipeline stage list terminator.");
        var stageList = factorySource[stagesStart..stagesEnd];
        string[] stageEntries =
        [
            "new ResolvePlaybackStage(", "mediaStage,", "new DownloadArtifactsStage(",
            "muxStage,", "new ValidateStage(", "new FinalizeStage("
        ];
        var previousIndex = -1;
        foreach (var entry in stageEntries)
        {
            var currentIndex = stageList.IndexOf(entry, StringComparison.Ordinal);
            Assert.True(currentIndex > previousIndex, $"{entry} is missing or out of order.");
            previousIndex = currentIndex;
        }
    }

    [Fact]
    public void TransferInputCleanupOccursOnlyAfterDurableCompletion()
    {
        var downloadDirectory = Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop", "Services", "Download");
        var processorSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Infrastructure", "FFmpeg", "FfmpegProcessor.cs"));
        var concatSource = File.ReadAllText(Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Infrastructure", "FFmpeg", "FfmpegConcatRuntime.cs"));
        var finalizeSource = File.ReadAllText(Path.Combine(
            downloadDirectory,
            "Runtime", "FinalizeStage.cs"));
        var bootstrapSource = File.ReadAllText(Path.Combine(
            downloadDirectory,
            "Runtime", "DownloadBootstrapHostedService.cs"));
        var stagingSource = File.ReadAllText(Path.Combine(
            downloadDirectory,
            "Artifacts", "DownloadTaskStaging.cs"));

        Assert.DoesNotContain("DeleteInput", processorSource, StringComparison.Ordinal);
        Assert.DoesNotContain("DeleteSourceSegments", concatSource, StringComparison.Ordinal);
        Assert.True(
            finalizeSource.IndexOf("_stateWriter.CompleteAsync", StringComparison.Ordinal) <
            finalizeSource.IndexOf("_fileService.CleanupStaging", StringComparison.Ordinal));
        Assert.DoesNotContain("DeleteTransferFilesAsync", finalizeSource, StringComparison.Ordinal);
        Assert.DoesNotContain("CleanupStale", bootstrapSource, StringComparison.Ordinal);
        Assert.DoesNotContain("CleanupStale", stagingSource, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidationOwnsThePermanentPublicationGateAndInvalidArtifactCleanup()
    {
        var directory = Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop", "Services", "Download");
        var artifactStage = File.ReadAllText(Path.Combine(directory, "Runtime", "DownloadArtifactsStage.cs"));
        var validateStage = File.ReadAllText(Path.Combine(directory, "Runtime", "ValidateStage.cs"));
        var finalizeStage = File.ReadAllText(Path.Combine(directory, "Runtime", "FinalizeStage.cs"));
        var pipeline = File.ReadAllText(Path.Combine(directory, "Runtime", "DownloadPipeline.cs"));
        var fileService = File.ReadAllText(Path.Combine(directory, "Artifacts", "DownloadTaskFileService.cs"));
        var factory = File.ReadAllText(Path.Combine(directory, "DownloadRuntimeFactory.cs"));

        Assert.Contains("context.RecordUnpublishedArtifact", artifactStage, StringComparison.Ordinal);
        Assert.DoesNotContain("PublishAsync(", artifactStage, StringComparison.Ordinal);
        Assert.Contains("OperationErrorKind.Validation", validateStage, StringComparison.Ordinal);
        Assert.Contains("context.UnpublishedArtifacts", validateStage, StringComparison.Ordinal);
        Assert.Contains("context.MarkArtifactsValidated()", validateStage, StringComparison.Ordinal);
        Assert.Contains("context.UnpublishedArtifacts", finalizeStage, StringComparison.Ordinal);
        Assert.Contains("if (!context.ArtifactsValidated)", finalizeStage, StringComparison.Ordinal);
        Assert.Contains("_fileService.PublishAsync", finalizeStage, StringComparison.Ordinal);
        Assert.Contains("if (!context.ArtifactsValidated)", fileService, StringComparison.Ordinal);
        Assert.Contains("download.publish.invalid", fileService, StringComparison.Ordinal);
        Assert.Contains("DeleteUnpublishedArtifactsAsync", pipeline, StringComparison.Ordinal);
        Assert.Contains("DiscardUnpublishedArtifactsAndFailAsync", pipeline, StringComparison.Ordinal);
        Assert.True(
            factory.IndexOf("new ValidateStage", StringComparison.Ordinal) <
            factory.IndexOf("new FinalizeStage", StringComparison.Ordinal));
    }

    [Fact]
    public void PhysicalDownloadOutputLayoutHasOnePureOwner()
    {
        var directory = Path.Combine(
            RepositoryRoot,
            "src", "DownKyi.Desktop", "Services", "Download");
        var layout = File.ReadAllText(Path.Combine(directory, "Artifacts", "DownloadOutputLayout.cs"));
        var outputResolver = File.ReadAllText(Path.Combine(directory, "Artifacts", "DownloadOutputPathResolver.cs"));
        var executionContext = File.ReadAllText(Path.Combine(directory, "Runtime", "DownloadExecutionContext.cs"));
        var artifactStage = File.ReadAllText(Path.Combine(directory, "Runtime", "DownloadArtifactsStage.cs"));
        var artifactWriter = File.ReadAllText(Path.Combine(directory, "Artifacts", "DownloadSubtitleWriter.cs"));
        var muxStage = File.ReadAllText(Path.Combine(directory, "Runtime", "MuxStage.cs"));
        var actionSummary = File.ReadAllText(Path.Combine(directory, "Planning", "DownloadActionExecutionSummary.cs"));
        var validateStage = File.ReadAllText(Path.Combine(directory, "Runtime", "ValidateStage.cs"));

        Assert.Contains("GetDashMediaPath", layout, StringComparison.Ordinal);
        Assert.Contains("GetDurlMediaPath", layout, StringComparison.Ordinal);
        Assert.Contains("GetReusableStagedMediaPaths", layout, StringComparison.Ordinal);
        Assert.Contains("GetDanmakuOutputPaths", layout, StringComparison.Ordinal);
        Assert.Contains("GetSubtitleTrackPath", layout, StringComparison.Ordinal);
        Assert.Contains("GetPageCoverPath", layout, StringComparison.Ordinal);
        Assert.Contains("HasOutputClaimConflict", layout, StringComparison.Ordinal);
        Assert.DoesNotContain("File.", layout, StringComparison.Ordinal);
        Assert.DoesNotContain("Directory.", layout, StringComparison.Ordinal);
        Assert.DoesNotContain("ISettingsStore", layout, StringComparison.Ordinal);
        Assert.DoesNotContain("IBilibiliApiClient", layout, StringComparison.Ordinal);
        Assert.DoesNotContain("DownloadTaskStateWriter", layout, StringComparison.Ordinal);
        Assert.DoesNotContain("DownloadArtifactWriter", layout, StringComparison.Ordinal);
        Assert.DoesNotContain("TransferKey", layout, StringComparison.Ordinal);
        Assert.DoesNotContain("ArtifactKey", layout, StringComparison.Ordinal);

        Assert.Contains("DownloadOutputLayout.HasOutputClaimConflict", outputResolver, StringComparison.Ordinal);
        Assert.DoesNotContain("MediaExtensions", outputResolver, StringComparison.Ordinal);
        Assert.DoesNotContain("ImageExtensions", outputResolver, StringComparison.Ordinal);
        Assert.Contains("DownloadOutputLayout.GetReusableStagedMediaPaths", executionContext, StringComparison.Ordinal);
        Assert.DoesNotContain("new[] { \".mp4\" }", executionContext, StringComparison.Ordinal);
        Assert.Contains("DownloadOutputLayout.GetDanmakuOutputPaths", artifactStage, StringComparison.Ordinal);
        Assert.Contains("DownloadOutputLayout.GetNfoPath", artifactStage, StringComparison.Ordinal);
        Assert.Contains("DownloadOutputLayout.GetPageCoverPath", artifactStage, StringComparison.Ordinal);
        Assert.DoesNotContain("GetDanmakuOutputs", artifactStage, StringComparison.Ordinal);
        Assert.DoesNotContain("GetImageExtension", artifactStage, StringComparison.Ordinal);
        Assert.Contains("DownloadOutputLayout.GetSubtitleTrackPath", artifactWriter, StringComparison.Ordinal);
        Assert.DoesNotContain("$\"{outputBasePath}_", artifactWriter, StringComparison.Ordinal);
        Assert.Contains("DownloadOutputLayout.GetDashMediaPath", muxStage, StringComparison.Ordinal);
        Assert.Contains("DownloadOutputLayout.GetDurlMediaPath", muxStage, StringComparison.Ordinal);
        Assert.DoesNotContain("GetDashOutputPath", muxStage, StringComparison.Ordinal);
        Assert.Contains("DownloadOutputLayout.GetDanmakuOutputPaths", actionSummary, StringComparison.Ordinal);
        Assert.DoesNotContain("DownloadArtifactsStage.GetDanmakuOutputs", actionSummary, StringComparison.Ordinal);
        Assert.Contains("DownloadOutputLayout.GetDanmakuOutputPaths", validateStage, StringComparison.Ordinal);
        Assert.DoesNotContain("DownloadArtifactsStage.GetDanmakuOutputs", validateStage, StringComparison.Ordinal);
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
