using System.Collections.Specialized;
using DownKyi.Application.Settings;
using DownKyi.Models;
using DownKyi.Services.Download;
using DownKyi.ViewModels.DownloadManager;

namespace DownKyi.Tests;

public sealed class DownloadListStateTests
{
    [Fact]
    public void SortDownloadedPreservesCollectionIdentity()
    {
        var state = new DownloadListState();
        var collection = state.Downloaded;
        var later = CreateDownloadedItem("B", order: 2, finishedTimestamp: 20);
        var earlier = CreateDownloadedItem("A", order: 1, finishedTimestamp: 10);
        state.AddDownloaded(later);
        state.AddDownloaded(earlier);

        state.RequestDownloadedSort(DownloadFinishedSort.DownloadAsc);

        Assert.Same(collection, state.Downloaded);
        Assert.Equal([earlier, later], state.Downloaded);
    }

    [Fact]
    public void SortDownloadedOrdersEqualTitlesByEpisodeOrder()
    {
        var state = new DownloadListState();
        var secondEpisode = CreateDownloadedItem("Series", order: 2, finishedTimestamp: 10);
        var otherTitle = CreateDownloadedItem("Another", order: 5, finishedTimestamp: 30);
        var firstEpisode = CreateDownloadedItem("Series", order: 1, finishedTimestamp: 20);
        state.AddDownloaded(secondEpisode);
        state.AddDownloaded(otherTitle);
        state.AddDownloaded(firstEpisode);

        state.RequestDownloadedSort(DownloadFinishedSort.Number);
        Assert.Equal([secondEpisode, firstEpisode, otherTitle], state.Downloaded);
        state.ReplaceDownloadedHistoryPage([otherTitle, firstEpisode, secondEpisode], state.CaptureDownloadedIds());

        Assert.Equal([otherTitle, firstEpisode, secondEpisode], state.Downloaded);
    }

    [Fact]
    public void ExposedCollectionsRejectExternalMutation()
    {
        var state = new DownloadListState();
        var item = CreateDownloadedItem("A", order: 1, finishedTimestamp: 10);

        Assert.Throws<NotSupportedException>(() =>
            ((ICollection<DownloadedItem>)state.Downloaded).Add(item));
    }

    [Fact]
    public void RemovedDownloadedIdRejectsDelayedAdd()
    {
        var state = new DownloadListState();
        var item = CreateDownloadedItem("A", order: 1, finishedTimestamp: 10);
        state.AddDownloaded(item);

        Assert.True(state.RemoveDownloaded(item));
        state.AddDownloaded(item);

        Assert.Empty(state.Downloaded);
    }

    [Theory]
    [InlineData(DownloadFinishedSort.DownloadAsc, "A-1,C-3,B-2")]
    [InlineData(DownloadFinishedSort.DownloadDesc, "B-2,C-3,A-1")]
    [InlineData(DownloadFinishedSort.Number, "A-1,B-2,C-3")]
    public void CompletionInsertsInCurrentOrderWithoutResettingTheCollection(
        DownloadFinishedSort sort, string expectedIds)
    {
        ArgumentNullException.ThrowIfNull(expectedIds);
        var state = new DownloadListState();
        state.RequestDownloadedSort(sort);
        state.ReplaceDownloadedHistoryPage([
            CreateDownloadedItem("B", 2, 20), CreateDownloadedItem("A", 1, 10)], state.CaptureDownloadedIds());
        var changes = new List<NotifyCollectionChangedAction>();
        ((INotifyCollectionChanged)state.Downloaded).CollectionChanged += (_, args) => changes.Add(args.Action);

        state.AddDownloaded(CreateDownloadedItem("C", 3, 15));
        state.AddDownloaded(CreateDownloadedItem("C", 3, 99));
        state.RequestDownloadedSort(sort);

        Assert.Equal(expectedIds.Split(','), state.Downloaded.Select(item => item.DownloadBase.Id));
        Assert.Equal([NotifyCollectionChangedAction.Add], changes);
    }

