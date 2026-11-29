using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using DownKyi.Application.Desktop;
using DownKyi.Images;
using DownKyi.Presentation;
using DownKyi.Utils;
using DownKyi.ViewModels.Friends;

namespace DownKyi.ViewModels
{
    internal class FriendsViewModel : ViewModelBase
    {
        private long mid = -1;
        private WeakReference<object>? _ownedChild;

        #region 页面属性申明

        private VectorImage _arrowBack = null!;

        public VectorImage ArrowBack
        {
            get => _arrowBack;
            set => SetProperty(ref _arrowBack, value);
        }

        private ObservableCollection<TabHeader> _tabHeaders = new();

        public ObservableCollection<TabHeader> TabHeaders
        {
            get => _tabHeaders;
            private set => SetProperty(ref _tabHeaders, value);
        }

        private int _selectTabId = -1;

        public int SelectTabId
        {
            get => _selectTabId;
            set => SetProperty(ref _selectTabId, value);
        }

        #endregion

        public FriendsViewModel(IDesktopInteractionContext desktopInteractions)
            : base(desktopInteractions)
        {
            ObserveRegion(AppNavigationRegion.Friends);
            #region 属性初始化

            ArrowBack = NavigationIcon.CreateArrowBack();

            TabHeaders = new ObservableCollection<TabHeader>
            {
                new() { Id = 0, Title = DictionaryResource.GetString("FriendFollowing") },
                new() { Id = 1, Title = DictionaryResource.GetString("FriendFollower") },
            };

            #endregion
        }

        #region 命令申明

        private RelayCommand? _backSpaceCommand;

        public RelayCommand BackSpaceCommand => _backSpaceCommand ??= new RelayCommand(ExecuteBackSpace);

        protected internal override void ExecuteBackSpace()
        {


            if (TryNavigateBack())
            {
                return;
            }

            NavigateToParent();
        }

        private RelayCommand<object>? _tabHeadersCommand;

        public RelayCommand<object> TabHeadersCommand => _tabHeadersCommand ??= RequiredParameterCommand.Create<object>(ExecuteTabHeadersCommand);

        private void ExecuteTabHeadersCommand(object parameter)
        {
            if (parameter is not TabHeader tabHeader)
            {
                return;
            }

            NavigationView(tabHeader.Id, true);
        }

        #endregion

        private void NavigationView(long id, bool isFirst)
        {
            var parameters = new Dictionary<string, object?>
            {
                ["mid"] = mid,
                ["isFirst"] = isFirst
            };

            switch (id)
            {
                case 0:
                    Navigation.NavigateRegion(
                        AppNavigationRegion.Friends,
                        AppRoute.Following,
                        parameters);
                    TrackActiveChild();
                    break;
                case 1:
                    Navigation.NavigateRegion(
                        AppNavigationRegion.Friends,
                        AppRoute.Follower,
                        parameters);
                    TrackActiveChild();
                    break;
            }
        }

        private void TrackActiveChild()
        {
            var activeChild = Navigation.GetActiveView(AppNavigationRegion.Friends);
            _ownedChild = activeChild == null ? null : new WeakReference<object>(activeChild);
        }

        public override void OnNavigatedTo(AppNavigationContext navigationContext)
        {
            ArgumentNullException.ThrowIfNull(navigationContext);
            base.OnNavigatedTo(navigationContext);


            var parameter = navigationContext.Parameters.GetValue<Dictionary<string, object>>("Parameter");
            if (parameter == null)
            {
                return;
            }

            var targetMid = (long)parameter["mid"];
            if (mid == targetMid)
            {
                if (_ownedChild == null ||
                    !_ownedChild.TryGetTarget(out var ownedChild) ||
                    !ReferenceEquals(
                        ownedChild,
                        Navigation.GetActiveView(AppNavigationRegion.Friends)))
                {
                    NavigationView(SelectTabId, true);
                }

                return;
            }

            mid = targetMid;
            SelectTabId = (int)parameter["friendId"];

            PropertyChangeAsync(() =>
            {
                NavigationView(SelectTabId, true);
            });
        }
    }
}
