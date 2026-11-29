using DownKyi.Infrastructure.Settings.Models;

namespace DownKyi.Infrastructure.Settings;

public partial class SettingsManager
{
    private readonly WindowSettings _windowSettings = new();

    public WindowSettings GetWindowSettings()
    {
        if (_appSettings.WindowSettings == null)
        {
            SettingWindowSettings(_windowSettings);
            return _windowSettings;
        }

        return _appSettings.WindowSettings;
    }

    public bool SettingWindowSettings(WindowSettings windowSettings)
    {
        return SetProperty(
            _appSettings.WindowSettings,
            windowSettings,
            v => _appSettings.WindowSettings = v);
    }
}