    [Fact]
    public void ClearCommitsRequestedSortEvenWhenItsPageIsStillLoading()
    {
        var state = new DownloadListState(DownloadFinishedSort.DownloadAsc);
        state.ReplaceDownloadedHistoryPage([CreateDownloadedItem("old", 0, 1)], state.CaptureDownloadedIds());
        state.RequestDownloadedSort(DownloadFinishedSort.DownloadDesc);
        state.ClearDownloaded();
        var first = CreateDownloadedItem("A", 1, 10);
        var second = CreateDownloadedItem("B", 2, 20);
        state.AddDownloaded(first);
        state.AddDownloaded(second);

        Assert.Equal([second, first], state.Downloaded);
    }

    [Fact]
    public void OrderedPageBeforeLiveCompletionIsInsertedInOneNotification()
    {
        var state = new DownloadListState(DownloadFinishedSort.DownloadAsc);
        var items = Enumerable.Range(1, 201).Select(id => CreateDownloadedItem("episode", id, id)).ToArray();
        state.ReplaceDownloadedHistoryPage(items[..100], state.CaptureDownloadedIds());
        state.AddDownloaded(items[^1]);
        var changes = new List<NotifyCollectionChangedEventArgs>();
        ((INotifyCollectionChanged)state.Downloaded).CollectionChanged += (_, args) => changes.Add(args);

        state.AppendDownloadedHistoryPage(items[100..200]);

        Assert.Equal(items, state.Downloaded);
        var change = Assert.Single(changes);
        Assert.Equal(NotifyCollectionChangedAction.Add, change.Action);
        Assert.Equal(100, change.NewStartingIndex);
        Assert.Equal(100, change.NewItems?.Count);
    }

    [Fact]
    public void HistoryMergeAndClearKeepIdentityAndDelayedDeleteSemantics()
    {
        var state = new DownloadListState(DownloadFinishedSort.DownloadDesc);
        var first = CreateDownloadedItem("A", 1, 10);
        var second = CreateDownloadedItem("B", 2, 20);
        var removed = CreateDownloadedItem("removed", 3, 30);
        state.AddDownloaded(first);
        state.RemoveDownloaded(removed);
        state.ReplaceDownloadedHistoryPage([first, first, second, removed], state.CaptureDownloadedIds());
        Assert.Equal([second, first], state.Downloaded);
        state.AddDownloaded(second);
        Assert.Equal(2, state.Downloaded.Count);

        state.ClearDownloaded();
        state.AddDownloaded(first);
        state.AddDownloaded(CreateDownloadedItem("new", 4, 40));

        Assert.Equal("new-4", Assert.Single(state.Downloaded).DownloadBase.Id);
    }

    [Fact]
    public void LatePageSkipsRemovedAndLiveItemsAndPreservesCurrentOrderUntilSortArrives()
    {
        var state = new DownloadListState();
        var first = CreateDownloadedItem("Z", 1, 10);
        var last = CreateDownloadedItem("B", 2, 30);
        var live = CreateDownloadedItem("C", 3, 20);
        var removed = CreateDownloadedItem("D", 4, 40);
        state.ReplaceDownloadedHistoryPage([first], state.CaptureDownloadedIds());
        state.AddDownloaded(live);
        state.RemoveDownloaded(removed);
        state.AppendDownloadedHistoryPage([live, last, removed]);
        Assert.Equal([first, live, last], state.Downloaded);
        var oldIds = state.CaptureDownloadedIds();
        state.RequestDownloadedSort(DownloadFinishedSort.Number);
        var during = CreateDownloadedItem("A", 5, 25);
        state.AddDownloaded(during);
        Assert.Equal([first, live, during, last], state.Downloaded);
        state.ReplaceDownloadedHistoryPage([last, live, first], oldIds);
        Assert.Equal([during, last, live, first], state.Downloaded);
    }

    private static DownloadedItem CreateDownloadedItem(
        string title,
        int order,
        long finishedTimestamp)
    {
        return new DownloadedItem
        {
            DownloadBase = new DownloadBase
            {
                Id = $"{title}-{order}",
                MainTitle = title,
                Order = order
            },
            Downloaded = new Downloaded
            {
                Id = $"{title}-{order}",
                FinishedTimestamp = finishedTimestamp
            }
        };
    }
}
