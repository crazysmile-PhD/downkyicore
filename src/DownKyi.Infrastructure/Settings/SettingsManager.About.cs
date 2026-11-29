using DownKyi.Application.Settings;
using DownKyi.Application.Versioning;

namespace DownKyi.Infrastructure.Settings;

public sealed partial class SettingsManager
{
    private const AllowStatus IsReceiveBetaVersion = AllowStatus.No;

    private const AllowStatus AutoUpdateWhenLaunch = AllowStatus.No;

    public AllowStatus GetIsReceiveBetaVersion()
    {
        if (_appSettings.About.IsReceiveBetaVersion == AllowStatus.None)
        {
            SetIsReceiveBetaVersion(IsReceiveBetaVersion);
            return IsReceiveBetaVersion;
        }

        return _appSettings.About.IsReceiveBetaVersion;
    }

    public bool SetIsReceiveBetaVersion(AllowStatus isReceiveBetaVersion)
    {
        return SetProperty(
            _appSettings.About.IsReceiveBetaVersion,
            isReceiveBetaVersion,
            v => _appSettings.About.IsReceiveBetaVersion = v);
    }

    public AllowStatus GetAutoUpdateWhenLaunch()
    {
        if (_appSettings.About.AutoUpdateWhenLaunch == AllowStatus.None)
        {
            SetAutoUpdateWhenLaunch(AutoUpdateWhenLaunch);
            return AutoUpdateWhenLaunch;
        }

        return _appSettings.About.AutoUpdateWhenLaunch;
    }

    public bool SetAutoUpdateWhenLaunch(AllowStatus autoUpdateWhenLaunch)
    {
        return SetProperty(
            _appSettings.About.AutoUpdateWhenLaunch,
            autoUpdateWhenLaunch,
            v => _appSettings.About.AutoUpdateWhenLaunch = v);
    }

    public string GetSkipVersionOnLaunch()
    {
        if (SemanticVersionPolicy.TryNormalizeIdentity(
                _appSettings.About.SkipVersionOnLaunch,
                out var normalizedVersion))
        {
            return normalizedVersion;
        }
        return string.Empty;
    }
}
