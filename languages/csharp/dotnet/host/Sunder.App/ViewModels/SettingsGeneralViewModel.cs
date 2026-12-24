using Sunder.App.Services;

namespace Sunder.App.ViewModels;

public sealed partial class SettingsGeneralViewModel : ViewModelBase
{
    private readonly Func<LoginStartup> _registration;

    internal SettingsGeneralViewModel(Func<LoginStartup> registration) => _registration = registration;

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private bool _startAtLogin;

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private bool _openWindowAtLogin;

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private bool _canConfigure;

    partial void OnStartAtLoginChanged(bool value)
    {
        if (!value) OpenWindowAtLogin = false;
    }

    internal void LoadSettings()
    {
        CanConfigure = false;
        StartAtLogin = false;
        OpenWindowAtLogin = false;
        var mode = _registration().Read();
        StartAtLogin = mode != LoginMode.Disabled;
        OpenWindowAtLogin = mode == LoginMode.Window;
        CanConfigure = true;
    }

    internal void Save()
    {
        if (!CanConfigure) throw new InvalidOperationException("Login startup settings could not be loaded.");
        _registration().Save(!StartAtLogin ? LoginMode.Disabled : OpenWindowAtLogin ? LoginMode.Window : LoginMode.Background);
    }
}
