using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Traygent.UI.Flyout;

/// <summary>
/// Tuned Win11 Desktop Acrylic backdrop that eliminates the washed-out gray shift on window focus:
/// - Keeps IsInputActive locked to true (like native Windows 11 Quick Settings / Notification flyouts)
/// - Uses a deeper charcoal tint + balanced LuminosityOpacity in Dark mode so bright windows behind
///   the flyout do not wash it out into haze, while matching FallbackColor closely.
/// - Fully guarded against rapid theme/backdrop switching and disposal races.
/// </summary>
internal sealed class TunedAcrylicBackdrop : SystemBackdrop
{
    private DesktopAcrylicController? _controller;
    private SystemBackdropConfiguration? _config;
    private bool _isDark;
    private bool _disconnected;

    public TunedAcrylicBackdrop(bool isDark)
    {
        _isDark = isDark;
    }

    public void UpdateTheme(bool isDark)
    {
        _isDark = isDark;
        if (_disconnected) return;
        ApplyTuning();
    }

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(connectedTarget, xamlRoot);
        _disconnected = false;
        try
        {
            if (!DesktopAcrylicController.IsSupported()) return;
            _controller = new DesktopAcrylicController();
            _config = GetDefaultSystemBackdropConfiguration(connectedTarget, xamlRoot);
            _config.IsInputActive = true;
            ApplyTuning();
            _controller.SetSystemBackdropConfiguration(_config);
            _controller.AddSystemBackdropTarget(connectedTarget);
        }
        catch
        {
            DisposeControllerSafe();
        }
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        _disconnected = true;
        base.OnTargetDisconnected(disconnectedTarget);
        DisposeControllerSafe();
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
    {
        if (_disconnected || _config is null || _controller is null) return;
        try
        {
            _config.Theme = _isDark ? SystemBackdropTheme.Dark : SystemBackdropTheme.Light;
            _config.IsInputActive = true;
            ApplyTuning();
        }
        catch { }
    }

    private void ApplyTuning()
    {
        var ctrl = _controller;
        if (_disconnected || ctrl is null) return;
        try
        {
            if (_config is not null)
            {
                _config.Theme = _isDark ? SystemBackdropTheme.Dark : SystemBackdropTheme.Light;
                _config.IsInputActive = true;
            }

            if (_isDark)
            {
                ctrl.TintColor = Color.FromArgb(255, 22, 24, 30);
                ctrl.TintOpacity = 0.72f;
                ctrl.LuminosityOpacity = 0.88f;
                ctrl.FallbackColor = Color.FromArgb(255, 24, 26, 32);
            }
            else
            {
                ctrl.TintColor = Color.FromArgb(255, 248, 250, 253);
                ctrl.TintOpacity = 0.78f;
                ctrl.LuminosityOpacity = 0.90f;
                ctrl.FallbackColor = Color.FromArgb(255, 245, 247, 251);
            }
        }
        catch { }
    }

    private void DisposeControllerSafe()
    {
        var ctrl = _controller;
        _controller = null;
        _config = null;
        if (ctrl is not null)
        {
            try { ctrl.Dispose(); } catch { }
        }
    }
}
