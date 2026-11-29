using System.Net;
using DownKyi.Application.Settings;

namespace DownKyi.Infrastructure.Settings
{
    public partial class SettingsManager
    {
        private const AllowStatus IsLiftingOfRegion = AllowStatus.Yes;

        private const string UserAgent = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

        private const NetworkProxy NetworkProxy = DownKyi.Application.Settings.NetworkProxy.None;

        private const int MaxCurrentDownloads = 3;

        private const int Split = 8;

        private const AllowStatus IsHttpProxy = AllowStatus.No;
        private readonly string _httpProxy = string.Empty;
        private const int HttpProxyListenPort = 0;

        public AllowStatus GetIsLiftingOfRegion()
        {
            if (_appSettings.Network.IsLiftingOfRegion == AllowStatus.None)
            {
                SetIsLiftingOfRegion(IsLiftingOfRegion);
                return IsLiftingOfRegion;
            }

            return _appSettings.Network.IsLiftingOfRegion;
        }

        public bool SetIsLiftingOfRegion(AllowStatus isLiftingOfRegion)
        {
            return SetProperty(
                _appSettings.Network.IsLiftingOfRegion,
                isLiftingOfRegion,
                v => _appSettings.Network.IsLiftingOfRegion = v);
        }

        public string GetUserAgent()
        {
            if (string.IsNullOrEmpty(_appSettings.Network.UserAgent))
            {
                SetUserAgent(UserAgent);
                return UserAgent;
            }

            return _appSettings.Network.UserAgent;
        }

        public bool SetUserAgent(string userAgent)
        {
            return SetProperty(
                _appSettings.Network.UserAgent,
                userAgent,
                v => _appSettings.Network.UserAgent = v);
        }

        public NetworkProxy GetNetworkProxy()
        {
            if (_appSettings.Network.NetworkProxy != NetworkProxy.None) return _appSettings.Network.NetworkProxy;
            SetNetworkProxy(NetworkProxy);
            return NetworkProxy;
        }

        public bool SetNetworkProxy(NetworkProxy networkProxy)
        {
            return SetProperty(
                _appSettings.Network.NetworkProxy,
                networkProxy,
                v => _appSettings.Network.NetworkProxy = v);
        }

        public string GetCustomProxy()
        {
            if (_appSettings.Network.CustomNetworkProxy is null)
            {
                SetCustomProxy(string.Empty);
            }

            return _appSettings.Network.CustomNetworkProxy ?? string.Empty;
        }

        public bool SetCustomProxy(string proxyAddress)
        {
            try
            {
                _ = new WebProxy(proxyAddress);
                return SetProperty(
                    _appSettings.Network.CustomNetworkProxy,
                    proxyAddress,
                    v => _appSettings.Network.CustomNetworkProxy = v);
            }
            catch (UriFormatException)
            {
                return false;
            }
        }

        public int GetMaxCurrentDownloads()
        {
            if (_appSettings.Network.MaxCurrentDownloads != -1) return _appSettings.Network.MaxCurrentDownloads;
            SetMaxCurrentDownloads(MaxCurrentDownloads);
            return MaxCurrentDownloads;
        }

        public bool SetMaxCurrentDownloads(int maxCurrentDownloads)
        {
            return SetProperty(
                _appSettings.Network.MaxCurrentDownloads,
                maxCurrentDownloads,
                v => _appSettings.Network.MaxCurrentDownloads = v);
        }

        public int GetSplit()
        {
            if (_appSettings.Network.Split != -1) return _appSettings.Network.Split;
            SetSplit(Split);
            return Split;
        }

        public bool SetSplit(int split)
        {
            return SetProperty(
                _appSettings.Network.Split,
                split,
                v => _appSettings.Network.Split = v);
        }

        public AllowStatus GetIsHttpProxy()
        {
            if (_appSettings.Network.IsHttpProxy != AllowStatus.None) return _appSettings.Network.IsHttpProxy;
            SetIsHttpProxy(IsHttpProxy);
            return IsHttpProxy;
        }

        public bool SetIsHttpProxy(AllowStatus isHttpProxy)
        {
            return SetProperty(
                _appSettings.Network.IsHttpProxy,
                isHttpProxy,
                v => _appSettings.Network.IsHttpProxy = v);
        }

        public string GetHttpProxy()
        {
            if (_appSettings.Network.HttpProxy != null) return _appSettings.Network.HttpProxy;
            SetHttpProxy(_httpProxy);
            return _httpProxy;
        }

        public bool SetHttpProxy(string httpProxy)
        {
            return SetProperty(
                _appSettings.Network.HttpProxy,
                httpProxy,
                v => _appSettings.Network.HttpProxy = v);
        }

        public int GetHttpProxyListenPort()
        {
            if (_appSettings.Network.HttpProxyListenPort != -1) return _appSettings.Network.HttpProxyListenPort;
            SetHttpProxyListenPort(HttpProxyListenPort);
            return HttpProxyListenPort;
        }

        public bool SetHttpProxyListenPort(int httpProxyListenPort)
        {
            return SetProperty(
                _appSettings.Network.HttpProxyListenPort,
                httpProxyListenPort,
                v => _appSettings.Network.HttpProxyListenPort = v);
        }
    }
}
