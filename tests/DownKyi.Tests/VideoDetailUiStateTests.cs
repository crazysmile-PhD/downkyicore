using DownKyi.ViewModels.UiState;

namespace DownKyi.Tests;

public sealed class VideoDetailUiStateTests
{
    [Fact]
    public void OperationStatusPublishesMatchingTextWithoutTogglingAnAlreadyVisibleBar()
    {
        var uiState = new VideoDetailUiState();
        var visibility = new List<bool>();
        var messages = new List<(VideoDetailOperationStatus Status, string Text)>();
        uiState.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(VideoDetailUiState.IsOperationStatusVisible))
            {
                visibility.Add(uiState.IsOperationStatusVisible);
            }
            if (args.PropertyName == nameof(VideoDetailUiState.OperationStatusText))
            {
                messages.Add((uiState.OperationStatus, uiState.OperationStatusText));
            }
        };

        uiState.SetOperationStatus(VideoDetailOperationStatus.Running, "loading");
        uiState.SetOperationStatus(VideoDetailOperationStatus.Success, "ready");
        uiState.SetOperationStatus(VideoDetailOperationStatus.Success, "ready");
        uiState.SetOperationStatus(VideoDetailOperationStatus.None, string.Empty);

        Assert.Equal([true, false], visibility);
        Assert.Equal([
            (VideoDetailOperationStatus.Running, "loading"),
            (VideoDetailOperationStatus.Success, "ready"),
            (VideoDetailOperationStatus.None, string.Empty)
        ], messages);
    }

    [Theory]
    [InlineData((int)VideoDetailDisplayState.Idle, false, false, false)]
    [InlineData((int)VideoDetailDisplayState.Busy, true, false, false)]
    [InlineData((int)VideoDetailDisplayState.Content, false, true, false)]
    [InlineData((int)VideoDetailDisplayState.Empty, false, false, true)]
    public void DisplayStateProjectsBaseVisibility(
        int stateValue,
        bool expectedBusy,
        bool expectedContent,
        bool expectedEmpty)
    {
        var uiState = new VideoDetailUiState
        {
            DisplayState = (VideoDetailDisplayState)stateValue
        };

        Assert.Equal(expectedBusy, uiState.IsBusy);
        Assert.Equal(expectedContent, uiState.IsContentVisible);
        Assert.Equal(expectedEmpty, uiState.IsEmptyVisible);
    }

    [Fact]
    public void BusyNotificationsOnlyTrackBusyTransitions()
    {
        var uiState = new VideoDetailUiState();
        var changes = new List<bool>();
        uiState.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(VideoDetailUiState.IsBusy)) changes.Add(uiState.IsBusy);
        };

        uiState.DisplayState = VideoDetailDisplayState.Empty;
        uiState.DisplayState = VideoDetailDisplayState.Busy;
        uiState.DisplayState = VideoDetailDisplayState.Content;
        uiState.DisplayState = VideoDetailDisplayState.Idle;

        Assert.Equal([true, false], changes);
    }

    [Fact]
    public void BusyStateKeepsLoadedContentVisible()
    {
        var uiState = new VideoDetailUiState
        {
            VideoInfoView = new DownKyi.Presentation.VideoInfoView(),
            DisplayState = VideoDetailDisplayState.Busy
        };

        Assert.True(uiState.IsBusy);
        Assert.True(uiState.IsContentVisible);
        Assert.False(uiState.IsEmptyVisible);
    }

    [Fact]
    public void BusyContentVisibilityTracksLoadedContent()
    {
        var uiState = new VideoDetailUiState
        {
            DisplayState = VideoDetailDisplayState.Busy
        };
        var visibilityChanges = 0;
        uiState.PropertyChanged += (_, eventArgs) =>
        {
            if (eventArgs.PropertyName == nameof(VideoDetailUiState.IsContentVisible))
            {
                visibilityChanges++;
            }
        };

        Assert.False(uiState.IsContentVisible);

        uiState.VideoInfoView = new DownKyi.Presentation.VideoInfoView();

        Assert.True(uiState.IsContentVisible);

        uiState.VideoInfoView = null;

        Assert.False(uiState.IsContentVisible);
        Assert.Equal(2, visibilityChanges);
    }
}
