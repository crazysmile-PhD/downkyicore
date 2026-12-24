using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using DownKyi.Application.Desktop;
using DownKyi.Application.Diagnostics;
using DownKyi.CustomControl;
using DownKyi.Images;
using DownKyi.Presentation;
using DownKyi.Utils;

namespace DownKyi.ViewModels;

internal partial class PublicationViewModel
{
    private string _inputSearchText = string.Empty;
    private string _activeSearchText = string.Empty;
    private PublicationNavigationPayload? _loadedPayload;
    private DynamicVideoNavigationPayload? _loadedDynamicPayload;
    private readonly Dictionary<int, string?> _dynamicOffsets = [];
    private bool _dynamicVideoMode;
    private bool _hasLoadedPage;
    private bool _suppressTabSelection;
    private RelayCommand? _searchCommand;

    public string InputSearchText
    {
        get => _inputSearchText;
        set => SetProperty(ref _inputSearchText, value);
    }

    public RelayCommand SearchCommand => _searchCommand ??= new RelayCommand(ExecuteSearch, () => IsEnabled);

    private void ExecuteSearch()
    {
        var query = InputSearchText.Trim();
        _activeSearchText = query;
        ConfigurePager(1, string.IsNullOrEmpty(query) ? GetSelectedTabPageCount() : 1);
    }

    private void SelectPublicationType(TabHeader tabHeader)
    {
        if (_dynamicVideoMode)
        {
            return;
        }

        InputSearchText = string.Empty;
        _activeSearchText = string.Empty;
        ConfigurePager(1, GetPageCount(tabHeader));
    }

    private void ConfigurePager(int current, int count)
    {
        _hasLoadedPage = false;
        Pager = new CustomPagerViewModel(current, Math.Max(1, count));
        Pager.Current = current;
    }

    private int GetSelectedTabPageCount()
    {
        return SelectTabId >= 0 && SelectTabId < TabHeaders.Count
            ? GetPageCount(TabHeaders[SelectTabId])
            : 1;
    }

    private static int GetPageCount(TabHeader tabHeader)
    {
        return int.TryParse(tabHeader.SubTitle, NumberStyles.Integer, CultureInfo.CurrentCulture, out var count)
            ? Math.Max(1, (int)Math.Ceiling((double)count / VideoNumberInPage))
            : 1;
    }

    private async Task UpdatePublicationAsync(int current)
    {
        if (SelectTabId < 0 || SelectTabId >= TabHeaders.Count)
        {
            return;
        }

        IsEnabled = false;
        if (Medias.Count > 0) Medias.Clear();
        IsSelectAll = false;
        LoadingVisibility = true;
        NoDataVisibility = false;
        _hasLoadedPage = false;
        var cancellationToken = ReplaceCancellationSource(ref _loadCancellation);
        try
        {
            IReadOnlyList<PublicationMedia> medias;
            int pageCount;
            if (_dynamicVideoMode)
            {
                if (!_dynamicOffsets.TryGetValue(current, out var offset))
                {
                    throw new InvalidOperationException("The requested dynamic-video page has no continuation offset.");
                }

                var dynamicPage = await _userSpaceCoordinator.LoadDynamicVideoPageAsync(
                    _mid,
                    offset,
                    cancellationToken).ConfigureAwait(true);
                cancellationToken.ThrowIfCancellationRequested();

                medias = dynamicPage.Medias;
                pageCount = current;
                if (dynamicPage.HasMore)
                {
                    pageCount++;
                    _dynamicOffsets[pageCount] = dynamicPage.NextOffset;
                }
            }
            else
            {
                var tab = TabHeaders[SelectTabId];
                var page = await _userSpaceCoordinator.LoadPublicationPageAsync(
                    _mid,
                    current,
                    VideoNumberInPage,
                    tab.Id,
                    _activeSearchText,
                    cancellationToken).ConfigureAwait(true);
                cancellationToken.ThrowIfCancellationRequested();

                medias = page.Medias;
                pageCount = Math.Max(current, (int)Math.Ceiling((double)page.TotalCount / VideoNumberInPage));
                if (string.IsNullOrEmpty(_activeSearchText))
                {
                    tab.SubTitle = page.TotalCount.ToString(CultureInfo.CurrentCulture);
                }
            }

            Medias.AddRange(medias);
            _hasLoadedPage = true;
            Pager.Count = pageCount;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception e) when (e is HttpRequestException or InvalidOperationException or ArgumentException
            or FormatException or Newtonsoft.Json.JsonException)
        {
            _logger.LogErrorMessage("Publication page loading failed.", e);
        }
        finally
        {
            if (_loadCancellation?.Token == cancellationToken)
            {
                LoadingVisibility = false;
                NoDataVisibility = Medias.Count == 0;
                IsEnabled = true;
            }
        }
    }

