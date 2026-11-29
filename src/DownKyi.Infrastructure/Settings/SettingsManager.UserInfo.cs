using DownKyi.Infrastructure.Settings.Models;

namespace DownKyi.Infrastructure.Settings;

public partial class SettingsManager
{
    private readonly UserInfoSettings _userInfo = new()
    {
        Mid = -1,
        Name = "",
        IsLogin = false,
        IsVip = false
    };

    public UserInfoSettings GetUserInfo()
    {
        if (_appSettings.UserInfo == null)
        {
            SetUserInfo(_userInfo);
            return _userInfo;
        }

        return _appSettings.UserInfo;
    }

    public bool SetUserInfo(UserInfoSettings userInfo)
    {
        return SetProperty(
            _appSettings.UserInfo,
            userInfo,
            v => _appSettings.UserInfo = v);
    }
}
