using System.Collections.Concurrent;
using DownKyi.Application.Desktop;
using DownKyi.Application.Downloads;
using DownKyi.Application.Lifetime;
using DownKyi.Application.Media;
using DownKyi.Desktop.Composition;
using DownKyi.Domain.Downloads;
using DownKyi.Platform;
using DownKyi.Services.Download;
using DownKyi.Services.Media;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Tests;

public sealed class ContentDownloadBatchOwnerTests
{
    [Fact]
    public async Task SecondBatchCanBeSelectedAndSubmittedWhileFirstIsPreparing()
    {
        using var lifetime = new ApplicationCancellation();
        var firstStarted = Signal();
        var releaseFirst = Signal();
        var secondStarted = Signal();
        var processor = new Processor(async (request, token) =>
        {
            if (Id(request) == 1)
            {
                firstStarted.TrySetResult();
                await releaseFirst.Task.WaitAsync(token).ConfigureAwait(false);
            }
            else
            {
                secondStarted.TrySetResult();
            }

            return new ContentDownloadBatchResult(1, 0);
        });
        using var owner = CreateOwner(processor, lifetime, new ContentDownloadBatchDialogScope());
        await owner.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var first = await owner.AddAsync([Item(1)], true, TestContext.Current.CancellationToken);
            await firstStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
            var second = await owner.AddAsync([Item(2)], true, TestContext.Current.CancellationToken);

            Assert.True(first?.Submitted);
            Assert.True(second?.Submitted);
            Assert.Equal([1L, 2L], processor.Selected);
            Assert.False(secondStarted.Task.IsCompleted);
            releaseFirst.TrySetResult();
            await secondStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            releaseFirst.TrySetResult();
            await owner.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task BatchAwaitingConfirmationDoesNotBlockNextBatch()
    {
        using var lifetime = new ApplicationCancellation();
        var scope = new ContentDownloadBatchDialogScope();
        var waiting = Signal();
        var firstFinished = Signal();
        var secondStarted = Signal();
        var processor = new Processor(async (request, token) =>
        {
            if (Id(request) == 1)
            {
                Assert.IsType<ContentDownloadBatch>(scope.Current);
                var confirmation = ShowAsync(scope, new AppDialogRequest(AppDialog.DownloadDuplicateBatch), token);
                waiting.TrySetResult();
                await confirmation.ConfigureAwait(false);
                firstFinished.TrySetResult();
            }
            else
            {
                secondStarted.TrySetResult();
            }

            return new ContentDownloadBatchResult(1, 0);
        });
        using var owner = CreateOwner(processor, lifetime, scope);
        await owner.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await owner.AddAsync([Item(1)], true, TestContext.Current.CancellationToken);
            await waiting.Task.WaitAsync(TestContext.Current.CancellationToken);
            await owner.AddAsync([Item(2)], true, TestContext.Current.CancellationToken);
            await secondStarted.Task.WaitAsync(TestContext.Current.CancellationToken);

            Assert.False(firstFinished.Task.IsCompleted);
            var first = owner.Batches[0];
            Assert.True(first.IsWaiting);
            first.ResolveCommand.Execute(null);
            await firstFinished.Task.WaitAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            await owner.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task CancelingQueuedBatchDoesNotCancelRunningBatch()
    {
        using var lifetime = new ApplicationCancellation();
        var firstStarted = Signal();
        var releaseFirst = Signal();
        var firstFinished = Signal();
        var queuedFinished = Signal();
        var executed = new List<long>();
        var processor = new Processor(async (request, token) =>
        {
            executed.Add(Id(request));
            firstStarted.TrySetResult();
            await releaseFirst.Task.WaitAsync(token).ConfigureAwait(false);
            firstFinished.TrySetResult();
            return new ContentDownloadBatchResult(1, 0);
        });
        var logger = new RecordingLogger<ContentDownloadBatchOwner>();
        using var owner = new ContentDownloadBatchOwner(processor, lifetime, new InlineDispatcher(), new Notifications(),
            new ContentDownloadBatchDialogScope(), logger);
        await owner.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await owner.AddAsync([Item(1)], true, TestContext.Current.CancellationToken);
            await firstStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
            await owner.AddAsync([Item(2)], true, TestContext.Current.CancellationToken);
            var queued = owner.Batches[1];
            queued.PropertyChanged += (_, _) =>
            {
                if (queued.IsFinished) queuedFinished.TrySetResult();
            };
            queued.CancelCommand.Execute(null);
            Assert.True(queued.IsFinished);
            Assert.DoesNotContain(queued, owner.Batches);
            Assert.False(firstFinished.Task.IsCompleted);
            releaseFirst.TrySetResult();
            await firstFinished.Task.WaitAsync(TestContext.Current.CancellationToken);
            await queuedFinished.Task.WaitAsync(TestContext.Current.CancellationToken);
            await owner.StopAsync(TestContext.Current.CancellationToken);
            Assert.Equal([1L], executed);
            Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Information
                && entry.Message.Contains("event=download.prepare.cancel_requested", StringComparison.Ordinal)
                && entry.Message.Contains("reason=user", StringComparison.Ordinal));
            Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Information
                && entry.Message.Contains("event=download.prepare.canceled", StringComparison.Ordinal)
                && entry.Message.Contains("reason=user", StringComparison.Ordinal));
        }
        finally
        {
            releaseFirst.TrySetResult();
        }
    }

    [Fact]
    public async Task BatchActionsApplyOnlyToMatchingWaitingDialogs()
    {
        using var lifetime = new ApplicationCancellation();
        var scope = new ContentDownloadBatchDialogScope();
        var waiting = new[] { Signal(), Signal(), Signal(), Signal() };
        var results = Enumerable.Range(0, 4)
            .Select(_ => new TaskCompletionSource<AppDialogResult?>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var processor = new Processor(async (request, token) =>
        {
            var index = (int)Id(request) - 1;
            var dialog = index switch
            {
                2 => AppDialog.DownloadDuplicateBatch,
                3 => AppDialog.DownloadUnavailableBatch,
                _ => AppDialog.DownloadContentConflict
            };
            var pending = ShowAsync(scope, new AppDialogRequest(dialog), token);
            waiting[index].TrySetResult();
            results[index].TrySetResult(await pending.ConfigureAwait(false));
            return new ContentDownloadBatchResult(0, 1);
        });
        using var owner = CreateOwner(processor, lifetime, scope);
        await owner.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            for (var i = 0; i < 4; i++)
            {
                await owner.AddAsync([Item(i + 1)], true, TestContext.Current.CancellationToken);
                await waiting[i].Task.WaitAsync(TestContext.Current.CancellationToken);
            }
            Assert.True(owner.UseAvailableCommand.CanExecute(null));
            owner.UseAvailableCommand.Execute(null);
            for (var i = 0; i < 2; i++)
            {
                var answer = await results[i].Task.WaitAsync(TestContext.Current.CancellationToken);
                var decision = Assert.IsType<DownloadContentConflictDecision>(answer!.Parameters[DownloadContentConflictDialogContract.DecisionParameter]);
                Assert.Equal(DownloadContentConflictAction.UseAvailableContent, decision.Action);
                Assert.False(decision.ApplyToAll);
            }
            Assert.False(results[2].Task.IsCompleted);
            Assert.False(results[3].Task.IsCompleted);
            Assert.True(owner.SkipDuplicatesCommand.CanExecute(null));
            owner.SkipDuplicatesCommand.Execute(null);
            var duplicate = await results[2].Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(DownloadDuplicateBatchAction.SkipCompleted, duplicate!.Parameters[DownloadDuplicateBatchDialogContract.DecisionParameter]);
            Assert.True(owner.SkipUnavailableCommand.CanExecute(null));
            owner.SkipUnavailableCommand.Execute(null);
            var unavailable = await results[3].Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(DownloadUnavailableBatchAction.SkipUnavailable, unavailable!.Parameters[DownloadUnavailableBatchDialogContract.DecisionParameter]);
        }
        finally
        {
            await owner.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task ResumedBatchWaitsForPreparationSlotAfterEachConfirmation()
    {
        using var lifetime = new ApplicationCancellation();
        var scope = new ContentDownloadBatchDialogScope();
        var waiting = new[] { Signal(), Signal() };
        var resumed = new[] { Signal(), Signal() };
        var otherStarted = new[] { Signal(), Signal() };
        var releaseOther = new[] { Signal(), Signal() };
        var processor = new Processor(async (request, token) =>
        {
            var id = Id(request);
            if (id == 1)
            {
                for (var i = 0; i < 2; i++)
                {
                    var pending = ShowAsync(scope, new AppDialogRequest(AppDialog.DownloadDuplicateBatch), token);
                    waiting[i].TrySetResult();
                    await pending.ConfigureAwait(false);
                    resumed[i].TrySetResult();
                }
            }
            else
            {
                var index = (int)id - 2;
                otherStarted[index].TrySetResult();
                await releaseOther[index].Task.WaitAsync(token).ConfigureAwait(false);
            }

            return new ContentDownloadBatchResult(1, 0);
        });
        using var owner = CreateOwner(processor, lifetime, scope);
        await owner.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await owner.AddAsync([Item(1)], true, TestContext.Current.CancellationToken);
            for (var i = 0; i < 2; i++)
            {
                await waiting[i].Task.WaitAsync(TestContext.Current.CancellationToken);
                await owner.AddAsync([Item(i + 2)], true, TestContext.Current.CancellationToken);
                await otherStarted[i].Task.WaitAsync(TestContext.Current.CancellationToken);
                owner.Batches.Single(batch => batch.Title == "Item 1").ResolveCommand.Execute(null);
                Assert.NotSame(resumed[i].Task,
                    await Task.WhenAny(resumed[i].Task, Task.Delay(100, TestContext.Current.CancellationToken)));
                releaseOther[i].TrySetResult();
                await resumed[i].Task.WaitAsync(TestContext.Current.CancellationToken);
            }
        }
        finally
        {
            foreach (var release in releaseOther) release.TrySetResult();
            await owner.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task ReviewingDialogReleasesPreparationUntilTheDecisionIsMade()
    {
        using var lifetime = new ApplicationCancellation();
        var scope = new ContentDownloadBatchDialogScope();
        var waiting = Signal();
        var dialogOpened = Signal();
        var closeDialog = Signal();
        var otherStarted = Signal();
        var releaseOther = Signal();
        var resumed = Signal();
        var processor = new Processor(async (request, token) =>
        {
            if (Id(request) == 1)
            {
                var pending = scope.ShowAsync(new AppDialogRequest(AppDialog.DownloadDuplicateBatch),
                    async dialogToken =>
                    {
                        dialogOpened.TrySetResult();
                        await closeDialog.Task.WaitAsync(dialogToken).ConfigureAwait(false);
                        return new AppDialogResult(AppDialogOutcome.Canceled, new Dictionary<string, object?>());
                    }, token);
                waiting.TrySetResult();
                await pending.ConfigureAwait(false);
                resumed.TrySetResult();
            }
            else
            {
                otherStarted.TrySetResult();
                await releaseOther.Task.WaitAsync(token).ConfigureAwait(false);
            }

            return new ContentDownloadBatchResult(1, 0);
        });
        using var owner = CreateOwner(processor, lifetime, scope);
        await owner.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await owner.AddAsync([Item(1)], true, TestContext.Current.CancellationToken);
            await waiting.Task.WaitAsync(TestContext.Current.CancellationToken);
            owner.Batches.Single().ResolveCommand.Execute(null);
            await dialogOpened.Task.WaitAsync(TestContext.Current.CancellationToken);
            await owner.AddAsync([Item(2)], true, TestContext.Current.CancellationToken);
            await otherStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
            closeDialog.TrySetResult();
            Assert.NotSame(resumed.Task,
                await Task.WhenAny(resumed.Task, Task.Delay(100, TestContext.Current.CancellationToken)));
            releaseOther.TrySetResult();
            await resumed.Task.WaitAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            closeDialog.TrySetResult();
            releaseOther.TrySetResult();
            await owner.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task UseAvailableAcceptsTheWholeQualitySubstitutionBatch()
    {
        using var lifetime = new ApplicationCancellation();
        var scope = new ContentDownloadBatchDialogScope();
        var waiting = Signal();
        var result = new TaskCompletionSource<AppDialogResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requested = DownloadContentSelection.None with { Video = true };
        var conflict = new DownloadContentConflict(requested,
            new DownloadMediaCapabilities(DownloadMediaOutputModes.VideoOnly), requested,
            new DownloadQualitySubstitutions(new DownloadQualitySubstitution(120, "4K", 32, "480P"), null));
        var prompt = DownloadContentConflictPrompt.QualitySubstitutionBatch(
            [new DownloadContentConflictPromptItem("episode", conflict)]);
        var processor = new Processor(async (_, token) =>
        {
            var pending = ShowAsync(scope, DownloadContentConflictDialogContract.CreateRequest(prompt), token);
            waiting.TrySetResult();
            result.TrySetResult(await pending.ConfigureAwait(false));
            return new ContentDownloadBatchResult(0, 1);
        });
        using var owner = CreateOwner(processor, lifetime, scope);
        await owner.StartAsync(TestContext.Current.CancellationToken);
        await owner.AddAsync([Item(1)], true, TestContext.Current.CancellationToken);
        await waiting.Task.WaitAsync(TestContext.Current.CancellationToken);

        owner.UseAvailableCommand.Execute(null);
        var answer = await result.Task.WaitAsync(TestContext.Current.CancellationToken);
        var decision = Assert.IsType<DownloadContentConflictDecision>(answer!.Parameters[DownloadContentConflictDialogContract.DecisionParameter]);
        Assert.True(decision.ApplyToAll);
        Assert.Equal(DownloadContentConflictAction.UseAvailableContent, decision.Action);
        await owner.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task CompletedOrSkippedBatchDisappearsAndFailedRecordsCanBeClearedTogether()
    {
        using var lifetime = new ApplicationCancellation();
        var barrier = Signal();
        var release = Signal();
        var processor = new Processor((request, _) =>
            Id(request) < 3
                ? Task.FromResult<ContentDownloadBatchResult?>(new ContentDownloadBatchResult(0, 0, FailedCount: 1))
                : Task.FromResult<ContentDownloadBatchResult?>(new ContentDownloadBatchResult(0, 1)));
        using var owner = CreateOwner(processor, lifetime, new ContentDownloadBatchDialogScope());
        await owner.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await owner.AddAsync([Item(1)], true, TestContext.Current.CancellationToken);
            await owner.AddAsync([Item(2)], true, TestContext.Current.CancellationToken);
            await owner.AddAsync([Item(3)], true, TestContext.Current.CancellationToken);
            await owner.SubmitAsync("barrier", async (_, token) =>
            {
                barrier.TrySetResult();
                await release.Task.WaitAsync(token).ConfigureAwait(false);
                return new ContentDownloadBatchResult(1, 0);
            }, TestContext.Current.CancellationToken);
            await barrier.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(2, owner.Batches.Count(batch => batch.IsFinished));
            Assert.DoesNotContain(owner.Batches, batch => batch.Title == "Item 3");
            Assert.True(owner.ClearFailuresCommand.CanExecute(null));
            owner.ClearFailuresCommand.Execute(null);
            Assert.Single(owner.Batches);
        }
        finally
        {
            release.TrySetResult();
            await owner.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task EmptyTitleUsesCanonicalInput()
    {
        using var lifetime = new ApplicationCancellation();
        var started = Signal();
        var release = Signal();
        var processor = new Processor(async (_, token) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(token).ConfigureAwait(false);
            return new ContentDownloadBatchResult(1, 0);
        });
        using var owner = CreateOwner(processor, lifetime, new ContentDownloadBatchDialogScope());
        await owner.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var item = new ContentDownloadItem(new BilibiliAvidInput(1), true, " ");
            var result = await owner.AddAsync([item], true, TestContext.Current.CancellationToken);
            await started.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.True(result?.Submitted);
            Assert.Equal(item.Input.CanonicalUri.ToString(), Assert.Single(owner.Batches).Title);
        }
        finally
        {
            release.TrySetResult();
            await owner.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task PreparationFailureNotifiesAndDoesNotBlockNextBatch()
    {
        using var lifetime = new ApplicationCancellation();
        var notified = Signal();
        var next = Signal();
        var notifications = new Notifications();
        string? message = null;
        notifications.NotificationRaised += (_, args) => { message = args.Message; notified.TrySetResult(); };
        var processor = new Processor((_, _) => Task.FromException<ContentDownloadBatchResult?>(new HttpRequestException()));
        var logger = new RecordingLogger<ContentDownloadBatchOwner>();
        using var owner = new ContentDownloadBatchOwner(processor, lifetime, new InlineDispatcher(), notifications,
            new ContentDownloadBatchDialogScope(), logger);
        await owner.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await owner.AddAsync([Item(1)], true, TestContext.Current.CancellationToken);
            await notified.Task.WaitAsync(TestContext.Current.CancellationToken);
            await owner.SubmitAsync("next", (_, _) => { next.TrySetResult(); return Task.FromResult<ContentDownloadBatchResult?>(new(1, 0)); }, TestContext.Current.CancellationToken);
            await next.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.True(owner.Batches[0].IsFinished);
            Assert.False(string.IsNullOrWhiteSpace(message));
            Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning
                && entry.Message.Contains("event=download.prepare.failed", StringComparison.Ordinal)
                && entry.Message.Contains("reason=NetworkFailure", StringComparison.Ordinal));
            Assert.DoesNotContain(logger.Entries, entry => entry.Message.Contains("cancel_requested", StringComparison.Ordinal));
        }
        finally
        {
            await owner.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task HostShutdownCancelsAndAwaitsRunningPreparation()
    {
        var started = Signal();
        var canceled = Signal();
        var releaseCleanup = Signal();
        var processor = new Processor(async (_, token) =>
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                canceled.TrySetResult();
                await releaseCleanup.Task.ConfigureAwait(false);
                throw;
            }

            return new ContentDownloadBatchResult(1, 0);
        });
        using var host = DownKyiHost.Create(services =>
        {
            services.AddSingleton(provider => CreateOwner(
                processor, provider.GetRequiredService<ApplicationCancellation>(),
                new ContentDownloadBatchDialogScope()));
            services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<ContentDownloadBatchOwner>());
        });
        await host.StartAsync(TestContext.Current.CancellationToken);
        var owner = host.Services.GetRequiredService<ContentDownloadBatchOwner>();
        await owner.AddAsync([Item(1)], true, TestContext.Current.CancellationToken);
        await started.Task.WaitAsync(TestContext.Current.CancellationToken);
        var stop = host.StopAsync(TestContext.Current.CancellationToken);
        try
        {
            await canceled.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.False(stop.IsCompleted);
            releaseCleanup.TrySetResult();
            await stop.ConfigureAwait(true);
        }
        finally
        {
            releaseCleanup.TrySetResult();
        }
    }

    [Fact]
    public async Task ShutdownCancelsAndWaitsForRunningPreparation()
    {
        using var lifetime = new ApplicationCancellation();
        var started = Signal();
        var canceled = Signal();
        var releaseCleanup = Signal();
        var processor = new Processor(async (_, token) =>
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                canceled.TrySetResult();
                await releaseCleanup.Task.ConfigureAwait(false);
                throw;
            }

            return new ContentDownloadBatchResult(1, 0);
        });
        using var owner = CreateOwner(processor, lifetime, new ContentDownloadBatchDialogScope());
        await owner.StartAsync(TestContext.Current.CancellationToken);
        await owner.AddAsync([Item(1)], true, TestContext.Current.CancellationToken);
        await started.Task.WaitAsync(TestContext.Current.CancellationToken);
        var stop = owner.StopAsync(TestContext.Current.CancellationToken);
        try
        {
            await canceled.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.False(stop.IsCompleted);
            releaseCleanup.TrySetResult();
            await stop.ConfigureAwait(true);
        }
        finally
        {
            releaseCleanup.TrySetResult();
        }
    }

    [Fact]
    public async Task DisposeWhilePreparingDefersGateDisposalUntilWorkFinishes()
    {
        using var lifetime = new ApplicationCancellation();
        var started = Signal();
        var release = Signal();
        var processor = new Processor(async (_, _) =>
        {
            started.TrySetResult();
            await release.Task.ConfigureAwait(false);
            return new ContentDownloadBatchResult(1, 0);
        });
        using var owner = CreateOwner(processor, lifetime, new ContentDownloadBatchDialogScope());
        await owner.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await owner.AddAsync([Item(1)], true, TestContext.Current.CancellationToken);
            await started.Task.WaitAsync(TestContext.Current.CancellationToken);
            owner.Dispose();
            var stop = owner.StopAsync(TestContext.Current.CancellationToken);
            Assert.False(stop.IsCompleted);
            release.TrySetResult();
            await stop.ConfigureAwait(true);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    private static ContentDownloadBatchOwner CreateOwner(
        IContentDownloadBatchProcessor processor,
        ApplicationCancellation lifetime,
        ContentDownloadBatchDialogScope scope) =>
        new(processor, lifetime, new InlineDispatcher(), new Notifications(), scope,
            NullLogger<ContentDownloadBatchOwner>.Instance);

    [Fact]
    public async Task SelectedPlansLeavePendingBeforePreparationResumesAndLaterArrivalsStayPending()
    {
        using var lifetime = new ApplicationCancellation();
        var scope = new ContentDownloadBatchDialogScope();
        var waiting = new[] { Signal(), Signal(), Signal() };
        var thirdStarted = Signal();
        var releaseThird = Signal();
        var answered = new[] { Signal(), Signal(), Signal() };
        var processor = new Processor(async (request, token) =>
        {
            var index = (int)Id(request) - 1;
            if (index == 2)
            {
                thirdStarted.TrySetResult();
                await releaseThird.Task.WaitAsync(token).ConfigureAwait(false);
            }

            var pending = ShowAsync(scope, QualityRequest(), token);
            waiting[index].TrySetResult();
            await pending.ConfigureAwait(false);
            answered[index].TrySetResult();
            return new ContentDownloadBatchResult(1, 0);
        });
        using var owner = CreateOwner(processor, lifetime, scope);
        await owner.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            for (var i = 0; i < 2; i++)
            {
                await owner.AddAsync([Item(i + 1)], true, TestContext.Current.CancellationToken);
                await waiting[i].Task.WaitAsync(TestContext.Current.CancellationToken);
            }

            var first = owner.PendingBatches.Single(batch => batch.Title == "Item 1");
            Assert.False(owner.IsConfirmationPanelOpen);
            Assert.False(owner.AcceptSelectedCommand.CanExecute(null));
            first.IsConfirmationSelected = true;
            Assert.Null(owner.AllCurrentContentPlansSelected);
            owner.ToggleConfirmationsCommand.Execute(null);
            owner.CloseConfirmationsCommand.Execute(null);
            Assert.True(first.IsConfirmationSelected);
            Assert.Equal(2, owner.PendingBatches.Count);

            await owner.AddAsync([Item(3)], true, TestContext.Current.CancellationToken);
            await thirdStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(2, owner.PendingBatches.Count);
            owner.AcceptSelectedCommand.Execute(null);
            Assert.Equal("Item 2", Assert.Single(owner.PendingBatches).Title);
            Assert.False(answered[0].Task.IsCompleted);
            Assert.False(owner.AcceptSelectedCommand.CanExecute(null));

            releaseThird.TrySetResult();
            await waiting[2].Task.WaitAsync(TestContext.Current.CancellationToken);
            await answered[0].Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(2, owner.PendingBatches.Count);
            Assert.All(owner.PendingBatches, batch => Assert.False(batch.IsConfirmationSelected));
            Assert.False(answered[1].Task.IsCompleted);
            Assert.False(answered[2].Task.IsCompleted);

            owner.AllCurrentContentPlansSelected = true;
            Assert.True(owner.AllCurrentContentPlansSelected);
            owner.AcceptSelectedCommand.Execute(null);
            Assert.Empty(owner.PendingBatches);
            Assert.False(owner.HasPendingConfirmations);
            await Task.WhenAll(answered.Select(signal => signal.Task)).WaitAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            releaseThird.TrySetResult();
            await owner.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task AcceptingOneRequestDoesNotSelectOrAcceptTheNextRequestForTheSameBatch()
    {
        using var lifetime = new ApplicationCancellation();
        var scope = new ContentDownloadBatchDialogScope();
        var waiting = new[] { Signal(), Signal() };
        var answered = new[] { Signal(), Signal() };
        var requests = new[] { QualityRequest(), QualityRequest() };
        var processor = new Processor(async (_, token) =>
        {
            for (var i = 0; i < requests.Length; i++)
            {
                var pending = ShowAsync(scope, requests[i], token);
                waiting[i].TrySetResult();
                await pending.ConfigureAwait(false);
                answered[i].TrySetResult();
            }

            return new ContentDownloadBatchResult(1, 0);
        });
        using var owner = CreateOwner(processor, lifetime, scope);
        await owner.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await owner.AddAsync([Item(1)], true, TestContext.Current.CancellationToken);
            await waiting[0].Task.WaitAsync(TestContext.Current.CancellationToken);
            var batch = Assert.Single(owner.PendingBatches);
            batch.IsConfirmationSelected = true;
            owner.AcceptSelectedCommand.Execute(null);
            await waiting[1].Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Same(batch, Assert.Single(owner.PendingBatches));
            Assert.False(batch.IsConfirmationSelected);
            Assert.False(owner.AcceptSelectedCommand.CanExecute(null));
            batch.ApplyToWaiting(AppDialog.DownloadContentConflict, requests[0]);
            Assert.True(batch.IsWaiting);
            Assert.False(answered[1].Task.IsCompleted);
            batch.IsConfirmationSelected = true;
            owner.AcceptSelectedCommand.Execute(null);
            await answered[1].Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Empty(owner.PendingBatches);
        }
        finally
        {
            await owner.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    private static AppDialogRequest QualityRequest()
    {
        var content = DownloadContentSelection.None with { Video = true };
        return DownloadContentConflictDialogContract.CreateRequest(
            DownloadContentConflictPrompt.QualitySubstitutionBatch([
                new DownloadContentConflictPromptItem("episode", new DownloadContentConflict(
                    content, new DownloadMediaCapabilities(DownloadMediaOutputModes.VideoOnly), content,
                    new DownloadQualitySubstitutions(new DownloadQualitySubstitution(80, "1080P", 64, "720P"), null)))
            ]));
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static Task<AppDialogResult> ShowAsync(ContentDownloadBatchDialogScope scope,
        AppDialogRequest request, CancellationToken cancellationToken) =>
        scope.ShowAsync(request, _ => Task.FromResult(
            new AppDialogResult(AppDialogOutcome.Canceled, new Dictionary<string, object?>())), cancellationToken);

    private static ContentDownloadItem Item(long id) => new(new BilibiliAvidInput(id), true, $"Item {id}");

    private static long Id(ContentDownloadBatchRequest request) =>
        Assert.IsType<BilibiliAvidInput>(Assert.Single(request.Items).Input).Avid;

    private sealed class Processor(
        Func<ContentDownloadBatchRequest, CancellationToken, Task<ContentDownloadBatchResult?>> execute)
        : IContentDownloadBatchProcessor
    {
        public List<long> Selected { get; } = [];

        public Task<ContentDownloadBatchRequest?> SelectBatchAsync(
            IReadOnlyList<ContentDownloadItem> selectedItems, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Selected.Add(Assert.IsType<BilibiliAvidInput>(Assert.Single(selectedItems).Input).Avid);
            return Task.FromResult<ContentDownloadBatchRequest?>(new ContentDownloadBatchRequest(
                null!, selectedItems, new DownloadAddSelection("test", DownloadContentSelection.None)));
        }

        public Task<ContentDownloadBatchResult?> ExecuteBatchAsync(
            ContentDownloadBatchRequest request,
            IProgress<ContentDownloadBatchProgress>? progress,
            CancellationToken cancellationToken) => execute(request, cancellationToken);
    }

    private sealed class InlineDispatcher : IUiDispatcher
    {
        public Task InvokeAsync(Action action)
        {
            action();
            return Task.CompletedTask;
        }
    }

    private sealed class Notifications : IUserNotificationService
    {
        public event EventHandler<UserNotificationEventArgs>? NotificationRaised;

        public void Show(string message) => NotificationRaised?.Invoke(this, new UserNotificationEventArgs(message));
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message)> _entries = new();
        public IReadOnlyCollection<(LogLevel Level, string Message)> Entries => _entries.ToArray();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => _entries.Enqueue((logLevel, formatter(state, exception)));
    }
}