    private void InitView()
    {
        DownloadManage = ButtonIcon.DownloadManage;
        DownloadManage.Height = 24;
        DownloadManage.Width = 24;
        TabHeaders.Clear();
        Medias.Clear();
        SelectTabId = -1;
        IsSelectAll = false;
        InputSearchText = string.Empty;
        _activeSearchText = string.Empty;
        _hasLoadedPage = false;
        _dynamicVideoMode = false;
        _dynamicOffsets.Clear();
        PageTitle = DictionaryResource.GetString("Publication");
        SearchVisibility = true;
    }

    public override void OnNavigatedTo(AppNavigationContext navigationContext)
    {
        ArgumentNullException.ThrowIfNull(navigationContext);
        base.OnNavigatedTo(navigationContext);

        if (navigationContext.Parameter is DynamicVideoNavigationPayload dynamicPayload)
        {
            NavigateToDynamicVideos(dynamicPayload);
            return;
        }

        if (navigationContext.Parameter is not PublicationNavigationPayload payload)
        {
            NoDataVisibility = true;
            return;
        }

        if (Equals(_loadedPayload, payload))
        {
            if (!_hasLoadedPage)
            {
                RunFireAndForget(UpdatePublicationAsync(Pager.Current), nameof(UpdatePublicationAsync), _logger);
            }

            return;
        }

        InitView();
        _loadedPayload = payload;
        _loadedDynamicPayload = null;
        _mid = payload.Mid;
        if (payload.Zones.Count == 0)
        {
            TabHeaders.Add(new TabHeader
            {
                Id = 0,
                Title = DictionaryResource.GetString("AllPublicationZones"),
                SubTitle = "0"
            });
        }
        else
        {
            foreach (var zone in payload.Zones)
            {
                TabHeaders.Add(new TabHeader
                {
                    Id = zone.TypeId,
                    Title = zone.Name,
                    SubTitle = zone.Count.ToString(CultureInfo.CurrentCulture)
                });
            }
        }

        var selectedTab = TabHeaders.FirstOrDefault(item => item.Id == payload.SelectedTypeId);
        if (selectedTab == null)
        {
            NoDataVisibility = true;
            return;
        }

        _suppressTabSelection = true;
        try
        {
            SelectTabId = TabHeaders.IndexOf(selectedTab);
        }
        finally
        {
            _suppressTabSelection = false;
        }

        ConfigurePager(1, GetPageCount(selectedTab));
    }

    private void NavigateToDynamicVideos(DynamicVideoNavigationPayload payload)
    {
        if (Equals(_loadedDynamicPayload, payload))
        {
            if (!_hasLoadedPage)
            {
                RunFireAndForget(UpdatePublicationAsync(Pager.Current), nameof(UpdatePublicationAsync), _logger);
            }

            return;
        }

        InitView();
        _loadedPayload = null;
        _loadedDynamicPayload = payload;
        _dynamicVideoMode = true;
        _dynamicOffsets[1] = null;
        _mid = payload.Mid;
        PageTitle = DictionaryResource.GetString("DynamicVideos");
        SearchVisibility = false;
        TabHeaders.Add(new TabHeader
        {
            Id = 0,
            Title = DictionaryResource.GetString("DynamicVideos"),
            SubTitle = string.Empty
        });

        _suppressTabSelection = true;
        try
        {
            SelectTabId = 0;
        }
        finally
        {
            _suppressTabSelection = false;
        }

        ConfigurePager(1, 1);
    }
}
