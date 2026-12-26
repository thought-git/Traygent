using System.Runtime.InteropServices;
using Traygent.UI.Components;
using Traygent.UI.Interop;
using Traygent.UI.Ipc;
using Traygent.UI.Localization;
using Traygent.UI.Protocol;
using Traygent.UI.State;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.System;
using WinRT.Interop;

namespace Traygent.UI.Flyout;

public sealed partial class QuickFlyoutWindow : Window
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const uint WM_MOUSEACTIVATE = 0x0021;
    private const int MA_ACTIVATE = 1;
    private const int MA_NOACTIVATE = 3;
    private const int VK_ESCAPE = 0x1B;
    private const int GWLP_WNDPROC = -4;
    private const int GWL_EXSTYLE = -20;
    private const nint WS_EX_NOACTIVATE = 0x08000000;

    private sealed class QuestionDraft
    {
        public Dictionary<int, HashSet<string>> SelectedOptions { get; } = new();
        public Dictionary<int, string> CustomTexts { get; } = new();
    }

    private readonly DockStore _store;
    private readonly HubPipeClient _pipe;
    private readonly AppWindow _appWindow;
    private readonly nint _hwnd;
    private readonly LowLevelMouseProc _mouseHookProc;
    private readonly LowLevelKeyboardProc _keyboardHookProc;
    private readonly SubclassWndProc _subclassWndProc;
    private readonly nint _origWndProc;
    private readonly Dictionary<string, QuestionDraft> _questionDrafts = new();
    private readonly HashSet<string> _submittingRequestIds = new(StringComparer.Ordinal);

    private nint _capsuleHwnd;
    private nint _prevForegroundHwnd;
    private nint _mouseHook;
    private nint _keyboardHook;
    private bool _editingTextInput;
    private bool _refreshPendingAfterEdit;
    private bool _syncingSettings;
    private bool _dialogOpen;
    private bool _clearHistoryArmed;
    private int _clearArmVersion;
    private string _appliedThemeMode = string.Empty;
    private string _appliedFontFamily = string.Empty;
    private string _appliedLocale = string.Empty;
    private int _toastVersion;
    private string _activeTab = "all";
    private ApprovalViewDto? _reviewTarget;
    private ReviewChallengeDto? _reviewChallenge;
    private long _lastToggleTickMs;
    private bool _bindTaskbarOwnerForCurrentOpen = true;
    private bool _noticeReturnToSettings;
    private string _latestReleaseUrl = ComponentManagerClient.ReleasesPageUrl;
    private bool _checkingAppUpdate;
    private string? _armedAutoApproveSessionKey;
    private int _autoApproveArmVersion;

    public QuickFlyoutWindow(DockStore store, HubPipeClient pipe)
    {
        InitializeComponent();
        _store = store;
        _pipe = pipe;
        _mouseHookProc = OnLowLevelMouse;
        _keyboardHookProc = OnLowLevelKeyboard;
        _subclassWndProc = FlyoutWndProc;

        SystemBackdrop = new DesktopAcrylicBackdrop();

        _hwnd = WindowNative.GetWindowHandle(this);
        _origWndProc = SetWindowLongPtrW(_hwnd, GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(_subclassWndProc));

        var windowId = Win32Interop.GetWindowIdFromWindow(_hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Traygent.ico");
        if (File.Exists(iconPath)) _appWindow.SetIcon(iconPath);

        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = true;
            presenter.SetBorderAndTitleBar(true, false);
        }
        _appWindow.IsShownInSwitchers = false;
        _appWindow.Hide();

        Activated += OnWindowActivated;
        Closed += (_, _) =>
        {
            UninstallFlyoutInputHooks();
            Win32Shell.SetTaskbarOwner(_hwnd, attach: false);
        };
        _store.StateChanged += RefreshUi;
        _store.AutoMarkReadRequested += () => _ = MarkResultsReadOnHubAsync();
        _store.AgentAutoMarkReadRequested += agent => _ = MarkAgentResultsReadOnHubAsync(agent);
        _store.AutoApproveRequested += ap => _ = AutoApproveApprovalAsync(ap);
        ApplyThemeAndFont();
        ApplyLocalization(force: true);
    }

    public void ApplyLocalization(bool force = false)
    {
        var locale = Loc.ActiveLocale;
        if (!force && _appliedLocale == locale) return;
        _appliedLocale = locale;

        ToolTipService.SetToolTip(SoundPanelToggle, Loc.T("tooltip.sound"));
        ToolTipService.SetToolTip(DndToggle, Loc.T("tooltip.dnd"));
        ToolTipService.SetToolTip(PrivacyToggle, Loc.T("tooltip.privacy"));
        ToolTipService.SetToolTip(SettingsButton, Loc.T("tooltip.settings"));
        ToolTipService.SetToolTip(SoundPreviewBtn, Loc.T("tooltip.preview_sound"));
        ToolTipService.SetToolTip(SettingsSoundPreviewBtn, Loc.T("tooltip.preview_sound"));
        ToolTipService.SetToolTip(ExportHistoryBtn, Loc.T("tooltip.export_history"));
        ToolTipService.SetToolTip(ClearHistoryBtn, Loc.T("tooltip.clear_history"));
        ToolTipService.SetToolTip(RefreshAgentsBtn, Loc.T("tooltip.refresh_agents"));

        SoundEnableCheck.Content = Loc.T("sound.label");
        SoundPreviewLabel.Text = Loc.T("sound.preview");
        FooterHistoryLabel.Text = Loc.T("footer.history");

        ReviewBackLabel.Text = Loc.T("common.back");
        ReviewHeaderLabel.Text = Loc.T("review.header");
        ReviewRiskBadgeLabel.Text = Loc.T("badge.high_risk_full");
        ReviewSummaryHeader.Text = Loc.T("review.summary_label");
        ReviewRisksHeader.Text = Loc.T("review.risks_label");
        ReviewPathsHeader.Text = Loc.T("review.paths_label");
        ReviewAckCheck.Content = Loc.T("review.ack_checkbox");
        ReviewCancelBtn.Content = Loc.T("common.cancel");
        ConfirmHighRiskBtn.Content = Loc.T("review.confirm_btn");

        HistoryBackLabel.Text = Loc.T("common.back");
        HistoryHeaderLabel.Text = Loc.T("history.header");
        ExportHistoryLabel.Text = Loc.T("history.export");
        if (!_clearHistoryArmed) ClearHistoryText.Text = Loc.T("history.clear");

        SettingsHeaderLabel.Text = Loc.T("settings.header");
        SettingsBackLabel.Text = Loc.T("common.back");
        SettingsAppearanceTitle.Text = Loc.T("settings.section_appearance");
        SettingsThemeLabel.Text = Loc.T("settings.theme_label");
        SettingsLanguageLabel.Text = Loc.T("settings.language_label");
        SettingsFontLabel.Text = Loc.T("settings.font_label");
        ChangeCustomFontLabel.Text = Loc.T("settings.font_change");
        SettingsNotificationsTitle.Text = Loc.T("settings.section_notifications");
        SettingsSoundCheck.Content = Loc.T("sound.action_label");
        SettingsAlertControlTitle.Text = Loc.T("settings.alert_control_title");
        SettingsAlertControlSub.Text = Loc.T("settings.alert_control_sub");
        SettingsDndTitle.Text = Loc.T("settings.dnd_title");
        SettingsDndSub.Text = Loc.T("settings.dnd_sub");
        SettingsPrivacyTitle.Text = Loc.T("settings.privacy_title");
        SettingsPrivacySub.Text = Loc.T("settings.privacy_sub");
        SettingsGeneralTitle.Text = Loc.T("settings.section_general");
        SettingsAutoStartTitle.Text = Loc.T("settings.autostart_title");
        SettingsAutoStartSub.Text = Loc.T("settings.autostart_sub");
        SettingsHideTrayTitle.Text = Loc.T("settings.hide_tray_title");
        SettingsHideTraySub.Text = Loc.T("settings.hide_tray_sub");
        SettingsAgStrictTitle.Text = Loc.T("settings.ag_strict_title");
        SettingsAgStrictSub.Text = Loc.T("settings.ag_strict_sub");
        SettingsSkipAckTitle.Text = Loc.T("settings.skip_ack_title");
        SettingsSkipAckSub.Text = Loc.T("settings.skip_ack_sub");
        SettingsCheckUpdateLabel.Text = Loc.T("settings.check_update");
        SettingsOpenReleaseLabel.Text = Loc.T("settings.download_update");
        SettingsOpenRuntimeLabel.Text = Loc.T("settings.open_runtime");
        SettingsOpenNoticeLabel.Text = Loc.T("settings.open_notice");
        NoticeHeaderLabel.Text = Loc.T("notice.header");
        NoticeBackLabel.Text = Loc.T("common.back");
        NoticeGuideTitle.Text = Loc.T("notice.guide_title");
        NoticeGuideBody.Text = Loc.T("notice.guide_body");
        NoticeLimitsTitle.Text = Loc.T("notice.limits_title");
        NoticeLimitsBody.Text = Loc.T("notice.limits_body");
        NoticeSecurityTitle.Text = Loc.T("notice.security_title");
        NoticeSecurityBody.Text = Loc.T("notice.security_body");
        NoticeAcceptLabel.Text = Loc.T("notice.accept_btn");
        SettingsAgentsTitle.Text = Loc.T("settings.section_agents");
        RefreshAgentsLabel.Text = Loc.T("common.refresh");
        SettingsFooterTip.Text = Loc.T("settings.footer_tip");

        AlertHeaderLabel.Text = Loc.T("alert.header");
        AlertBackLabel.Text = Loc.T("common.back");
        AlertDescLabel.Text = Loc.T("alert.desc");
        AlertAllOnLabel.Text = Loc.T("alert.preset_all_on");
        AlertActionOnlyLabel.Text = Loc.T("alert.preset_action_sound");

        ApplyComponentsLocalization();
        ApplyAppearanceLocalization();
    }

    private int _appliedAppearanceRevision = -1;

    public void ApplyThemeAndFont()
    {
        if (_appliedThemeMode != _store.ThemeMode)
        {
            _appliedThemeMode = _store.ThemeMode;
            ThemeHost.RequestedTheme = _store.ThemeMode switch
            {
                "dark" => ElementTheme.Dark,
                "light" => ElementTheme.Light,
                _ => ElementTheme.Default
            };
            Win32Shell.SetWindowImmersiveDarkMode(_hwnd, _store.ResolveIsDarkFlyout());
            _quickLaunchIconCache.Clear();
        }

        if (_appliedAppearanceRevision != _store.AppearanceRevision)
        {
            _appliedAppearanceRevision = _store.AppearanceRevision;
            ApplyActiveThemePackVisuals();
        }

        var fontName = _store.ResolveFontFamilyName();
        if (_appliedFontFamily != fontName)
        {
            _appliedFontFamily = fontName;
            var font = new FontFamily(fontName);
            ThemeHost.FontFamily = font;
            Application.Current.Resources["ContentControlThemeFontFamily"] = font;
        }
    }

    private void ApplyActiveThemePackVisuals()
    {
        string? flyoutBgHex = null;
        string? textPrimaryHex = null;
        string? textSecondaryHex = null;
        string? imgFullPath = null;
        double imgOpacity = 0.25;
        string imgStretch = "UniformToFill";
        double imgScale = 1.0;
        double imgOffsetX = 0.0;
        double imgOffsetY = 0.0;

        var themeComp = ComponentRegistry.GetTheme(_store.ActiveThemePackId);
        if (themeComp is not null && File.Exists(themeComp.ThemeFilePath))
        {
            try
            {
                using var fs = new FileStream(themeComp.ThemeFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var doc = System.Text.Json.JsonDocument.Parse(fs);
                var root = doc.RootElement;
                if (root.TryGetProperty("flyout_background", out var bgProp) && bgProp.ValueKind == System.Text.Json.JsonValueKind.String)
                    flyoutBgHex = bgProp.GetString();
                if (root.TryGetProperty("text_primary", out var tpProp) && tpProp.ValueKind == System.Text.Json.JsonValueKind.String)
                    textPrimaryHex = tpProp.GetString();
                if (root.TryGetProperty("text_secondary", out var tsProp) && tsProp.ValueKind == System.Text.Json.JsonValueKind.String)
                    textSecondaryHex = tsProp.GetString();
                if (root.TryGetProperty("background_image", out var imgProp) && imgProp.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    var rel = imgProp.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(rel) && !rel.Contains(".."))
                    {
                        var full = Path.GetFullPath(Path.Combine(themeComp.RootDir, rel));
                        var rootDir = Path.GetFullPath(themeComp.RootDir);
                        if (full.StartsWith(rootDir, StringComparison.OrdinalIgnoreCase) && File.Exists(full))
                            imgFullPath = full;
                    }
                }
                if (root.TryGetProperty("background_image_opacity", out var opProp) && opProp.ValueKind == System.Text.Json.JsonValueKind.Number)
                    imgOpacity = Math.Clamp(opProp.GetDouble(), 0.0, 1.0);
                if (root.TryGetProperty("background_image_stretch", out var stProp) && stProp.ValueKind == System.Text.Json.JsonValueKind.String)
                    imgStretch = stProp.GetString() ?? "UniformToFill";
                if (root.TryGetProperty("background_image_scale", out var scProp) && scProp.ValueKind == System.Text.Json.JsonValueKind.Number)
                    imgScale = Math.Clamp(scProp.GetDouble(), 1.0, 3.0);
                if (root.TryGetProperty("background_image_offset_x", out var oxProp) && oxProp.ValueKind == System.Text.Json.JsonValueKind.Number)
                    imgOffsetX = Math.Clamp(oxProp.GetDouble(), -1.0, 1.0);
                if (root.TryGetProperty("background_image_offset_y", out var oyProp) && oyProp.ValueKind == System.Text.Json.JsonValueKind.Number)
                    imgOffsetY = Math.Clamp(oyProp.GetDouble(), -1.0, 1.0);
            }
            catch { }
        }
        else
        {
            var custom = _store.CustomAppearance;
            flyoutBgHex = custom.FlyoutBackground;
            textPrimaryHex = custom.TextPrimaryColor;
            textSecondaryHex = custom.TextSecondaryColor;
            if (!string.IsNullOrWhiteSpace(custom.BackgroundImagePath) && File.Exists(custom.BackgroundImagePath))
                imgFullPath = custom.BackgroundImagePath;
            imgOpacity = Math.Clamp(custom.BackgroundImageOpacity, 0.0, 1.0);
            imgStretch = custom.BackgroundImageStretch;
            imgScale = Math.Clamp(custom.BackgroundImageScale, 1.0, 3.0);
            imgOffsetX = Math.Clamp(custom.BackgroundImageOffsetX, -1.0, 1.0);
            imgOffsetY = Math.Clamp(custom.BackgroundImageOffsetY, -1.0, 1.0);
        }

        var bgColor = ParseThemeHexColor(flyoutBgHex);
        RootGrid.Background = bgColor.HasValue ? new SolidColorBrush(bgColor.Value) : null;

        // Apply custom font colors for readability over any custom background.
        var tpColor = ParseThemeHexColor(textPrimaryHex);
        if (tpColor.HasValue)
        {
            var brush = new SolidColorBrush(tpColor.Value);
            ThemeHost.Foreground = brush;
            ThemeHost.Resources["TextFillColorPrimaryBrush"] = brush;
        }
        else
        {
            ThemeHost.ClearValue(Control.ForegroundProperty);
            ThemeHost.Resources.Remove("TextFillColorPrimaryBrush");
        }

        var tsColor = ParseThemeHexColor(textSecondaryHex);
        if (tsColor.HasValue)
        {
            var brush = new SolidColorBrush(tsColor.Value);
            ThemeHost.Resources["TextFillColorSecondaryBrush"] = brush;
            ThemeHost.Resources["TextFillColorTertiaryBrush"] = new SolidColorBrush(
                Windows.UI.Color.FromArgb((byte)(tsColor.Value.A * 0.8), tsColor.Value.R, tsColor.Value.G, tsColor.Value.B));
        }
        else
        {
            ThemeHost.Resources.Remove("TextFillColorSecondaryBrush");
            ThemeHost.Resources.Remove("TextFillColorTertiaryBrush");
        }

        ThemeBgImage.Source = null;
        ThemeBgImage.Visibility = Visibility.Collapsed;
        if (!string.IsNullOrWhiteSpace(imgFullPath) && File.Exists(imgFullPath))
        {
            try
            {
                using var imgFs = new FileStream(imgFullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (imgFs.Length > 0 && imgFs.Length <= 8 * 1024 * 1024)
                {
                    var ms = new MemoryStream((int)imgFs.Length);
                    imgFs.CopyTo(ms);
                    ms.Position = 0;
                    var bmp = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
                    bmp.SetSource(ms.AsRandomAccessStream());
                    ThemeBgImage.Source = bmp;
                    ThemeBgImage.Opacity = imgOpacity;
                    ThemeBgImage.Stretch = imgStretch switch
                    {
                        "Uniform" => Stretch.Uniform,
                        "Fill" => Stretch.Fill,
                        _ => Stretch.UniformToFill
                    };
                    ThemeBgTransform.ScaleX = imgScale;
                    ThemeBgTransform.ScaleY = imgScale;
                    var rw = RootGrid.ActualWidth > 10 ? RootGrid.ActualWidth : 410;
                    var rh = RootGrid.ActualHeight > 10 ? RootGrid.ActualHeight : 560;
                    ThemeBgTransform.TranslateX = imgOffsetX * rw * 0.5;
                    ThemeBgTransform.TranslateY = imgOffsetY * rh * 0.5;
                    ThemeBgImage.Visibility = Visibility.Visible;
                }
            }
            catch
            {
                ThemeBgImage.Source = null;
                ThemeBgImage.Visibility = Visibility.Collapsed;
            }
        }
    }

    private static Windows.UI.Color? ParseThemeHexColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        var s = hex.Trim().TrimStart('#');
        try
        {
            if (s.Length == 6)
            {
                return Windows.UI.Color.FromArgb(255,
                    Convert.ToByte(s[0..2], 16),
                    Convert.ToByte(s[2..4], 16),
                    Convert.ToByte(s[4..6], 16));
            }
            if (s.Length == 8)
            {
                return Windows.UI.Color.FromArgb(
                    Convert.ToByte(s[0..2], 16),
                    Convert.ToByte(s[2..4], 16),
                    Convert.ToByte(s[4..6], 16),
                    Convert.ToByte(s[6..8], 16));
            }
        }
        catch { }
        return null;
    }

    private void ShowToast(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            ToastBanner.Text = string.Empty;
            ToastOverlay.Visibility = Visibility.Collapsed;
            return;
        }
        ToastBanner.Text = message;
        ToastOverlay.Visibility = Visibility.Visible;
        var ver = ++_toastVersion;
        _ = Task.Delay(3800).ContinueWith(_ =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_toastVersion == ver)
                {
                    ToastBanner.Text = string.Empty;
                    ToastOverlay.Visibility = Visibility.Collapsed;
                }
            });
        });
    }

    public void SetCapsuleHwnd(nint capsuleHwnd) => _capsuleHwnd = capsuleHwnd;

    private nint FlyoutWndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        return CallWindowProcW(_origWndProc, hwnd, msg, wParam, lParam);
    }

    private void EnterTextInputMode()
    {
        if (!_editingTextInput)
        {
            _editingTextInput = true;
            _store.IsEditingTextInput = true;
        }
        _ = Win32Shell.TrySetForeground(_hwnd);
    }

    private void ExitTextInputMode(bool restoreTaskbarHold)
    {
        if (_editingTextInput)
        {
            _editingTextInput = false;
            _store.IsEditingTextInput = false;
            if (_refreshPendingAfterEdit)
            {
                _refreshPendingAfterEdit = false;
                RefreshUi();
            }
        }
    }

    public void ToggleNearAnchor(int anchorX, int anchorY, int anchorW, int anchorH, double scale, bool retractTaskbar = false)
    {
        _lastToggleTickMs = Environment.TickCount64;
        if (_store.FlyoutVisible)
        {
            HideFlyout(restorePreviousForeground: true);
        }
        else
        {
            ShowNearAnchor(anchorX, anchorY, anchorW, anchorH, scale, retractTaskbar);
        }
    }

    public void ShowNearAnchor(int anchorX, int anchorY, int anchorW, int anchorH, double scale, bool retractTaskbar = false)
    {
        var curFg = Win32Shell.GetCurrentForegroundWindow();
        var openedFromShellOverlay = retractTaskbar || curFg == 0 || Win32Shell.IsShellOverlayWindow(curFg);
        if (curFg != 0 && curFg != _hwnd && curFg != _capsuleHwnd && !openedFromShellOverlay && !Win32Shell.IsTaskbarWindow(curFg))
        {
            _prevForegroundHwnd = curFg;
        }

        var s = scale > 0 ? scale : 1.0;
        var widthPx = (int)Math.Round(408 * s);
        var heightPx = (int)Math.Round(568 * s);
        var gapPx = (int)Math.Round(8 * s);
        var marginPx = (int)Math.Round(12 * s);

        // Anchor consistently above the expanded taskbar height (same position for hover & Win-key opens).
        var effectiveAnchorY = anchorY;
        var env = Win32Shell.QueryTaskbarPlacement();
        _bindTaskbarOwnerForCurrentOpen = !(retractTaskbar && env.Found && env.AutoHide);
        if (env.Found && env.Height > 0)
        {
            var expandedTaskbarTop = env.MonitorBottom - env.Height;
            var expandedCapsuleY = expandedTaskbarTop + Math.Max(0, (env.Height - anchorH) / 2);
            effectiveAnchorY = Math.Min(anchorY, expandedCapsuleY);
        }

        var minLeft = env.Found ? env.MonitorLeft + marginPx : marginPx;
        var maxLeft = env.Found ? Math.Max(minLeft, env.MonitorRight - widthPx - marginPx) : Math.Max(minLeft, anchorX);
        var left = Math.Clamp(anchorX, minLeft, maxLeft);
        var top = Math.Max(marginPx, effectiveAnchorY - heightPx - gapPx);

        _appWindow.MoveAndResize(new RectInt32(left, top, widthPx, heightPx));
        _store.FlyoutVisible = true;
        _store.ClearFlashesOnView();
        if (_store.NeedsFirstRunNotice)
        {
            ShowNoticeSubView(fromSettings: false);
        }
        else
        {
            ShowMainSubView();
        }
        RefreshUi();

        if (_bindTaskbarOwnerForCurrentOpen)
        {
            // Bottom-edge hover open (normal case): bind GW_OWNER = Shell_TrayWnd so taskbar stays expanded.
            if (env.AutoHide && !env.IsVisibleOnScreen)
            {
                _ = Win32Shell.HoldTaskbarOpen();
            }
            _ = Win32Shell.SetTaskbarOwner(_hwnd, attach: true);
            _appWindow.Show(true);
            _ = Win32Shell.SetTaskbarOwner(_hwnd, attach: true);
            _ = Win32Shell.TryForceForeground(_hwnd);
        }
        else
        {
            // Win-key Start Menu open under auto-hide taskbar: dismiss Start Menu cleanly via desktop shell,
            // then show & activate flyout without binding GW_OWNER so Start Menu + taskbar retract.
            _ = Win32Shell.SetTaskbarOwner(_hwnd, attach: false);
            Win32Shell.DismissStartMenu();
            _appWindow.Show(true);
            _ = Win32Shell.TryForceForeground(_hwnd);
        }
        InstallFlyoutInputHooks();

        // Displaying completed/error results in the flyout automatically marks them as read
        // (pending approval cards remain untouched until explicitly decided).
        if (_store.HasUnreadResults())
        {
            _store.MarkLocalResultsRead();
            _ = MarkResultsReadOnHubAsync();
        }
    }

    public void ShowSettingsNearAnchor(int anchorX, int anchorY, int anchorW, int anchorH, double scale)
    {
        if (!_store.FlyoutVisible)
        {
            ShowNearAnchor(anchorX, anchorY, anchorW, anchorH, scale);
        }
        ShowSettingsSubView();
    }

    private async Task MarkResultsReadOnHubAsync()
    {
        if (!string.IsNullOrEmpty(_store.HubEpoch) && _store.HubEpoch != "demo-epoch")
        {
            await _pipe.MarkReadAsync(_store.HubEpoch);
        }
    }

    private async Task MarkAgentResultsReadOnHubAsync(string agentKey)
    {
        if (!string.IsNullOrEmpty(_store.HubEpoch) && _store.HubEpoch != "demo-epoch")
        {
            await _pipe.MarkReadAsync(_store.HubEpoch, agent: agentKey);
        }
    }

    public void HideFlyout(bool restorePreviousForeground = false)
    {
        ExitTextInputMode(restoreTaskbarHold: false);
        UninstallFlyoutInputHooks();
        _store.FlyoutVisible = false;
        _store.SetListFrozen(false);
        _reviewTarget = null;
        _reviewChallenge = null;
        _armedAutoApproveSessionKey = null;
        _autoApproveArmVersion++;
        _appWindow.Hide();
        Win32Shell.SetTaskbarOwner(_hwnd, attach: false);

        if (restorePreviousForeground && _prevForegroundHwnd != 0)
        {
            var prev = _prevForegroundHwnd;
            _prevForegroundHwnd = 0;
            _ = Win32Shell.TrySetForeground(prev);
        }
    }

    private void InstallFlyoutInputHooks()
    {
        var hMod = GetModuleHandleW(null);
        if (_mouseHook == 0)
        {
            _mouseHook = SetWindowsHookExW(WH_MOUSE_LL, _mouseHookProc, hMod, 0);
        }
        if (_keyboardHook == 0)
        {
            _keyboardHook = SetWindowsHookExKeyboardW(WH_KEYBOARD_LL, _keyboardHookProc, hMod, 0);
        }
    }

    private void UninstallFlyoutInputHooks()
    {
        if (_mouseHook != 0)
        {
            _ = UnhookWindowsHookEx(_mouseHook);
            _mouseHook = 0;
        }
        if (_keyboardHook != 0)
        {
            _ = UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = 0;
        }
    }

    private nint OnLowLevelMouse(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && _store.FlyoutVisible && !_dialogOpen)
        {
            var msg = (int)wParam;
            if (msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN)
            {
                var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                var pt = info.pt;
                if (!IsPointInWindow(_hwnd, pt) && !IsPointInWindow(_capsuleHwnd, pt))
                {
                    DispatcherQueue.TryEnqueue(() => HideFlyout());
                }
            }
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private nint OnLowLevelKeyboard(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && _store.FlyoutVisible && !_editingTextInput && (int)wParam == WM_KEYDOWN)
        {
            var vk = Marshal.ReadInt32(lParam);
            if (vk == VK_ESCAPE)
            {
                DispatcherQueue.TryEnqueue(HandleEscapePressed);
            }
        }
        return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    private void HandleEscapePressed()
    {
        if (!_store.FlyoutVisible) return;
        if (ComponentsView.Visibility == Visibility.Visible)
        {
            if (_componentsReturnToMain) ShowMainSubView();
            else ShowSettingsSubView();
        }
        else if (NoticeView.Visibility == Visibility.Visible)
        {
            if (_noticeReturnToSettings) ShowSettingsSubView();
            else HideFlyout(restorePreviousForeground: true);
        }
        else if (AlertSettingsView.Visibility == Visibility.Visible)
        {
            ShowSettingsSubView();
        }
        else if (ReviewView.Visibility == Visibility.Visible
            || HistoryView.Visibility == Visibility.Visible
            || SettingsView.Visibility == Visibility.Visible)
        {
            ShowMainSubView();
        }
        else
        {
            HideFlyout(restorePreviousForeground: true);
        }
    }

    private static bool IsPointInWindow(nint hwnd, Win32Shell.POINT pt)
    {
        if (hwnd == 0 || !Win32Shell.TryGetWindowRectFast(hwnd, out var rc)) return false;
        return pt.X >= rc.Left && pt.X <= rc.Right && pt.Y >= rc.Top && pt.Y <= rc.Bottom;
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (!_store.FlyoutVisible || _dialogOpen) return;

        if (args.WindowActivationState != WindowActivationState.Deactivated)
        {
            if (_bindTaskbarOwnerForCurrentOpen)
            {
                _ = Win32Shell.SetTaskbarOwner(_hwnd, attach: true);
            }
            return;
        }

        var fg = Win32Shell.GetCurrentForegroundWindow();
        if (fg != 0
            && fg != _hwnd
            && fg != _capsuleHwnd
            && !Win32Shell.IsTaskbarWindow(fg)
            && !Win32Shell.IsStartOrSearchOverlayWindow(fg))
        {
            HideFlyout();
        }
    }

    private void RootGrid_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            HandleEscapePressed();
            e.Handled = true;
        }
    }

    public void RefreshUi()
    {
        ApplyThemeAndFont();
        ApplyLocalization();
        // Zero XAML tree churn while the flyout window is hidden; ShowNearAnchor always refreshes on open.
        if (!_store.FlyoutVisible) return;
        DndToggle.IsChecked = _store.DoNotDisturb;
        PrivacyToggle.IsChecked = _store.PrivacyMode;
        SoundEnableCheck.IsChecked = _store.SoundEnabled;
        if (Math.Abs(SoundVolumeSlider.Value - _store.SoundVolumePercent) > 0.5)
        {
            SoundVolumeSlider.Value = _store.SoundVolumePercent;
        }
        SoundVolumeText.Text = $"{_store.SoundVolumePercent}%";
        SoundToggleIcon.Glyph = _store.SoundEnabled && _store.SoundVolumePercent > 0 ? "\uE767" : "\uE74F";
        PrivacyToggleIcon.Glyph = _store.PrivacyMode ? "\uED1A" : "\uE7B3";

        if (SettingsView.Visibility == Visibility.Visible)
        {
            SettingsAgStrictSection.Visibility = ComponentRegistry.GetAgent("antigravity") is not null
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        StatusText.Text = _store.IsConnected ? Loc.T("status.online") : Loc.T("status.offline");
        StatusDot.Fill = new SolidColorBrush(_store.IsConnected
            ? Windows.UI.Color.FromArgb(255, 81, 213, 148)
            : Windows.UI.Color.FromArgb(255, 255, 160, 67));
        StatusPill.Background = new SolidColorBrush(_store.IsConnected
            ? Windows.UI.Color.FromArgb(32, 81, 213, 148)
            : Windows.UI.Color.FromArgb(36, 255, 160, 67));

        RenderQuickLaunchBar();

        var approvals = _store.Approvals;
        var sessions = _store.Sessions;
        var waitingSessions = sessions.Where(s => s.State == "waiting" && s.PendingCount == 0).ToList();
        var results = sessions.Where(s => s.State != "waiting" && (s.UnreadCompleted > 0 || s.UnreadErrors > 0 || s.State is "idle" or "error")).ToList();
        var running = sessions.Where(s => s.State == "running").ToList();

        var totalAll = approvals.Count + sessions.Count;
        TabAll.Content = BuildCenteredTabLabel(totalAll > 0 ? $"{Loc.T("tab.all")} {totalAll}" : Loc.T("tab.all"));
        TabPending.Content = BuildCenteredTabLabel(_store.TotalPendingCount > 0 ? $"{Loc.T("tab.pending")} {_store.TotalPendingCount}" : Loc.T("tab.pending"));
        TabResults.Content = BuildCenteredTabLabel(results.Count > 0 ? $"{Loc.T("tab.results")} {results.Count}" : Loc.T("tab.results"));
        TabRunning.Content = BuildCenteredTabLabel(running.Count > 0 ? $"{Loc.T("tab.running")} {running.Count}" : Loc.T("tab.running"));
        UpdateActiveTabStyles();

        // Prune stale question drafts for already-resolved requests.
        if (_questionDrafts.Count > 0)
        {
            var activeIds = approvals.Select(a => a.RequestId).ToHashSet();
            foreach (var stale in _questionDrafts.Keys.Where(k => !activeIds.Contains(k)).ToList())
            {
                _questionDrafts.Remove(stale);
            }
        }

        if (_editingTextInput)
        {
            _refreshPendingAfterEdit = true;
            return;
        }

        if (_store.QueuedCount > 0)
        {
            QueuedBanner.Content = Loc.F("queued.banner", _store.QueuedCount);
            QueuedBanner.Visibility = Visibility.Visible;
        }
        else
        {
            QueuedBanner.Visibility = Visibility.Collapsed;
        }

        CardsPanel.Children.Clear();

        if (_activeTab is "all" or "pending")
        {
            foreach (var ap in approvals)
            {
                CardsPanel.Children.Add(ap.Category == "question"
                    ? BuildQuestionCard(ap)
                    : BuildApprovalCard(ap));
            }
            foreach (var ws in waitingSessions)
            {
                CardsPanel.Children.Add(BuildSessionCard(ws));
            }
        }

        if (_activeTab is "all" or "results")
        {
            foreach (var s in results)
            {
                CardsPanel.Children.Add(BuildSessionCard(s));
            }
        }

        if (_activeTab is "all" or "running")
        {
            foreach (var s in running)
            {
                CardsPanel.Children.Add(BuildSessionCard(s));
            }
        }

        if (CardsPanel.Children.Count == 0)
        {
            CardsPanel.Children.Add(BuildEmptyState());
        }

        if (SettingsView.Visibility == Visibility.Visible)
        {
            RefreshSettingsView();
        }
    }

    private void UpdateActiveTabStyles()
    {
        var activeStyle = (Style)Application.Current.Resources["SegmentedTabActiveStyle"];
        var normalStyle = (Style)Application.Current.Resources["SegmentedTabStyle"];
        TabAll.Style = _activeTab == "all" ? activeStyle : normalStyle;
        TabPending.Style = _activeTab == "pending" ? activeStyle : normalStyle;
        TabResults.Style = _activeTab == "results" ? activeStyle : normalStyle;
        TabRunning.Style = _activeTab == "running" ? activeStyle : normalStyle;
    }

    private UIElement BuildEmptyState()
    {
        var iconCircle = new Border
        {
            Width = 44,
            Height = 44,
            CornerRadius = new CornerRadius(22),
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new FontIcon
            {
                Glyph = _store.IsConnected ? "\uE73E" : "\uE946",
                FontSize = 18,
                Foreground = new SolidColorBrush(_store.IsConnected
                    ? Windows.UI.Color.FromArgb(255, 81, 213, 148)
                    : Windows.UI.Color.FromArgb(255, 255, 160, 67)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };

        if (ComponentRegistry.Agents.Count == 0)
        {
            var accentStyle = Application.Current.Resources.TryGetValue("AccentButtonStyle", out var accObj) ? accObj as Style : null;
            var ctaBtn = new Button
            {
                Style = accentStyle,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 6, 0, 0),
                Padding = new Thickness(16, 7, 16, 7),
                CornerRadius = new CornerRadius(6),
                Content = new TextBlock
                {
                    Text = Loc.T("onboarding.cta"),
                    FontSize = 12.5,
                    TextLineBounds = TextLineBounds.Tight
                }
            };
            ctaBtn.Click += (_, _) => ShowComponentsSubView(returnToMain: true, initialKind: "agent-adapter");

            return new StackPanel
            {
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(16, 56, 16, 16),
                Children =
                {
                    iconCircle,
                    new TextBlock
                    {
                        Text = Loc.T("onboarding.title"),
                        FontSize = 14.5,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        HorizontalAlignment = HorizontalAlignment.Center
                    },
                    new TextBlock
                    {
                        Text = Loc.T("onboarding.sub"),
                        FontSize = 12,
                        TextAlignment = TextAlignment.Center,
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
                    },
                    ctaBtn
                }
            };
        }

        var title = _store.IsConnected
            ? (_activeTab == "pending" ? Loc.T("empty.pending_title") : Loc.T("empty.ready_title"))
            : Loc.T("empty.connecting_title");
        var sub = _store.IsConnected
            ? Loc.T("empty.ready_sub")
            : Loc.T("empty.connecting_sub");

        return new StackPanel
        {
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(16, 68, 16, 16),
            Children =
            {
                iconCircle,
                new TextBlock
                {
                    Text = title,
                    FontSize = 14,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center
                },
                new TextBlock
                {
                    Text = sub,
                    FontSize = 12,
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
                }
            }
        };
    }

    private static Border WrapFluentCard(UIElement inner, Windows.UI.Color? accentBarColor, bool elevatedTint = false)
    {
        var grid = new Grid();
        if (accentBarColor is { } barColor)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var bar = new Border
            {
                Width = 3,
                CornerRadius = new CornerRadius(2),
                Background = new SolidColorBrush(barColor),
                Margin = new Thickness(0, 2, 10, 2)
            };
            grid.Children.Add(bar);
            Grid.SetColumn((FrameworkElement)inner, 1);
            grid.Children.Add(inner);
        }
        else
        {
            grid.Children.Add(inner);
        }

        return new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            BorderBrush = elevatedTint && accentBarColor is { } c
                ? new SolidColorBrush(Windows.UI.Color.FromArgb(90, c.R, c.G, c.B))
                : (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
            Padding = new Thickness(12, 11, 12, 11),
            Child = grid
        };
    }

    private readonly Dictionary<string, Microsoft.UI.Xaml.Media.Imaging.BitmapImage?> _quickLaunchIconCache =
        new(StringComparer.OrdinalIgnoreCase);

    public void QuickLaunchAgentFromExternal(string agentKey)
    {
        _ = LaunchOrFocusAgentAsync(agentKey, fromExternal: true);
    }

    private Microsoft.UI.Xaml.Media.Imaging.BitmapImage? TryLoadQuickLaunchIcon(string agentKey, bool isDark)
    {
        var customExe = _store.GetCustomLaunchPath(agentKey) ?? string.Empty;
        var cacheKey = $"{agentKey}|{(isDark ? "dark" : "light")}|{customExe}";
        if (_quickLaunchIconCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        Microsoft.UI.Xaml.Media.Imaging.BitmapImage? result = null;
        try
        {
            var bytes = Win32Shell.TryLoadHostAppIconBytes(agentKey, isDark, customExe);
            if (bytes is { Length: > 0 })
            {
                var ms = new MemoryStream(bytes);
                var bmp = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage
                {
                    DecodePixelWidth = 36,
                    DecodePixelHeight = 36
                };
                bmp.SetSource(ms.AsRandomAccessStream());
                result = bmp;
            }
        }
        catch
        {
            result = null;
        }

        _quickLaunchIconCache[cacheKey] = result;
        return result;
    }

    private void RenderQuickLaunchBar()
    {
        QuickLaunchPanel.Children.Clear();
        var agents = _store.AgentOrder;
        if (agents.Count == 0)
        {
            QuickLaunchBar.Visibility = Visibility.Collapsed;
            return;
        }
        QuickLaunchBar.Visibility = Visibility.Visible;
        var subtleStyle = Application.Current.Resources.TryGetValue("SubtleIconButtonStyle", out var stObj) ? stObj as Style : null;
        var isDark = ThemeHost.ActualTheme == ElementTheme.Dark;

        foreach (var (key, name) in agents)
        {
            var color = AgentBrandColor(key);
            var hasActiveSession = _store.Sessions.Any(s => string.Equals(s.Agent, key, StringComparison.OrdinalIgnoreCase));
            var iconBmp = TryLoadQuickLaunchIcon(key, isDark);

            var cell = new Grid { Width = 32, Height = 32 };
            if (iconBmp is not null)
            {
                cell.Children.Add(new Image
                {
                    Source = iconBmp,
                    Width = 18,
                    Height = 18,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            else
            {
                var initial = string.IsNullOrWhiteSpace(name) ? "?" : name.Trim()[..1].ToUpperInvariant();
                cell.Children.Add(new Border
                {
                    Width = 20,
                    Height = 20,
                    CornerRadius = new CornerRadius(6),
                    Background = new SolidColorBrush(Windows.UI.Color.FromArgb(42, color.R, color.G, color.B)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = initial,
                        FontSize = 11,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        Foreground = new SolidColorBrush(color),
                        TextLineBounds = TextLineBounds.Tight,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                });
            }

            cell.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = new SolidColorBrush(hasActiveSession
                    ? Windows.UI.Color.FromArgb(255, 81, 213, 148)
                    : Windows.UI.Color.FromArgb(120, color.R, color.G, color.B)),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 3, 3)
            });

            var btn = new Button
            {
                Style = subtleStyle,
                Width = 34,
                Height = 34,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(9),
                BorderThickness = new Thickness(1),
                BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                Content = cell
            };
            ToolTipService.SetToolTip(btn, Loc.F("launch.pill_tooltip", name));
            var capturedKey = key;
            btn.Click += async (_, _) => await LaunchOrFocusAgentAsync(capturedKey, fromExternal: false);
            QuickLaunchPanel.Children.Add(btn);
        }
    }

    private async Task LaunchOrFocusAgentAsync(string agentKey, bool fromExternal)
    {
        var customPath = _store.GetCustomLaunchPath(agentKey);
        var (ok, _, msg) = await Task.Run(() => Win32Shell.LaunchOrFocusAgent(agentKey, customPath));
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_store.FlyoutVisible || !ok)
            {
                ShowToast(msg);
            }
            if (ok && !fromExternal && _store.FlyoutVisible)
            {
                RefreshUi();
            }
        });
    }

    private static TextBlock BuildCenteredTabLabel(string text)
    {
        var tb = new TextBlock
        {
            Text = text,
            TextLineBounds = TextLineBounds.Tight,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        ToolTipService.SetToolTip(tb, text);
        return tb;
    }

    private static Border BuildStatusBadge(string text, Windows.UI.Color color)
    {
        return new Border
        {
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(7, 4, 7, 4),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(34, color.R, color.G, color.B)),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = text,
                FontSize = 10.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextLineBounds = TextLineBounds.Tight,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = new SolidColorBrush(color)
            }
        };
    }

    private static Windows.UI.Color AgentBrandColor(string agentKey)
        => ComponentRegistry.GetAgentBrandColor(agentKey);

    private static Button BuildJumpIconButton(string tooltip)
    {
        var btn = new Button
        {
            Style = (Style)Application.Current.Resources["SubtleIconButtonStyle"],
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Top,
            Content = new FontIcon
            {
                Glyph = "\uE8A7",
                FontSize = 12,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            }
        };
        ToolTipService.SetToolTip(btn, tooltip);
        return btn;
    }

    private UIElement BuildQuestionCard(ApprovalViewDto ap)
    {
        var accent = Windows.UI.Color.FromArgb(255, 246, 187, 82);
        var stack = new StackPanel { Spacing = 9 };

        // Header row
        var head = new Grid { ColumnSpacing = 6 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var project = _store.PrivacyMode ? Loc.T("card.private_session") : (ap.Display.ProjectLabel ?? ap.SessionId);
        var headerText = new StackPanel { Spacing = 2 };
        headerText.Children.Add(new TextBlock
        {
            Text = project,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontSize = 13.5,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        var shortSid = ap.SessionId.Length > 8 ? ap.SessionId[..8] : ap.SessionId;
        var metaRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        metaRow.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse
        {
            Width = 6,
            Height = 6,
            Fill = new SolidColorBrush(AgentBrandColor(ap.Agent)),
            VerticalAlignment = VerticalAlignment.Center
        });
        metaRow.Children.Add(new TextBlock
        {
            Text = $"{AgentDisplayName(ap.Agent)} · #{shortSid}",
            FontSize = 11,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });
        headerText.Children.Add(metaRow);
        head.Children.Add(headerText);

        var badge = BuildStatusBadge(Loc.T("badge.question"), accent);
        Grid.SetColumn(badge, 1);
        head.Children.Add(badge);

        var focusBtn = BuildJumpIconButton(Loc.F("tooltip.jump_question", AgentDisplayName(ap.Agent)));
        focusBtn.Click += async (_, _) => await DelegateQuestionToAppAsync(ap);
        Grid.SetColumn(focusBtn, 2);
        head.Children.Add(focusBtn);
        stack.Children.Add(head);

        if (_store.PrivacyMode)
        {
            stack.Children.Add(new TextBlock
            {
                Text = Loc.T("card.privacy_question_hint"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });
            return WrapFluentCard(stack, accent);
        }

        if (!_questionDrafts.TryGetValue(ap.RequestId, out var draft))
        {
            draft = new QuestionDraft();
            _questionDrafts[ap.RequestId] = draft;
        }

        var questions = ap.Display.Questions.Count > 0
            ? ap.Display.Questions
            : [new QuestionItemDto { Question = ap.Display.Summary, Options = [], IsMultiSelect = false }];

        for (var qi = 0; qi < questions.Count; qi++)
        {
            var qIdx = qi;
            var q = questions[qi];
            if (!draft.SelectedOptions.TryGetValue(qIdx, out var selectedSet))
            {
                selectedSet = new HashSet<string>();
                draft.SelectedOptions[qIdx] = selectedSet;
            }

            var qPanel = new StackPanel
            {
                Spacing = 6,
                Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"],
                BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 9, 10, 9)
            };

            var qPrefix = questions.Count > 1 ? $"Q{qIdx + 1}. " : "";
            var modeTag = q.IsMultiSelect ? Loc.T("card.multi_select_tag") : "";
            qPanel.Children.Add(new TextBlock
            {
                Text = $"{qPrefix}{q.Question}{modeTag}",
                FontSize = 12.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });

            if (q.Options.Count > 0)
            {
                var optStack = new StackPanel { Spacing = 3 };
                foreach (var opt in q.Options)
                {
                    var optVal = opt;
                    if (q.IsMultiSelect)
                    {
                        var cb = new CheckBox
                        {
                            Content = new TextBlock { Text = optVal, TextWrapping = TextWrapping.Wrap, FontSize = 12 },
                            IsChecked = selectedSet.Contains(optVal),
                            MinHeight = 28
                        };
                        cb.Checked += (_, _) => selectedSet.Add(optVal);
                        cb.Unchecked += (_, _) => selectedSet.Remove(optVal);
                        optStack.Children.Add(cb);
                    }
                    else
                    {
                        var rb = new RadioButton
                        {
                            GroupName = $"{ap.RequestId}_q{qIdx}",
                            Content = new TextBlock { Text = optVal, TextWrapping = TextWrapping.Wrap, FontSize = 12 },
                            IsChecked = selectedSet.Contains(optVal),
                            MinHeight = 28
                        };
                        rb.Checked += (_, _) =>
                        {
                            selectedSet.Clear();
                            selectedSet.Add(optVal);
                        };
                        optStack.Children.Add(rb);
                    }
                }
                qPanel.Children.Add(optStack);
            }

            var customBox = new TextBox
            {
                PlaceholderText = q.Options.Count > 0 ? Loc.T("card.placeholder_with_options") : Loc.T("card.placeholder_free_text"),
                FontSize = 12,
                CornerRadius = new CornerRadius(6),
                Text = draft.CustomTexts.TryGetValue(qIdx, out var existingText) ? existingText : string.Empty
            };
            customBox.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) =>
            {
                EnterTextInputMode();
                customBox.Focus(FocusState.Programmatic);
            }), handledEventsToo: true);
            customBox.GotFocus += (_, _) => EnterTextInputMode();
            customBox.LostFocus += (_, _) =>
            {
                // Defer exit to the next UI tick so clicking "提交回复" or another TextBox completes cleanly
                // without tearing down the button or stealing focus mid-click.
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_store.FlyoutVisible) return;
                    var focused = Content?.XamlRoot is not null
                        ? FocusManager.GetFocusedElement(Content.XamlRoot)
                        : null;
                    if (focused is TextBox) return;
                    ExitTextInputMode(restoreTaskbarHold: true);
                });
            };
            customBox.TextChanged += (_, _) => draft.CustomTexts[qIdx] = customBox.Text;
            customBox.KeyDown += async (_, e) =>
            {
                if (e.Key == VirtualKey.Enter)
                {
                    e.Handled = true;
                    await SubmitQuestionReplyAsync(ap, questions, draft);
                }
                else if (e.Key == VirtualKey.Escape)
                {
                    e.Handled = true;
                    ExitTextInputMode(restoreTaskbarHold: true);
                }
            };
            qPanel.Children.Add(customBox);

            stack.Children.Add(qPanel);
        }

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8
        };

        var inAppBtn = new Button
        {
            Content = Loc.T("card.delegate_in_app"),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(11, 5, 11, 5),
            FontSize = 12
        };
        inAppBtn.Click += async (_, _) => await DelegateQuestionToAppAsync(ap);
        actions.Children.Add(inAppBtn);

        var submitBtn = new Button
        {
            Content = Loc.T("card.submit_reply"),
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 5, 14, 5),
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        };
        submitBtn.Click += async (_, _) => await SubmitQuestionReplyAsync(ap, questions, draft);
        actions.Children.Add(submitBtn);

        stack.Children.Add(actions);
        stack.Children.Add(BuildSessionAutoApproveRow(ap.Agent, ap.SessionId));
        return WrapFluentCard(stack, accent);
    }

    private async Task DelegateQuestionToAppAsync(ApprovalViewDto ap)
    {
        ExitTextInputMode(restoreTaskbarHold: false);
        _questionDrafts.Remove(ap.RequestId);
        await SubmitDecisionAsync(ap, "delegate");
        var (focused, msg) = Win32Shell.FocusAgentWindow(ap.Agent, _store.PrivacyMode ? null : ap.Display.ProjectLabel, ap.SessionId);
        if (focused)
        {
            _prevForegroundHwnd = 0;
            HideFlyout();
        }
        else
        {
            ShowToast(msg);
        }
    }

    private async Task SubmitQuestionReplyAsync(
        ApprovalViewDto ap,
        List<QuestionItemDto> questions,
        QuestionDraft draft)
    {
        var lines = new List<string>();
        var answeredAny = false;
        for (var i = 0; i < questions.Count; i++)
        {
            var picks = draft.SelectedOptions.TryGetValue(i, out var set) ? set.ToList() : [];
            var custom = draft.CustomTexts.TryGetValue(i, out var t) ? t.Trim() : string.Empty;
            var parts = new List<string>();
            if (picks.Count > 0) parts.Add(string.Join("；", picks));
            if (!string.IsNullOrEmpty(custom)) parts.Add(custom);
            if (parts.Count > 0)
            {
                answeredAny = true;
                lines.Add($"Q{i + 1}: {questions[i].Question}");
                lines.Add($"A{i + 1}: {string.Join(" | ", parts)}");
            }
        }

        if (!answeredAny)
        {
            ShowToast(Loc.T("toast.select_or_type"));
            return;
        }

        ExitTextInputMode(restoreTaskbarHold: true);
        _questionDrafts.Remove(ap.RequestId);

        string reply;
        if (ap.Agent == "deepseek_harness")
        {
            var dshAnswers = new List<object>();
            for (var i = 0; i < questions.Count; i++)
            {
                var picks = draft.SelectedOptions.TryGetValue(i, out var set) ? set.ToList() : [];
                var custom = draft.CustomTexts.TryGetValue(i, out var t) ? t.Trim() : string.Empty;
                dshAnswers.Add(new { index = i, selected = picks, custom });
            }
            reply = System.Text.Json.JsonSerializer.Serialize(new { dsh_answers = dshAnswers });
        }
        else
        {
            reply = "用户已在 Traygent 中直接完成选择与回复（请直接采纳以下答复继续执行，不要再次调用 ask_question 重复提问）：\n"
                + string.Join("\n", lines);
        }
        await SubmitDecisionAsync(ap, "deny_once", customReason: reply);
    }

    private UIElement BuildApprovalCard(ApprovalViewDto ap)
    {
        var isHigh = ap.Risk.RequiresReview;
        var accent = isHigh
            ? Windows.UI.Color.FromArgb(255, 232, 90, 99)
            : Windows.UI.Color.FromArgb(255, 246, 187, 82);

        var stack = new StackPanel { Spacing = 8 };

        // Header row: Agent + Project + Status Badge + Focus Window Button
        var head = new Grid { ColumnSpacing = 6 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var project = _store.PrivacyMode ? Loc.T("card.private_session") : (ap.Display.ProjectLabel ?? ap.SessionId);
        var headerText = new StackPanel { Spacing = 2 };
        headerText.Children.Add(new TextBlock
        {
            Text = project,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontSize = 13.5,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        var shortSid = ap.SessionId.Length > 8 ? ap.SessionId[..8] : ap.SessionId;
        var metaRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        metaRow.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse
        {
            Width = 6,
            Height = 6,
            Fill = new SolidColorBrush(AgentBrandColor(ap.Agent)),
            VerticalAlignment = VerticalAlignment.Center
        });
        metaRow.Children.Add(new TextBlock
        {
            Text = $"{AgentDisplayName(ap.Agent)} · #{shortSid}",
            FontSize = 11,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });
        headerText.Children.Add(metaRow);
        head.Children.Add(headerText);

        var badge = BuildStatusBadge(isHigh ? Loc.T("badge.high_risk") : Loc.T("badge.pending"), accent);
        Grid.SetColumn(badge, 1);
        head.Children.Add(badge);

        var focusBtn = BuildJumpIconButton(Loc.F("tooltip.jump_agent", AgentDisplayName(ap.Agent)));
        focusBtn.Click += (_, _) =>
        {
            var (focused, msg) = Win32Shell.FocusAgentWindow(ap.Agent, _store.PrivacyMode ? null : ap.Display.ProjectLabel, ap.SessionId);
            if (focused)
            {
                _prevForegroundHwnd = 0;
                HideFlyout();
            }
            else
            {
                ShowToast(msg);
            }
        };
        Grid.SetColumn(focusBtn, 2);
        head.Children.Add(focusBtn);
        stack.Children.Add(head);

        if (_store.PrivacyMode)
        {
            stack.Children.Add(new TextBlock
            {
                Text = Loc.T("card.privacy_approval_hint"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });
        }
        else
        {
            stack.Children.Add(new TextBlock
            {
                Text = Loc.TranslateBackendText(ap.Display.Title),
                FontSize = 12.5,
                FontWeight = Microsoft.UI.Text.FontWeights.Medium,
                TextWrapping = TextWrapping.Wrap
            });

            var cmdBox = new Grid
            {
                Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"],
                BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(9, 7, 5, 7),
                ColumnSpacing = 6
            };
            cmdBox.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            cmdBox.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            cmdBox.Children.Add(new TextBlock
            {
                Text = ap.Display.Summary,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 3,
                VerticalAlignment = VerticalAlignment.Center
            });
            var copyIcon = new FontIcon
            {
                Glyph = "\uE8C8",
                FontSize = 12,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            };
            var copyBtn = new Button
            {
                Style = (Style)Application.Current.Resources["SubtleIconButtonStyle"],
                Width = 26,
                Height = 26,
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Top,
                Content = copyIcon
            };
            ToolTipService.SetToolTip(copyBtn, Loc.T("tooltip.copy_cmd"));
            copyBtn.Click += (_, _) =>
            {
                var pkg = new DataPackage();
                pkg.SetText(ap.Display.Summary);
                Clipboard.SetContent(pkg);
                copyIcon.Glyph = "\uE73E";
                ShowToast(Loc.T("toast.copied"));
            };
            Grid.SetColumn(copyBtn, 1);
            cmdBox.Children.Add(copyBtn);
            stack.Children.Add(cmdBox);

            // Action buttons row
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Spacing = 8
            };

            var denyBtn = new Button
            {
                Content = Loc.T("card.deny"),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 5, 12, 5),
                FontSize = 12
            };
            denyBtn.Click += async (_, _) => await SubmitDecisionAsync(ap, "deny_once");
            actions.Children.Add(denyBtn);

            if (isHigh)
            {
                // High-risk cards NEVER offer direct approve on the main list; force Hub two-phase review.
                var reviewBtn = new Button
                {
                    Content = Loc.T("card.review_action"),
                    Style = (Style)Application.Current.Resources["DangerSoftButtonStyle"],
                    FontSize = 12
                };
                reviewBtn.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(Windows.UI.Color.FromArgb(72, 235, 107, 116));
                reviewBtn.Resources["ButtonBackgroundPressed"] = new SolidColorBrush(Windows.UI.Color.FromArgb(105, 209, 59, 69));
                reviewBtn.Resources["ButtonForegroundPointerOver"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 130, 138));
                reviewBtn.Resources["ButtonForegroundPressed"] = new SolidColorBrush(Colors.White);
                reviewBtn.Resources["ButtonBorderBrushPointerOver"] = new SolidColorBrush(Windows.UI.Color.FromArgb(155, 240, 120, 128));
                reviewBtn.Resources["ButtonBorderBrushPressed"] = new SolidColorBrush(Windows.UI.Color.FromArgb(190, 224, 75, 85));
                reviewBtn.Click += async (_, _) => await BeginHighRiskReviewAsync(ap);
                actions.Children.Add(reviewBtn);
            }
            else if (ap.AllowedActions.Contains("approve_once"))
            {
                var allowText = ap.Display.ApproveMayRepromptNatively ? Loc.T("card.allow_continue") : Loc.T("card.allow_once");
                var allowBtn = new Button
                {
                    Content = allowText,
                    Style = (Style)Application.Current.Resources["AccentButtonStyle"],
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(14, 5, 14, 5),
                    FontSize = 12,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                };
                allowBtn.Click += async (_, _) => await SubmitDecisionAsync(ap, "approve_once");
                actions.Children.Add(allowBtn);
            }

            stack.Children.Add(actions);
        }

        stack.Children.Add(BuildSessionAutoApproveRow(ap.Agent, ap.SessionId));
        return WrapFluentCard(stack, accent, elevatedTint: isHigh);
    }

    private UIElement BuildSessionCard(SessionViewDto s)
    {
        var isWaiting = s.State == "waiting";
        var isErr = s.State == "error" || s.UnreadErrors > 0;
        var isDone = !isWaiting && (s.UnreadCompleted > 0 || s.State == "idle");
        var statusColor = isWaiting
            ? Windows.UI.Color.FromArgb(255, 246, 187, 82)
            : isErr
                ? Windows.UI.Color.FromArgb(255, 232, 90, 99)
                : isDone
                    ? Windows.UI.Color.FromArgb(255, 81, 213, 148)
                    : Windows.UI.Color.FromArgb(255, 96, 180, 255);
        var statusLabel = isWaiting
            ? Loc.T("badge.waiting")
            : isErr
                ? Loc.T("badge.error")
                : isDone
                    ? Loc.T("badge.done")
                    : Loc.T("badge.running");

        var grid = new Grid { ColumnSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Spacing = 3 };
        var project = _store.PrivacyMode ? Loc.T("card.private_session") : (s.ProjectLabel ?? s.SessionId);
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (s.UnreadCompleted > 0 || s.UnreadErrors > 0)
        {
            titleRow.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = new SolidColorBrush(statusColor),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        titleRow.Children.Add(new TextBlock
        {
            Text = project,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        left.Children.Add(titleRow);

        var shortSid = s.SessionId.Length > 8 ? s.SessionId[..8] : s.SessionId;
        var summaryText = string.IsNullOrWhiteSpace(s.LastActivitySummary)
            ? statusLabel
            : Loc.TranslateBackendText(s.LastActivitySummary);
        var metaRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        metaRow.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse
        {
            Width = 6,
            Height = 6,
            Fill = new SolidColorBrush(AgentBrandColor(s.Agent)),
            VerticalAlignment = VerticalAlignment.Center
        });
        metaRow.Children.Add(new TextBlock
        {
            Text = $"{AgentDisplayName(s.Agent)} · #{shortSid} · {summaryText}",
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });
        left.Children.Add(metaRow);
        grid.Children.Add(left);

        var badge = BuildStatusBadge(statusLabel, statusColor);
        Grid.SetColumn(badge, 1);
        grid.Children.Add(badge);

        var focusBtn = BuildJumpIconButton(Loc.F("tooltip.switch_agent", AgentDisplayName(s.Agent)));
        focusBtn.Click += (_, _) =>
        {
            var (focused, msg) = Win32Shell.FocusAgentWindow(s.Agent, _store.PrivacyMode ? null : s.ProjectLabel, s.SessionId);
            if (focused)
            {
                _prevForegroundHwnd = 0;
                HideFlyout();
            }
            else
            {
                ToastBanner.Text = msg;
            }
        };
        Grid.SetColumn(focusBtn, 2);
        grid.Children.Add(focusBtn);

        var cardBody = new StackPanel { Spacing = 7 };
        cardBody.Children.Add(grid);
        var quotaRow = BuildQuotaRow(s.Quota);
        if (quotaRow is not null)
        {
            cardBody.Children.Add(quotaRow);
        }
        cardBody.Children.Add(BuildSessionAutoApproveRow(s.Agent, s.SessionId));

        return WrapFluentCard(cardBody, (isErr || isWaiting) ? statusColor : null);
    }

    private static string FormatCompactTokens(ulong tokens)
    {
        if (tokens >= 1_000_000) return $"{tokens / 1_000_000.0:0.#}M";
        if (tokens >= 1_000) return $"{tokens / 1_000.0:0.#}k";
        return tokens.ToString();
    }

    private static string FormatCurrencyAmount(string? currency, string amount)
    {
        var cur = (currency ?? "").Trim().ToUpperInvariant();
        return cur switch
        {
            "CNY" or "RMB" => $"¥{amount}",
            "USD" => $"${amount}",
            "EUR" => $"€{amount}",
            "" => amount,
            _ => $"{cur} {amount}"
        };
    }

    private static UIElement? BuildQuotaRow(QuotaSnapshotDto? q)
    {
        if (q is null) return null;

        var parts = new List<string>();
        var tooltipLines = new List<string>();
        int? lowestPct = null;

        // 1. Per-turn consumption (cost and/or tokens)
        var hasTurnCost = !string.IsNullOrWhiteSpace(q.TurnCost);
        var hasTurnTokens = q.TurnTotalTokens is > 0;
        if (hasTurnCost && hasTurnTokens)
        {
            parts.Add(Loc.F("quota.turn_cost_tokens",
                FormatCurrencyAmount(q.Currency, q.TurnCost!),
                FormatCompactTokens(q.TurnTotalTokens!.Value)));
        }
        else if (hasTurnCost)
        {
            parts.Add(Loc.F("quota.turn_cost", FormatCurrencyAmount(q.Currency, q.TurnCost!)));
        }
        else if (hasTurnTokens)
        {
            parts.Add(Loc.F("quota.turn_tokens", FormatCompactTokens(q.TurnTotalTokens!.Value)));
        }

        if (q.TurnInputTokens.HasValue || q.TurnOutputTokens.HasValue)
        {
            tooltipLines.Add(Loc.F("quota.turn_io_detail",
                FormatCompactTokens(q.TurnInputTokens ?? 0),
                FormatCompactTokens(q.TurnOutputTokens ?? 0)));
        }

        // 2. Remaining quota (subscription 5h/weekly or API balance)
        if (string.Equals(q.Kind, "subscription", StringComparison.OrdinalIgnoreCase))
        {
            if (q.FiveHourRemainingPct.HasValue)
            {
                var p = Math.Clamp(q.FiveHourRemainingPct.Value, 0, 100);
                lowestPct = lowestPct.HasValue ? Math.Min(lowestPct.Value, p) : p;
                parts.Add(Loc.F("quota.five_hour", p));
                if (q.FiveHourResetsAt is > 0)
                {
                    var local = DateTimeOffset.FromUnixTimeSeconds((long)q.FiveHourResetsAt.Value).ToLocalTime();
                    tooltipLines.Add(Loc.F("quota.five_hour_reset", local.ToString("MM-dd HH:mm")));
                }
            }
            if (q.WeeklyRemainingPct.HasValue)
            {
                var p = Math.Clamp(q.WeeklyRemainingPct.Value, 0, 100);
                lowestPct = lowestPct.HasValue ? Math.Min(lowestPct.Value, p) : p;
                parts.Add(Loc.F("quota.weekly", p));
                if (q.WeeklyResetsAt is > 0)
                {
                    var local = DateTimeOffset.FromUnixTimeSeconds((long)q.WeeklyResetsAt.Value).ToLocalTime();
                    tooltipLines.Add(Loc.F("quota.weekly_reset", local.ToString("MM-dd HH:mm")));
                }
            }
        }
        else if (string.Equals(q.Kind, "api_balance", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(q.Balance))
        {
            parts.Add(Loc.F("quota.balance", FormatCurrencyAmount(q.Currency, q.Balance!)));
        }

        if (parts.Count == 0) return null;

        var accent = lowestPct switch
        {
            < 10 => Windows.UI.Color.FromArgb(255, 232, 90, 99),
            < 30 => Windows.UI.Color.FromArgb(255, 246, 187, 82),
            _ => Windows.UI.Color.FromArgb(255, 81, 213, 148)
        };

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(new FontIcon
        {
            Glyph = "\uE9D9",
            FontSize = 11,
            Foreground = new SolidColorBrush(accent),
            VerticalAlignment = VerticalAlignment.Center
        });
        row.Children.Add(new TextBlock
        {
            Text = string.Join(" · ", parts),
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextLineBounds = TextLineBounds.Tight,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });

        var box = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 4, 8, 4),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(18, accent.R, accent.G, accent.B)),
            BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(55, accent.R, accent.G, accent.B)),
            BorderThickness = new Thickness(1),
            Child = row
        };
        if (tooltipLines.Count > 0)
        {
            ToolTipService.SetToolTip(box, string.Join("\n", tooltipLines));
        }
        return box;
    }

    private UIElement BuildSessionAutoApproveRow(string agent, string sessionId)
    {
        var key = DockStore.BuildSessionAutoApproveKey(agent, sessionId);
        var enabled = _store.IsSessionAutoApproveEnabled(agent, sessionId);
        var armed = !enabled && string.Equals(_armedAutoApproveSessionKey, key, StringComparison.OrdinalIgnoreCase);

        if (enabled)
        {
            var activeBar = new Grid
            {
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(24, 246, 187, 82)),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(95, 246, 187, 82)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 4, 6, 4),
                ColumnSpacing = 8
            };
            activeBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            activeBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var labelRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            labelRow.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 246, 187, 82)),
                VerticalAlignment = VerticalAlignment.Center
            });
            labelRow.Children.Add(new TextBlock
            {
                Text = Loc.T("card.auto_approve_active"),
                FontSize = 11,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            });
            activeBar.Children.Add(labelRow);

            var disableBtn = new Button
            {
                Content = Loc.T("card.auto_approve_disable"),
                Style = (Style)Application.Current.Resources["SubtleIconButtonStyle"],
                Padding = new Thickness(8, 2, 8, 2),
                FontSize = 11,
                MinHeight = 0
            };
            disableBtn.Click += (_, _) =>
            {
                _armedAutoApproveSessionKey = null;
                _autoApproveArmVersion++;
                _store.SetSessionAutoApprove(agent, sessionId, false);
                ShowToast(Loc.T("toast.auto_approve_disabled"));
            };
            Grid.SetColumn(disableBtn, 1);
            activeBar.Children.Add(disableBtn);
            return activeBar;
        }

        if (armed)
        {
            var confirmBox = new StackPanel
            {
                Spacing = 6,
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(26, 232, 90, 99)),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(115, 232, 90, 99)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 6, 8, 6)
            };
            confirmBox.Children.Add(new TextBlock
            {
                Text = Loc.T("card.auto_approve_confirm_prompt"),
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"]
            });

            var btnRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Spacing = 6
            };
            var cancelBtn = new Button
            {
                Content = Loc.T("common.cancel"),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(9, 3, 9, 3),
                FontSize = 11
            };
            cancelBtn.Click += (_, _) =>
            {
                _armedAutoApproveSessionKey = null;
                _autoApproveArmVersion++;
                RefreshUi();
            };
            btnRow.Children.Add(cancelBtn);

            var confirmBtn = new Button
            {
                Content = Loc.T("card.auto_approve_confirm_btn"),
                Style = (Style)Application.Current.Resources["DangerSoftButtonStyle"],
                Padding = new Thickness(10, 3, 10, 3),
                FontSize = 11
            };
            confirmBtn.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(Windows.UI.Color.FromArgb(72, 235, 107, 116));
            confirmBtn.Resources["ButtonBackgroundPressed"] = new SolidColorBrush(Windows.UI.Color.FromArgb(105, 209, 59, 69));
            confirmBtn.Resources["ButtonForegroundPointerOver"] = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 130, 138));
            confirmBtn.Resources["ButtonForegroundPressed"] = new SolidColorBrush(Colors.White);
            confirmBtn.Resources["ButtonBorderBrushPointerOver"] = new SolidColorBrush(Windows.UI.Color.FromArgb(155, 240, 120, 128));
            confirmBtn.Resources["ButtonBorderBrushPressed"] = new SolidColorBrush(Windows.UI.Color.FromArgb(190, 224, 75, 85));
            confirmBtn.Click += (_, _) =>
            {
                _armedAutoApproveSessionKey = null;
                _autoApproveArmVersion++;
                var immediate = _store.SetSessionAutoApprove(agent, sessionId, true);
                foreach (var ap in immediate)
                {
                    _ = AutoApproveApprovalAsync(ap);
                }
                ShowToast(Loc.T("toast.auto_approve_enabled"));
            };
            btnRow.Children.Add(confirmBtn);
            confirmBox.Children.Add(btnRow);
            return confirmBox;
        }

        var row = new Grid
        {
            BorderBrush = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(0, 5, 0, 0)
        };
        var armBtn = new Button
        {
            Style = (Style)Application.Current.Resources["SubtleIconButtonStyle"],
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(6, 3, 8, 3),
            CornerRadius = new CornerRadius(5),
            MinHeight = 0
        };
        var armContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        armContent.Children.Add(new FontIcon
        {
            Glyph = "\uE945",
            FontSize = 11,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            VerticalAlignment = VerticalAlignment.Center
        });
        armContent.Children.Add(new TextBlock
        {
            Text = Loc.T("card.auto_approve_label"),
            FontSize = 11,
            TextLineBounds = TextLineBounds.Tight,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            VerticalAlignment = VerticalAlignment.Center
        });
        armBtn.Content = armContent;
        armBtn.Click += (_, _) =>
        {
            _armedAutoApproveSessionKey = key;
            var ver = ++_autoApproveArmVersion;
            RefreshUi();
            _ = Task.Delay(8000).ContinueWith(_ =>
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_autoApproveArmVersion == ver && _armedAutoApproveSessionKey is not null)
                    {
                        _armedAutoApproveSessionKey = null;
                        RefreshUi();
                    }
                });
            });
        };
        row.Children.Add(armBtn);
        return row;
    }

    private async Task BeginHighRiskReviewAsync(ApprovalViewDto ap)
    {
        var live = _store.TryGetApproval(ap.RequestId) ?? ap;
        if (_store.HubEpoch == "demo-epoch")
        {
            _reviewTarget = live;
            _reviewChallenge = new ReviewChallengeDto
            {
                HubEpoch = "demo-epoch",
                RequestId = live.RequestId,
                Revision = live.Revision + 1,
                ReviewNonce = "demo-nonce",
                RiskCodes = live.Risk.Codes,
                ExpiresInMs = 45_000
            };
            ShowReviewSubView(live, _reviewChallenge);
            return;
        }

        var (challenge, err) = await _pipe.BeginReviewAsync(_store.HubEpoch, live.RequestId, live.Revision);
        if (challenge is null && string.Equals(err?.Code, "revision_mismatch", StringComparison.OrdinalIgnoreCase))
        {
            var refreshed = _store.TryGetApproval(live.RequestId);
            if (refreshed is not null && refreshed.Revision != live.Revision)
            {
                live = refreshed;
                (challenge, err) = await _pipe.BeginReviewAsync(_store.HubEpoch, live.RequestId, live.Revision);
            }
        }
        if (challenge is null)
        {
            LogDecideError("review_begin", live, err);
            if (IsTerminalError(err?.Code))
            {
                _store.RemoveStaleApproval(live.RequestId);
            }
            ShowToast(Loc.F("toast.review_failed", FormatErrorTag(err)));
            return;
        }
        _reviewTarget = live;
        _reviewChallenge = challenge;
        ShowReviewSubView(live, challenge);
    }

    private void ShowReviewSubView(ApprovalViewDto ap, ReviewChallengeDto challenge)
    {
        ReviewTitle.Text = Loc.TranslateBackendText(ap.Display.Title);
        ReviewMeta.Text = $"{AgentDisplayName(ap.Agent)} · {ap.Display.ProjectLabel ?? ap.SessionId}";
        ReviewCommand.Text = ap.Display.Summary;
        ReviewRiskChips.Children.Clear();
        var riskRed = Windows.UI.Color.FromArgb(255, 232, 90, 99);
        foreach (var code in challenge.RiskCodes)
        {
            ReviewRiskChips.Children.Add(BuildStatusBadge(FormatRiskCode(code), riskRed));
        }
        ReviewRisks.Text = string.Join("、", challenge.RiskCodes);

        if (ap.Display.TargetPaths.Count > 0)
        {
            ReviewPaths.Text = string.Join("\n", ap.Display.TargetPaths);
            ReviewPathsHeader.Visibility = Visibility.Visible;
            ReviewPathsBox.Visibility = Visibility.Visible;
        }
        else
        {
            ReviewPathsHeader.Visibility = Visibility.Collapsed;
            ReviewPathsBox.Visibility = Visibility.Collapsed;
        }

        var skipAck = _store.SkipHighRiskAck;
        ReviewAckCheck.Visibility = skipAck ? Visibility.Collapsed : Visibility.Visible;
        ReviewAckCheck.IsChecked = skipAck;
        ConfirmHighRiskBtn.IsEnabled = skipAck;

        MainView.Visibility = Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Collapsed;
        SettingsView.Visibility = Visibility.Collapsed;
        AlertSettingsView.Visibility = Visibility.Collapsed;
        ComponentsView.Visibility = Visibility.Collapsed;
        AppearanceView.Visibility = Visibility.Collapsed;
        ColorPickerView.Visibility = Visibility.Collapsed;
        NoticeView.Visibility = Visibility.Collapsed;
        ReviewView.Visibility = Visibility.Visible;
    }

    private async Task SubmitDecisionAsync(
        ApprovalViewDto ap,
        string action,
        string? reviewNonce = null,
        ulong? overrideRevision = null,
        List<string>? acknowledgedRisks = null,
        string? customReason = null)
    {
        var live = _store.TryGetApproval(ap.RequestId) ?? ap;
        if (!_submittingRequestIds.Add(live.RequestId))
        {
            return;
        }

        try
        {
            if (_store.HubEpoch == "demo-epoch")
            {
                _store.ApplyApprovalResolved(new ApprovalResolvedDto
                {
                    HubEpoch = "demo-epoch",
                    RequestId = live.RequestId,
                    Revision = live.Revision + 1,
                    State = action == "deny_once" ? "denied" : (action == "delegate" ? "delegated" : "approved"),
                    Delivery = "sent_to_hook",
                    ReasonCode = "DEMO"
                });
                ShowToast(!string.IsNullOrEmpty(customReason)
                    ? Loc.T("toast.demo_reply_sent")
                    : (action == "deny_once" ? Loc.T("toast.demo_denied") : Loc.T("toast.demo_approved")));
                ShowMainSubView();
                return;
            }

            var revToSend = overrideRevision ?? live.Revision;
            var (resolved, err) = await _pipe.DecideAsync(
                _store.HubEpoch,
                live.RequestId,
                revToSend,
                live.PolicyRevision,
                action,
                reviewNonce,
                acknowledgedRisks,
                customReason);

            // Auto-recover once if high-risk review challenge expired while reading or revision advanced.
            if (resolved is null && err is not null)
            {
                var isRetryableReview = !string.IsNullOrEmpty(reviewNonce)
                    && (string.Equals(err.Code, "review_token_invalid", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(err.Code, "revision_mismatch", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(err.Code, "review_required", StringComparison.OrdinalIgnoreCase));
                if (isRetryableReview)
                {
                    var latest = _store.TryGetApproval(live.RequestId) ?? live;
                    var (freshChallenge, chErr) = await _pipe.BeginReviewAsync(_store.HubEpoch, latest.RequestId, latest.Revision);
                    if (freshChallenge is not null)
                    {
                        _reviewChallenge = freshChallenge;
                        (resolved, err) = await _pipe.DecideAsync(
                            _store.HubEpoch,
                            latest.RequestId,
                            freshChallenge.Revision,
                            latest.PolicyRevision,
                            action,
                            freshChallenge.ReviewNonce,
                            freshChallenge.RiskCodes,
                            customReason);
                    }
                    else if (chErr is not null)
                    {
                        err = chErr;
                    }
                }
                else if (string.Equals(err.Code, "revision_mismatch", StringComparison.OrdinalIgnoreCase))
                {
                    var latest = _store.TryGetApproval(live.RequestId);
                    if (latest is not null && latest.Revision != revToSend)
                    {
                        (resolved, err) = await _pipe.DecideAsync(
                            _store.HubEpoch,
                            latest.RequestId,
                            latest.Revision,
                            latest.PolicyRevision,
                            action,
                            reviewNonce,
                            acknowledgedRisks,
                            customReason);
                    }
                }
            }

            if (resolved is not null)
            {
                _store.ApplyApprovalResolved(resolved);
                ShowToast(!string.IsNullOrEmpty(customReason)
                    ? Loc.T("toast.reply_sent")
                    : resolved.State switch
                    {
                        "approved" => Loc.T("toast.approved"),
                        "delegated" => Loc.T("toast.delegated"),
                        _ => Loc.T("toast.denied")
                    });
                ShowMainSubView();
            }
            else
            {
                LogDecideError($"decide:{action}", live, err);
                if (IsTerminalError(err?.Code))
                {
                    _store.RemoveStaleApproval(live.RequestId);
                    ShowMainSubView();
                }
                ShowToast(Loc.F("toast.submit_failed", FormatErrorTag(err)));
            }
        }
        finally
        {
            _submittingRequestIds.Remove(live.RequestId);
        }
    }

    private static bool IsTerminalError(string? code)
        => string.Equals(code, "request_expired", StringComparison.OrdinalIgnoreCase)
           || string.Equals(code, "already_resolved", StringComparison.OrdinalIgnoreCase)
           || string.Equals(code, "request_not_found", StringComparison.OrdinalIgnoreCase);

    private static string FormatErrorTag(ErrorDto? err)
    {
        if (err is null || string.IsNullOrWhiteSpace(err.Code)) return "ERROR";
        return string.IsNullOrWhiteSpace(err.DetailCode) ? err.Code : $"{err.Code} ({err.DetailCode})";
    }

    private static void LogDecideError(string op, ApprovalViewDto ap, ErrorDto? err)
    {
        try
        {
            var dir = ComponentRegistry.ResolveDataRoot();
            Directory.CreateDirectory(dir);
            File.AppendAllText(
                Path.Combine(dir, "ui-error.log"),
                $"[{DateTime.Now:O}] {op} agent={ap.Agent} req={ap.RequestId} rev={ap.Revision} err={FormatErrorTag(err)}\n");
        }
        catch { }
    }

    private async void ConfirmHighRisk_Click(object sender, RoutedEventArgs e)
    {
        if (_reviewTarget is null || _reviewChallenge is null || (!_store.SkipHighRiskAck && ReviewAckCheck.IsChecked != true))
            return;
        await SubmitDecisionAsync(
            _reviewTarget,
            "approve_once",
            _reviewChallenge.ReviewNonce,
            _reviewChallenge.Revision,
            _reviewChallenge.RiskCodes);
    }

    private void ReviewAckCheck_Changed(object sender, RoutedEventArgs e)
    {
        ConfirmHighRiskBtn.IsEnabled = _store.SkipHighRiskAck || ReviewAckCheck.IsChecked == true;
    }

    private async void OpenHistory_Click(object sender, RoutedEventArgs e)
    {
        DisarmClearHistory();
        MainView.Visibility = Visibility.Collapsed;
        ReviewView.Visibility = Visibility.Collapsed;
        SettingsView.Visibility = Visibility.Collapsed;
        AlertSettingsView.Visibility = Visibility.Collapsed;
        ComponentsView.Visibility = Visibility.Collapsed;
        AppearanceView.Visibility = Visibility.Collapsed;
        ColorPickerView.Visibility = Visibility.Collapsed;
        NoticeView.Visibility = Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Visible;
        HistoryScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
        await LoadHistoryListAsync();
    }

    private async Task LoadHistoryListAsync()
    {
        HistoryPanel.Children.Clear();

        var records = await _pipe.QueryHistoryAsync(80);
        if (records.Count == 0)
        {
            HistoryPanel.Children.Add(new TextBlock
            {
                Text = Loc.T("history.empty"),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 48, 0, 0),
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });
            return;
        }

        foreach (var r in records)
        {
            var dt = DateTimeOffset.FromUnixTimeMilliseconds((long)r.TimestampUnixMs).ToLocalTime();
            var (outLabel, outColor) = FormatOutcome(r.Outcome);
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 3 };
            var headRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            headRow.Children.Add(new TextBlock
            {
                Text = $"{dt:HH:mm:ss}",
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 11.5,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                VerticalAlignment = VerticalAlignment.Center
            });
            headRow.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = new SolidColorBrush(AgentBrandColor(r.Agent)),
                VerticalAlignment = VerticalAlignment.Center
            });
            headRow.Children.Add(new TextBlock
            {
                Text = AgentDisplayName(r.Agent),
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center
            });
            left.Children.Add(headRow);
            left.Children.Add(new TextBlock
            {
                Text = Loc.F("history.meta_fmt", r.ProjectLabel ?? r.SessionTag, r.RiskLevel, r.ReasonCode),
                FontSize = 11,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });
            row.Children.Add(left);

            var outBadge = BuildStatusBadge(outLabel, outColor);
            Grid.SetColumn(outBadge, 1);
            row.Children.Add(outBadge);

            HistoryPanel.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                BorderThickness = new Thickness(1),
                Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                Padding = new Thickness(11, 9, 11, 9),
                Child = row
            });
        }
    }

    private async void ExportHistory_Click(object sender, RoutedEventArgs e)
    {
        var records = await _pipe.QueryHistoryAsync(512);
        if (records.Count == 0)
        {
            ShowToast(Loc.T("toast.history_empty_export"));
            return;
        }

        _dialogOpen = true;
        _store.IsModalDialogOpen = true;
        try
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var (path, filterIdx) = Win32Shell.PickSaveHistoryFile(_hwnd, $"traygent-history-{stamp}.json");
            if (string.IsNullOrWhiteSpace(path)) return;

            var asMarkdown = filterIdx == 2 || path.EndsWith(".md", StringComparison.OrdinalIgnoreCase);
            string content;
            if (asMarkdown)
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine(Loc.F("history.export_md_title", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")));
                sb.AppendLine();
                sb.AppendLine(Loc.T("history.export_md_header"));
                sb.AppendLine("| :--- | :--- | :--- | :--- | :--- | :--- |");
                foreach (var r in records)
                {
                    var dt = DateTimeOffset.FromUnixTimeMilliseconds((long)r.TimestampUnixMs).ToLocalTime();
                    var (outLabel, _) = FormatOutcome(r.Outcome);
                    var proj = (r.ProjectLabel ?? r.SessionTag).Replace("|", "\\|");
                    sb.AppendLine($"| {dt:yyyy-MM-dd HH:mm:ss} | {AgentDisplayName(r.Agent)} | {proj} | {outLabel} | {r.RiskLevel} | {r.ReasonCode} |");
                }
                content = sb.ToString();
            }
            else
            {
                content = System.Text.Json.JsonSerializer.Serialize(records, new System.Text.Json.JsonSerializerOptions
                {
                    WriteIndented = true
                });
            }

            await File.WriteAllTextAsync(path, content, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            ShowToast(Loc.F("toast.history_exported", records.Count, Path.GetFileName(path)));
        }
        catch (Exception ex)
        {
            ShowToast(Loc.F("toast.export_failed", ex.Message));
        }
        finally
        {
            _store.IsModalDialogOpen = false;
            _dialogOpen = false;
            if (_store.FlyoutVisible) _ = Win32Shell.TrySetForeground(_hwnd);
        }
    }

    private async void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        if (!_clearHistoryArmed)
        {
            _clearHistoryArmed = true;
            ClearHistoryText.Text = Loc.T("history.clear_confirm");
            ClearHistoryText.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 232, 90, 99));
            ClearHistoryIcon.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 232, 90, 99));
            var ver = ++_clearArmVersion;
            _ = Task.Delay(4000).ContinueWith(_ =>
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_clearArmVersion == ver) DisarmClearHistory();
                });
            });
            return;
        }

        DisarmClearHistory();
        if (string.IsNullOrEmpty(_store.HubEpoch) || _store.HubEpoch == "demo-epoch")
        {
            HistoryPanel.Children.Clear();
            ShowToast(Loc.T("toast.history_cleared"));
            return;
        }

        var ok = await _pipe.ClearHistoryAsync(_store.HubEpoch);
        if (ok)
        {
            await LoadHistoryListAsync();
            ShowToast(Loc.T("toast.history_cleared"));
        }
        else
        {
            ShowToast(Loc.T("toast.clear_failed"));
        }
    }

    private void DisarmClearHistory()
    {
        _clearHistoryArmed = false;
        ClearHistoryText.Text = Loc.T("history.clear");
        var brush = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];
        ClearHistoryText.Foreground = brush;
        ClearHistoryIcon.Foreground = brush;
    }

    private void ShowMainSubView()
    {
        DisarmClearHistory();
        _reviewTarget = null;
        _reviewChallenge = null;
        ReviewView.Visibility = Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Collapsed;
        SettingsView.Visibility = Visibility.Collapsed;
        AlertSettingsView.Visibility = Visibility.Collapsed;
        ComponentsView.Visibility = Visibility.Collapsed;
        AppearanceView.Visibility = Visibility.Collapsed;
        ColorPickerView.Visibility = Visibility.Collapsed;
        NoticeView.Visibility = Visibility.Collapsed;
        MainView.Visibility = Visibility.Visible;
        if (_store.FlyoutVisible && _store.HasUnreadResults())
        {
            _store.MarkLocalResultsRead();
            _ = MarkResultsReadOnHubAsync();
        }
    }

    private void ShowSettingsSubView()
    {
        DisarmClearHistory();
        MainView.Visibility = Visibility.Collapsed;
        ReviewView.Visibility = Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Collapsed;
        AlertSettingsView.Visibility = Visibility.Collapsed;
        ComponentsView.Visibility = Visibility.Collapsed;
        AppearanceView.Visibility = Visibility.Collapsed;
        ColorPickerView.Visibility = Visibility.Collapsed;
        NoticeView.Visibility = Visibility.Collapsed;
        SettingsView.Visibility = Visibility.Visible;
        RefreshSettingsView();
        SettingsScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
        DispatcherQueue.TryEnqueue(() => SettingsScrollViewer.ChangeView(null, 0, null, disableAnimation: true));
    }

    private void ShowAlertSettingsSubView()
    {
        DisarmClearHistory();
        MainView.Visibility = Visibility.Collapsed;
        ReviewView.Visibility = Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Collapsed;
        SettingsView.Visibility = Visibility.Collapsed;
        ComponentsView.Visibility = Visibility.Collapsed;
        AppearanceView.Visibility = Visibility.Collapsed;
        ColorPickerView.Visibility = Visibility.Collapsed;
        NoticeView.Visibility = Visibility.Collapsed;
        AlertSettingsView.Visibility = Visibility.Visible;
        RefreshAlertSettingsView();
        AlertSettingsScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
        DispatcherQueue.TryEnqueue(() => AlertSettingsScrollViewer.ChangeView(null, 0, null, disableAnimation: true));
    }

    private void RefreshAlertSettingsView()
    {
        AlertSettingsPanel.Children.Clear();
        var pillStyle = (Style)Application.Current.Resources["CompactPillToggleStyle"];

        foreach (var (key, name) in _store.AgentOrder)
        {
            var agentKey = key;
            var (notifyAction, notifyDone, soundAction, soundDone) = _store.GetAlertRule(agentKey);

            var cardBody = new StackPanel { Spacing = 10 };

            var headerRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            headerRow.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse
            {
                Width = 8,
                Height = 8,
                Fill = new SolidColorBrush(AgentBrandColor(agentKey)),
                VerticalAlignment = VerticalAlignment.Center
            });
            headerRow.Children.Add(new TextBlock
            {
                Text = name,
                FontSize = 13.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextLineBounds = TextLineBounds.Tight,
                VerticalAlignment = VerticalAlignment.Center
            });
            cardBody.Children.Add(headerRow);

            cardBody.Children.Add(new Border
            {
                Height = 1,
                Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"]
            });

            // Row 1: Action Required (visual flash + sound independently)
            cardBody.Children.Add(BuildAlertControlRow(
                Loc.T("alert.action_title"),
                Loc.T("alert.action_sub"),
                notifyAction,
                soundAction,
                pillStyle,
                onVisualChanged: v =>
                {
                    var (_, d, sa, sd) = _store.GetAlertRule(agentKey);
                    _store.SetAlertRule(agentKey, v, d, sa, sd);
                },
                onSoundChanged: s =>
                {
                    var (a, d, _, sd) = _store.GetAlertRule(agentKey);
                    _store.SetAlertRule(agentKey, a, d, s, sd);
                    if (s && _store.SoundEnabled) Win32Shell.PlayNotificationSound(isError: false, isDone: false);
                }));

            cardBody.Children.Add(new Border
            {
                Height = 1,
                Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"]
            });

            // Row 2: Task Completed (visual flash + sound independently)
            cardBody.Children.Add(BuildAlertControlRow(
                Loc.T("alert.done_title"),
                Loc.T("alert.done_sub"),
                notifyDone,
                soundDone,
                pillStyle,
                onVisualChanged: v =>
                {
                    var (a, _, sa, sd) = _store.GetAlertRule(agentKey);
                    _store.SetAlertRule(agentKey, a, v, sa, sd);
                },
                onSoundChanged: s =>
                {
                    var (a, d, sa, _) = _store.GetAlertRule(agentKey);
                    _store.SetAlertRule(agentKey, a, d, sa, s);
                    if (s && _store.SoundEnabled) Win32Shell.PlayNotificationSound(isError: false, isDone: true);
                }));

            AlertSettingsPanel.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                Padding = new Thickness(12, 11, 12, 11),
                Child = cardBody
            });
        }
    }

    private static Grid BuildAlertControlRow(
        string title,
        string subtitle,
        bool visualOn,
        bool soundOn,
        Style pillStyle,
        Action<bool> onVisualChanged,
        Action<bool> onSoundChanged)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        row.Children.Add(new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = title, FontSize = 12.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
                new TextBlock
                {
                    Text = subtitle,
                    FontSize = 11,
                    Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
                }
            }
        });

        var controls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };

        var visualBtn = new Microsoft.UI.Xaml.Controls.Primitives.ToggleButton
        {
            Style = pillStyle,
            IsChecked = visualOn,
            Content = BuildIconTextContent("\uEA8F", Loc.T("alert.pill_visual"))
        };
        ToolTipService.SetToolTip(visualBtn, Loc.T("tooltip.alert_visual"));
        visualBtn.Click += (_, _) => onVisualChanged(visualBtn.IsChecked == true);
        controls.Children.Add(visualBtn);

        var soundBtn = new Microsoft.UI.Xaml.Controls.Primitives.ToggleButton
        {
            Style = pillStyle,
            IsChecked = soundOn,
            Content = BuildIconTextContent(soundOn ? "\uE767" : "\uE74F", Loc.T("alert.pill_sound"))
        };
        ToolTipService.SetToolTip(soundBtn, Loc.T("tooltip.alert_sound"));
        soundBtn.Click += (_, _) =>
        {
            var isOn = soundBtn.IsChecked == true;
            soundBtn.Content = BuildIconTextContent(isOn ? "\uE767" : "\uE74F", Loc.T("alert.pill_sound"));
            onSoundChanged(isOn);
        };
        controls.Children.Add(soundBtn);

        Grid.SetColumn(controls, 1);
        row.Children.Add(controls);
        return row;
    }

    private static StackPanel BuildIconTextContent(string glyph, string text) => new()
    {
        Orientation = Orientation.Horizontal,
        Spacing = 4,
        VerticalAlignment = VerticalAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Center,
        Children =
        {
            new FontIcon { Glyph = glyph, FontSize = 11, VerticalAlignment = VerticalAlignment.Center },
            new TextBlock { Text = text, FontSize = 11.5, TextLineBounds = TextLineBounds.Tight, VerticalAlignment = VerticalAlignment.Center }
        }
    };

    private void OpenAlertSettings_Click(object sender, RoutedEventArgs e) => ShowAlertSettingsSubView();
    private void BackToSettings_Click(object sender, RoutedEventArgs e) => ShowSettingsSubView();

    private void AlertAllOn_Click(object sender, RoutedEventArgs e)
    {
        _store.SetAllAlertRules(notifyAction: true, notifyDone: true, soundAction: true, soundDone: true);
        RefreshAlertSettingsView();
        ShowToast(Loc.T("toast.alert_all_on"));
    }

    private void AlertActionOnly_Click(object sender, RoutedEventArgs e)
    {
        _store.SetAllAlertRules(notifyAction: true, notifyDone: true, soundAction: true, soundDone: false);
        RefreshAlertSettingsView();
        ShowToast(Loc.T("toast.alert_action_sound"));
    }

    private void RefreshSettingsView()
    {
        _syncingSettings = true;
        try
        {
            var activeStyle = (Style)Application.Current.Resources["SegmentedTabActiveStyle"];
            var normalStyle = (Style)Application.Current.Resources["SegmentedTabStyle"];

            ThemeSystemBtn.Style = _store.ThemeMode == "system" ? activeStyle : normalStyle;
            ThemeLightBtn.Style = _store.ThemeMode == "light" ? activeStyle : normalStyle;
            ThemeDarkBtn.Style = _store.ThemeMode == "dark" ? activeStyle : normalStyle;
            ThemeSystemBtn.Content = BuildCenteredTabLabel(Loc.T("settings.theme_system"));
            ThemeLightBtn.Content = BuildCenteredTabLabel(Loc.T("settings.theme_light"));
            ThemeDarkBtn.Content = BuildCenteredTabLabel(Loc.T("settings.theme_dark"));

            LangSystemBtn.Style = _store.LanguageMode == "system" ? activeStyle : normalStyle;
            LangZhBtn.Style = _store.LanguageMode == "zh-CN" ? activeStyle : normalStyle;
            LangEnBtn.Style = _store.LanguageMode == "en-US" ? activeStyle : normalStyle;
            LangSystemBtn.Content = BuildCenteredTabLabel(Loc.T("settings.lang_system"));
            LangZhBtn.Content = BuildCenteredTabLabel(Loc.T("settings.lang_zh"));
            LangEnBtn.Content = BuildCenteredTabLabel(Loc.T("settings.lang_en"));
            RefreshExtraLocalesPanel();

            FontSoftBtn.Style = _store.FontPreset == "noto_soft" ? activeStyle : normalStyle;
            FontImportBtn.Style = _store.FontPreset == "custom" ? activeStyle : normalStyle;
            FontSystemBtn.Style = _store.FontPreset == "system" ? activeStyle : normalStyle;
            FontSoftBtn.Content = BuildCenteredTabLabel(Loc.T("settings.font_soft"));
            FontImportBtn.Content = BuildCenteredTabLabel(Loc.T("settings.font_import"));
            FontSystemBtn.Content = BuildCenteredTabLabel(Loc.T("settings.font_system"));

            var hasCustomFont = !string.IsNullOrWhiteSpace(_store.CustomFontName)
                && !string.IsNullOrWhiteSpace(_store.CustomFontPath)
                && File.Exists(_store.CustomFontPath);
            if (_store.FontPreset == "custom" && hasCustomFont)
            {
                FontHintText.Text = Loc.F("settings.font_current", _store.CustomFontName!);
                CustomFontInfoRow.Visibility = Visibility.Visible;
            }
            else if (hasCustomFont)
            {
                FontHintText.Text = Loc.F("settings.font_cached", _store.CustomFontName!);
                CustomFontInfoRow.Visibility = Visibility.Visible;
            }
            else
            {
                CustomFontInfoRow.Visibility = Visibility.Collapsed;
            }

            SettingsSoundCheck.IsChecked = _store.SoundEnabled;
            if (Math.Abs(SettingsVolumeSlider.Value - _store.SoundVolumePercent) > 0.5)
            {
                SettingsVolumeSlider.Value = _store.SoundVolumePercent;
            }
            SettingsVolumeText.Text = $"{_store.SoundVolumePercent}%";
            SettingsDndSwitch.IsOn = _store.DoNotDisturb;
            SettingsPrivacySwitch.IsOn = _store.PrivacyMode;
            SettingsAutoStartSwitch.IsOn = Win32Shell.IsAutoStartEnabled();
            SettingsHideTraySwitch.IsOn = _store.HideTrayIcon;
            var hasAntigravity = ComponentRegistry.GetAgent("antigravity") is not null;
            SettingsAgStrictSection.Visibility = hasAntigravity ? Visibility.Visible : Visibility.Collapsed;
            SettingsAgStrictSwitch.IsOn = _store.AntigravityStrictReview;
            SettingsSkipAckSwitch.IsOn = _store.SkipHighRiskAck;

            RefreshSettingsAgentsPanel();
        }
        finally
        {
            _syncingSettings = false;
        }
    }

    private void RefreshSettingsAgentsPanel()
    {
        SettingsAgentsPanel.Children.Clear();
        var bridges = Win32Shell.ProbeAgentBridgesFast();
        for (var i = 0; i < bridges.Count; i++)
        {
            var b = bridges[i];
            var (key, name, configured, running, detail) = (b.Key, b.Name, b.Configured, b.Running, b.Detail);
            if (i > 0)
            {
                SettingsAgentsPanel.Children.Add(new Border
                {
                    Height = 1,
                    Background = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"]
                });
            }

            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 2 };
            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            titleRow.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse
            {
                Width = 7,
                Height = 7,
                Fill = new SolidColorBrush(AgentBrandColor(key)),
                VerticalAlignment = VerticalAlignment.Center
            });
            titleRow.Children.Add(new TextBlock
            {
                Text = name,
                FontSize = 12.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
            if (!string.IsNullOrWhiteSpace(b.Version))
            {
                titleRow.Children.Add(new TextBlock
                {
                    Text = $"v{b.Version}",
                    FontSize = 10.5,
                    Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"],
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            left.Children.Add(titleRow);
            left.Children.Add(new TextBlock
            {
                Text = detail,
                FontSize = 11,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });
            row.Children.Add(left);

            var (badgeText, badgeColor) = !configured
                ? (Loc.T("badge.not_configured"), Windows.UI.Color.FromArgb(255, 246, 187, 82))
                : running
                    ? (Loc.T("badge.running"), Windows.UI.Color.FromArgb(255, 81, 213, 148))
                    : (Loc.T("badge.configured_stopped"), Windows.UI.Color.FromArgb(255, 148, 163, 184));
            var badge = BuildStatusBadge(badgeText, badgeColor);
            Grid.SetColumn(badge, 1);
            row.Children.Add(badge);

            SettingsAgentsPanel.Children.Add(row);
        }
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e) => ShowSettingsSubView();

    private void ThemeMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string mode })
        {
            _store.SetThemeMode(mode);
            ApplyThemeAndFont();
            RefreshSettingsView();
        }
    }

    private void LanguageMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string mode })
        {
            _store.SetLanguageMode(mode);
            ApplyLocalization(force: true);
            RefreshUi();
            RefreshSettingsView();
        }
    }

    private void FontPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string preset })
        {
            _store.SetFontPreset(preset);
            ApplyThemeAndFont();
            RefreshSettingsView();
        }
    }

    private void FontImport_Click(object sender, RoutedEventArgs e)
    {
        var hasCustom = !string.IsNullOrWhiteSpace(_store.CustomFontPath) && File.Exists(_store.CustomFontPath);
        if (hasCustom && _store.FontPreset != "custom")
        {
            _store.SetFontPreset("custom");
            ApplyThemeAndFont();
            RefreshSettingsView();
            return;
        }
        PromptAndImportCustomFont();
    }

    private void ChangeCustomFont_Click(object sender, RoutedEventArgs e) => PromptAndImportCustomFont();

    private void PromptAndImportCustomFont()
    {
        _dialogOpen = true;
        _store.IsModalDialogOpen = true;
        try
        {
            var picked = Win32Shell.PickFontFile(_hwnd);
            if (string.IsNullOrWhiteSpace(picked)) return;
            var (ok, msg) = _store.ImportCustomFont(picked);
            if (ok)
            {
                ApplyThemeAndFont();
                RefreshSettingsView();
            }
            ShowToast(msg);
        }
        finally
        {
            _store.IsModalDialogOpen = false;
            _dialogOpen = false;
            if (_store.FlyoutVisible)
            {
                _ = Win32Shell.TrySetForeground(_hwnd);
            }
        }
    }

    private void SettingsSoundCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingSettings) return;
        _store.SetSoundEnabled(SettingsSoundCheck.IsChecked == true);
    }

    private void SettingsVolumeSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_syncingSettings) return;
        var vol = (int)Math.Round(e.NewValue);
        if (SettingsVolumeText is not null) SettingsVolumeText.Text = $"{vol}%";
        if (_store is not null && _store.SoundVolumePercent != vol)
        {
            _store.SetSoundVolume(vol);
        }
    }

    private void SettingsDndSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingSettings) return;
        _store.DoNotDisturb = SettingsDndSwitch.IsOn;
        if (_store.DoNotDisturb) _store.ClearFlashesOnView();
        RefreshUi();
    }

    private void SettingsPrivacySwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingSettings) return;
        _store.PrivacyMode = SettingsPrivacySwitch.IsOn;
        RefreshUi();
    }

    private void SettingsAutoStartSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingSettings) return;
        Win32Shell.SetAutoStart(SettingsAutoStartSwitch.IsOn);
    }

    private void SettingsHideTraySwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingSettings) return;
        _store.SetHideTrayIcon(SettingsHideTraySwitch.IsOn);
    }

    private void SettingsAgStrictSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingSettings) return;
        _store.SetAntigravityStrictReview(SettingsAgStrictSwitch.IsOn);
    }

    private void SettingsSkipAckSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingSettings) return;
        _store.SetSkipHighRiskAck(SettingsSkipAckSwitch.IsOn);
    }

    private async Task AutoApproveApprovalAsync(ApprovalViewDto ap)
    {
        if (string.IsNullOrEmpty(_store.HubEpoch) || _store.HubEpoch == "demo-epoch") return;
        if (!_submittingRequestIds.Add(ap.RequestId)) return;
        try
        {
            var live = _store.TryGetApproval(ap.RequestId) ?? ap;
            ApprovalResolvedDto? resolved = null;
            ErrorDto? err = null;

            if (live.Risk.RequiresReview)
            {
                var (challenge, chErr) = await _pipe.BeginReviewAsync(_store.HubEpoch, live.RequestId, live.Revision);
                if (challenge is not null)
                {
                    (resolved, err) = await _pipe.DecideAsync(
                        _store.HubEpoch,
                        live.RequestId,
                        challenge.Revision,
                        live.PolicyRevision,
                        "approve_once",
                        challenge.ReviewNonce,
                        challenge.RiskCodes,
                        null);
                }
                else
                {
                    err = chErr;
                }
            }
            else
            {
                (resolved, err) = await _pipe.DecideAsync(
                    _store.HubEpoch,
                    live.RequestId,
                    live.Revision,
                    live.PolicyRevision,
                    "approve_once",
                    null,
                    null,
                    null);

                if (resolved is null && err is not null && string.Equals(err.Code, "review_required", StringComparison.OrdinalIgnoreCase))
                {
                    var latest = _store.TryGetApproval(live.RequestId) ?? live;
                    var (challenge, chErr) = await _pipe.BeginReviewAsync(_store.HubEpoch, latest.RequestId, latest.Revision);
                    if (challenge is not null)
                    {
                        (resolved, err) = await _pipe.DecideAsync(
                            _store.HubEpoch,
                            latest.RequestId,
                            challenge.Revision,
                            latest.PolicyRevision,
                            "approve_once",
                            challenge.ReviewNonce,
                            challenge.RiskCodes,
                            null);
                    }
                    else if (chErr is not null)
                    {
                        err = chErr;
                    }
                }
            }

            if (resolved is not null)
            {
                _store.ApplyApprovalResolved(resolved);
            }
            else if (err is not null)
            {
                LogDecideError("auto_approve_session", live, err);
                if (IsTerminalError(err.Code))
                {
                    _store.RemoveStaleApproval(live.RequestId);
                }
            }
        }
        finally
        {
            _submittingRequestIds.Remove(ap.RequestId);
        }
    }

    private void SettingsDemo_Click(object sender, RoutedEventArgs e)
    {
        _store.LoadDemoData();
        ShowMainSubView();
    }

    private void OpenRuntimeDir_Click(object sender, RoutedEventArgs e)
    {
        Win32Shell.OpenFolderInExplorer(ComponentRegistry.ResolveDataRoot());
    }

    private async void SettingsCheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_checkingAppUpdate) return;
        _checkingAppUpdate = true;
        SettingsCheckUpdateBtn.IsEnabled = false;
        SettingsUpdateStatusText.Visibility = Visibility.Visible;
        SettingsUpdateStatusText.Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        SettingsUpdateStatusText.Text = Loc.T("settings.update_checking");
        SettingsOpenReleaseBtn.Visibility = Visibility.Collapsed;
        try
        {
            var appTask = ComponentManagerClient.CheckAppUpdateAsync();
            var regTask = ComponentManagerClient.FetchRegistryAsync();
            var listTask = ComponentManagerClient.ListInstalledAsync();
            await Task.WhenAll(appTask, regTask, listTask);

            var appRes = appTask.Result;
            var (idx, src, _) = regTask.Result;
            var installed = listTask.Result;
            if (idx is not null)
            {
                _cachedRegistry = idx;
                _cachedRegistrySource = src;
                _installedComps = installed;
            }

            var compUpdates = 0;
            var conflicts = ComponentManagerClient.CountInstalledConflicts();
            if (idx is not null)
            {
                foreach (var reg in idx.Components)
                {
                    var compat = ComponentManagerClient.CheckCompatibility(reg.MinCoreVersion, reg.ProtocolVersion);
                    var inst = installed.FirstOrDefault(x =>
                        string.Equals(x.Kind, reg.Kind, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(x.Id, reg.Id, StringComparison.OrdinalIgnoreCase));
                    if (inst is not null && ComponentManagerClient.IsNewerVersion(reg.Version, inst.ActiveVersion))
                    {
                        if (compat.Compatible) compUpdates++;
                        else conflicts++;
                    }
                }
            }

            var parts = new List<string>();
            if (appRes.Ok && appRes.HasUpdate && !string.IsNullOrWhiteSpace(appRes.LatestVersion))
            {
                parts.Add(Loc.F("settings.update_app_available", appRes.LatestVersion!));
                _latestReleaseUrl = appRes.ReleaseUrl ?? ComponentManagerClient.ReleasesPageUrl;
                SettingsOpenReleaseBtn.Visibility = Visibility.Visible;
            }
            else if (appRes.Ok)
            {
                parts.Add(Loc.F("settings.update_app_latest", appRes.CurrentVersion));
            }
            else
            {
                parts.Add(Loc.F("settings.update_app_failed", appRes.Error ?? "network"));
            }

            if (idx is not null)
            {
                parts.Add(compUpdates > 0
                    ? Loc.F("settings.update_comps_available", compUpdates)
                    : Loc.T("settings.update_comps_latest"));
            }

            if (conflicts > 0)
            {
                parts.Add(Loc.F("settings.update_conflicts", conflicts));
                SettingsUpdateStatusText.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 232, 90, 99));
            }

            SettingsUpdateStatusText.Text = string.Join(" · ", parts);
        }
        finally
        {
            _checkingAppUpdate = false;
            SettingsCheckUpdateBtn.IsEnabled = true;
        }
    }

    private void OpenLatestRelease_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = _latestReleaseUrl,
                UseShellExecute = true
            });
        }
        catch { }
    }

    private void OpenNoticeFromSettings_Click(object sender, RoutedEventArgs e)
        => ShowNoticeSubView(fromSettings: true);

    private void ShowNoticeSubView(bool fromSettings)
    {
        DisarmClearHistory();
        _noticeReturnToSettings = fromSettings;
        MainView.Visibility = Visibility.Collapsed;
        ReviewView.Visibility = Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Collapsed;
        SettingsView.Visibility = Visibility.Collapsed;
        AlertSettingsView.Visibility = Visibility.Collapsed;
        ComponentsView.Visibility = Visibility.Collapsed;
        AppearanceView.Visibility = Visibility.Collapsed;
        ColorPickerView.Visibility = Visibility.Collapsed;
        NoticeView.Visibility = Visibility.Visible;
        NoticeBackBtn.Visibility = fromSettings ? Visibility.Visible : Visibility.Collapsed;
        NoticeAcceptBtn.Visibility = fromSettings ? Visibility.Collapsed : Visibility.Visible;
        NoticeScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
        DispatcherQueue.TryEnqueue(() => NoticeScrollViewer.ChangeView(null, 0, null, disableAnimation: true));
    }

    private void NoticeBack_Click(object sender, RoutedEventArgs e) => ShowSettingsSubView();

    private void NoticeAccept_Click(object sender, RoutedEventArgs e)
    {
        _store.AcknowledgeFirstRunNotice();
        ShowMainSubView();
        RefreshUi();
    }

    private void RefreshAgents_Click(object sender, RoutedEventArgs e)
    {
        RefreshSettingsAgentsPanel();
    }

    private void BackToMain_Click(object sender, RoutedEventArgs e) => ShowMainSubView();
    private void Tab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag })
        {
            _activeTab = tag;
            RefreshUi();
        }
    }
    private void QueuedBanner_Click(object sender, RoutedEventArgs e) => _store.FlushQueued();
    private void ListArea_PointerEntered(object sender, PointerRoutedEventArgs e) { }
    private void ListArea_PointerExited(object sender, PointerRoutedEventArgs e) { }
    private void DndToggle_Click(object sender, RoutedEventArgs e)
    {
        _store.DoNotDisturb = DndToggle.IsChecked == true;
        if (_store.DoNotDisturb) _store.ClearFlashesOnView();
        RefreshUi();
    }
    private void SoundPanelToggle_Click(object sender, RoutedEventArgs e)
    {
        SoundPanel.Visibility = SoundPanelToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }
    private void SoundEnableCheck_Click(object sender, RoutedEventArgs e)
    {
        _store.SetSoundEnabled(SoundEnableCheck.IsChecked == true);
    }
    private void SoundVolumeSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        var vol = (int)Math.Round(e.NewValue);
        if (SoundVolumeText is not null) SoundVolumeText.Text = $"{vol}%";
        if (_store is not null && _store.SoundVolumePercent != vol)
        {
            _store.SetSoundVolume(vol);
        }
    }
    private void SoundPreview_Click(object sender, RoutedEventArgs e)
    {
        Win32Shell.PlayNotificationSound(isError: false);
    }
    private void PrivacyToggle_Click(object sender, RoutedEventArgs e)
    {
        _store.PrivacyMode = PrivacyToggle.IsChecked == true;
        RefreshUi();
    }
    private void DemoButton_Click(object sender, RoutedEventArgs e) => _store.LoadDemoData();

    private static string FormatRiskCode(string code)
    {
        var key = $"risk.{code}";
        var translated = Loc.T(key);
        return translated == key ? code : translated;
    }

    private static (string Label, Windows.UI.Color Color) FormatOutcome(string outcome) => outcome switch
    {
        "approved" => (Loc.T("outcome.approved"), Windows.UI.Color.FromArgb(255, 81, 213, 148)),
        "denied" or "policy_denied" => (Loc.T("outcome.denied"), Windows.UI.Color.FromArgb(255, 232, 90, 99)),
        "task_completed" => (Loc.T("outcome.task_completed"), Windows.UI.Color.FromArgb(255, 81, 213, 148)),
        "task_error" => (Loc.T("outcome.task_error"), Windows.UI.Color.FromArgb(255, 232, 90, 99)),
        "delegated" => (Loc.T("outcome.delegated"), Windows.UI.Color.FromArgb(255, 96, 180, 255)),
        "expired" => (Loc.T("outcome.expired"), Windows.UI.Color.FromArgb(255, 246, 187, 82)),
        _ => (outcome, Windows.UI.Color.FromArgb(255, 148, 163, 184))
    };

    private static string AgentDisplayName(string key)
        => ComponentRegistry.GetAgentDisplayName(key);

    private delegate nint LowLevelMouseProc(int nCode, nint wParam, nint lParam);
    private delegate nint LowLevelKeyboardProc(int nCode, nint wParam, nint lParam);
    private delegate nint SubclassWndProc(nint hwnd, uint msg, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public Win32Shell.POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public nuint dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookExW(int idHook, LowLevelMouseProc lpfn, nint hMod, uint dwThreadId);

    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
    private static extern nint SetWindowsHookExKeyboardW(int idHook, LowLevelKeyboardProc lpfn, nint hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(nint hhk);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SetWindowLongPtrW(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CallWindowProcW(nint lpPrevWndFunc, nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? lpModuleName);
}
