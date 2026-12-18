using KeyLink.Desktop.Collaboration.Input;
using KeyLink.Desktop.Preferences;
using KeyLink.Desktop.Views.Themes;
using KeyLink.Network;

namespace KeyLink.Desktop;

public sealed partial class MainWindow
{
    private readonly ClientPreferencesStore? _preferencesStore;
    private CrossingPositionMode _crossingPosition = CrossingPositionMode.Coordinates;

    private void LoadPreferences()
    {
        if (_preferencesStore is null) return;
        var settings = _preferencesStore.Read(out bool failed);
        _theme = ClientTheme.FromPreference(settings.Theme);
        _clipboardEnabled = settings.ClipboardEnabled;
        _clipboardTypes = settings.ClipboardTypes;
        _crossingPosition = settings.CrossingPosition;
        _screenshotShortcut = settings.ScreenshotShortcut;
        _inputSides = settings.InputSides;
        _placements = settings.ScreenPlacements;
        _discoverySubnets = settings.DiscoverySubnets;
        if (failed) AddDiagnostic("settings.read_failed", "本机设置", "无法读取此设备的本机偏好。", warning: true);
    }

    private void SelectTheme(ClientTheme selected)
    {
        if (ReferenceEquals(_theme, selected)) return;
        _theme = selected;
        ApplyTheme();
        if (_preferencesStore is null) return;
        if (TrySavePreferences(_discoverySubnets))
            ShowMessage($"已切换到{_theme.Name}主题");
        else
            ShowMessage("主题已切换，暂时无法保存到本机设置。");
    }

    private void SelectCrossingPosition(CrossingPositionMode mode)
    {
        if (_crossingPosition == mode) return;
        _crossingPosition = mode;
        if (_input is not null) _input.CrossingPosition = mode;
        if (_preferencesStore is not null && !TrySavePreferences(_discoverySubnets))
            ShowMessage("跨屏落点已切换，暂时无法保存到本机设置。");
    }

    private bool TrySavePreferences(DiscoverySubnet[] subnets)
    {
        if (_preferencesStore is null) return false;
        if (_preferencesStore.TryWrite(new ClientPreferences
        {
            Theme = _theme.Name,
            ClipboardEnabled = _clipboardEnabled,
            ClipboardTypes = _clipboardTypes,
            CrossingPosition = _crossingPosition,
            ScreenshotShortcut = _screenshotShortcut,
            InputSides = _inputSides,
            ScreenPlacements = _placements,
            DiscoverySubnets = subnets
        })) return true;
        AddDiagnostic("settings.write_failed", "本机设置", "未能保存本机偏好。", warning: true);
        return false;
    }
}
