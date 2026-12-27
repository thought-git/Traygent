using Traygent.UI.Components;
using Traygent.UI.Interop;
using Traygent.UI.Localization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Traygent.UI.Flyout;

public sealed partial class QuickFlyoutWindow
{
    private bool _syncingAppearanceUi;
    private bool _syncingColorPicker;
    private string _activeColorSlot = "flyout_bg";
    private bool _isDraggingCrop;
    private Windows.Foundation.Point _cropDragStartPt;
    private double _cropDragStartX;
    private double _cropDragStartY;
    private string? _cropLoadedImagePath;

    private void ApplyAppearanceLocalization()
    {
        SettingsAppearanceStudioTitle.Text = Loc.T("appearance.entry_title");
        SettingsAppearanceStudioSub.Text = Loc.T("appearance.entry_sub");

        AppearanceHeaderLabel.Text = Loc.T("appearance.header");
        AppearanceBackLabel.Text = Loc.T("common.back");
        AppearanceColorsTitle.Text = Loc.T("appearance.colors_title");
        AppearanceBgTitle.Text = Loc.T("appearance.bg_title");
        AppearanceAccentTitle.Text = Loc.T("appearance.accent_title");
        AppearanceTextPrimaryTitle.Text = Loc.T("appearance.text_primary_title");
        AppearanceTextSecondaryTitle.Text = Loc.T("appearance.text_secondary_title");
        var pickText = Loc.T("appearance.btn_pick_color");
        PickBtnBgLabel.Text = pickText;
        PickBtnAccentLabel.Text = pickText;
        PickBtnTextPrimaryLabel.Text = pickText;
        PickBtnTextSecondaryLabel.Text = pickText;

        AppearanceImgTitle.Text = Loc.T("appearance.img_title");
        AppearancePickImgLabel.Text = Loc.T("appearance.btn_pick_img");
        AppearanceClearImgLabel.Text = Loc.T("appearance.btn_clear_img");
        AppearanceCropHint.Text = Loc.T("appearance.crop_hint");
        AppearanceZoomLabel.Text = Loc.T("appearance.zoom_label");
        AppearanceCropResetLabel.Text = Loc.T("appearance.crop_reset");
        AppearanceOpacityLabel.Text = Loc.T("appearance.opacity_label");
        StretchFillCropBtn.Content = BuildCenteredTabLabel(Loc.T("appearance.stretch_cover"));
        StretchContainBtn.Content = BuildCenteredTabLabel(Loc.T("appearance.stretch_fit"));
        StretchFullBtn.Content = BuildCenteredTabLabel(Loc.T("appearance.stretch_fill"));
        AppearanceExportTitle.Text = Loc.T("appearance.export_title");
        AppearanceExportSub.Text = Loc.T("appearance.export_sub");
        AppearanceExportNameBox.PlaceholderText = Loc.T("appearance.export_name_ph");
        AppearanceExportAuthorBox.PlaceholderText = Loc.T("appearance.export_author_ph");
        AppearanceExportBtnLabel.Text = Loc.T("appearance.btn_export");
        AppearanceResetBtnLabel.Text = Loc.T("appearance.btn_reset");

        ColorPickerBackLabel.Text = Loc.T("common.back");
        ColorPickerEyedropperLabel.Text = Loc.T("appearance.btn_eyedropper");
        ColorPickerApplyLabel.Text = Loc.T("appearance.btn_apply_color");
        ColorPickerClearLabel.Text = Loc.T("appearance.btn_reset");
    }

    private void OpenAppearance_Click(object sender, RoutedEventArgs e) => ShowAppearanceSubView();

    private void BackFromAppearance_Click(object sender, RoutedEventArgs e)
    {
        ExitTextInputMode(restoreTaskbarHold: true);
        ShowSettingsSubView();
    }

    private void ShowAppearanceSubView()
    {
        DisarmClearHistory();
        MainView.Visibility = Visibility.Collapsed;
        ReviewView.Visibility = Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Collapsed;
        SettingsView.Visibility = Visibility.Collapsed;
        AlertSettingsView.Visibility = Visibility.Collapsed;
        ComponentsView.Visibility = Visibility.Collapsed;
        NoticeView.Visibility = Visibility.Collapsed;
        DiagnosticsView.Visibility = Visibility.Collapsed;
        ColorPickerView.Visibility = Visibility.Collapsed;
        AppearanceView.Visibility = Visibility.Visible;
        RefreshAppearanceView();
        AppearanceScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
        DispatcherQueue.TryEnqueue(() => AppearanceScrollViewer.ChangeView(null, 0, null, disableAnimation: true));
    }

    private void RefreshAppearanceView()
    {
        _syncingAppearanceUi = true;
        try
        {
            var ap = _store.CustomAppearance;
            UpdateColorSwatch(SwatchFlyoutBg, LabelFlyoutBgHex, ap.FlyoutBackground);
            UpdateColorSwatch(SwatchAccent, LabelAccentHex, ap.AccentColor);
            UpdateColorSwatch(SwatchTextPrimary, LabelTextPrimaryHex, ap.TextPrimaryColor);
            UpdateColorSwatch(SwatchTextSecondary, LabelTextSecondaryHex, ap.TextSecondaryColor);

            var hasImg = !string.IsNullOrWhiteSpace(ap.BackgroundImagePath) && File.Exists(ap.BackgroundImagePath);
            AppearanceClearImgBtn.Visibility = hasImg ? Visibility.Visible : Visibility.Collapsed;
            AppearanceCropSection.Visibility = hasImg ? Visibility.Visible : Visibility.Collapsed;
            AppearanceImgStatusText.Text = hasImg
                ? Loc.F("appearance.img_selected", Path.GetFileName(ap.BackgroundImagePath!))
                : Loc.T("appearance.img_none");

            if (hasImg)
            {
                LoadCropPreviewBitmapIfNeeded(ap.BackgroundImagePath!);
                var zoomPct = (int)Math.Round(Math.Clamp(ap.BackgroundImageScale, 1.0, 3.0) * 100);
                AppearanceZoomSlider.Value = zoomPct;
                AppearanceZoomValueText.Text = $"{zoomPct}%";
                AppearanceCropPreviewImage.Stretch = ap.BackgroundImageStretch switch
                {
                    "Uniform" => Stretch.Uniform,
                    "Fill" => Stretch.Fill,
                    _ => Stretch.UniformToFill
                };
                ApplyCropPreviewTransform(ap.BackgroundImageScale, ap.BackgroundImageOffsetX, ap.BackgroundImageOffsetY);
            }
            else
            {
                _cropLoadedImagePath = null;
                AppearanceCropPreviewImage.Source = null;
            }

            var pct = (int)Math.Round(Math.Clamp(ap.BackgroundImageOpacity, 0.0, 1.0) * 100);
            AppearanceOpacitySlider.Value = pct;
            AppearanceOpacityValueText.Text = $"{pct}%";

            var activeStyle = (Style)Application.Current.Resources["SegmentedTabActiveStyle"];
            var normalStyle = (Style)Application.Current.Resources["SegmentedTabStyle"];
            StretchFillCropBtn.Style = ap.BackgroundImageStretch == "UniformToFill" ? activeStyle : normalStyle;
            StretchContainBtn.Style = ap.BackgroundImageStretch == "Uniform" ? activeStyle : normalStyle;
            StretchFullBtn.Style = ap.BackgroundImageStretch == "Fill" ? activeStyle : normalStyle;
        }
        finally
        {
            _syncingAppearanceUi = false;
        }
    }

    private void UpdateColorSwatch(Border swatch, TextBlock label, string? hex)
    {
        var parsed = ParseThemeHexColor(hex);
        if (parsed.HasValue)
        {
            swatch.Background = new SolidColorBrush(parsed.Value);
            label.Text = hex!.Trim().ToUpperInvariant();
        }
        else
        {
            swatch.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(24, 128, 128, 128));
            label.Text = Loc.T("appearance.bg_default");
        }
    }

    private void LoadCropPreviewBitmapIfNeeded(string imgPath)
    {
        if (string.Equals(_cropLoadedImagePath, imgPath, StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            using var fs = new FileStream(imgPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var ms = new MemoryStream((int)fs.Length);
            fs.CopyTo(ms);
            ms.Position = 0;
            var bmp = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
            bmp.SetSource(ms.AsRandomAccessStream());
            AppearanceCropPreviewImage.Source = bmp;
            _cropLoadedImagePath = imgPath;
        }
        catch
        {
            _cropLoadedImagePath = null;
            AppearanceCropPreviewImage.Source = null;
        }
    }

    private void ApplyCropPreviewTransform(double scale, double offsetX, double offsetY)
    {
        AppearanceCropTransform.ScaleX = scale;
        AppearanceCropTransform.ScaleY = scale;
        var w = AppearanceCropViewport.ActualWidth > 10 ? AppearanceCropViewport.ActualWidth : 340;
        var h = AppearanceCropViewport.ActualHeight > 10 ? AppearanceCropViewport.ActualHeight : 152;
        AppearanceCropTransform.TranslateX = offsetX * w * 0.5;
        AppearanceCropTransform.TranslateY = offsetY * h * 0.5;
    }

    // --- Free Color Picker SubView ---

    private void OpenColorPickerSlot_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string slot }) return;
        _activeColorSlot = slot;
        ColorPickerHeaderLabel.Text = slot switch
        {
            "accent" => Loc.T("appearance.accent_title"),
            "text_primary" => Loc.T("appearance.text_primary_title"),
            "text_secondary" => Loc.T("appearance.text_secondary_title"),
            _ => Loc.T("appearance.bg_title")
        };

        var currentHex = slot switch
        {
            "accent" => _store.CustomAppearance.AccentColor,
            "text_primary" => _store.CustomAppearance.TextPrimaryColor,
            "text_secondary" => _store.CustomAppearance.TextSecondaryColor,
            _ => _store.CustomAppearance.FlyoutBackground
        };
        var initialColor = ParseThemeHexColor(currentHex) ?? slot switch
        {
            "accent" => Windows.UI.Color.FromArgb(255, 56, 189, 248),
            "text_primary" => Windows.UI.Color.FromArgb(255, 248, 250, 252),
            "text_secondary" => Windows.UI.Color.FromArgb(255, 203, 213, 225),
            _ => Windows.UI.Color.FromArgb(255, 11, 19, 36)
        };

        SyncColorPickerControls(initialColor);
        AppearanceView.Visibility = Visibility.Collapsed;
        ColorPickerView.Visibility = Visibility.Visible;
        ColorPickerScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
    }

    private void BackFromColorPicker_Click(object sender, RoutedEventArgs e)
    {
        ExitTextInputMode(restoreTaskbarHold: true);
        ShowAppearanceSubView();
    }

    private void SyncColorPickerControls(Windows.UI.Color c)
    {
        _syncingColorPicker = true;
        try
        {
            StudioColorPicker.Color = c;
            PickerRBox.Text = c.R.ToString();
            PickerGBox.Text = c.G.ToString();
            PickerBBox.Text = c.B.ToString();
            PickerHexBox.Text = c.A == 255
                ? $"#{c.R:X2}{c.G:X2}{c.B:X2}"
                : $"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}";
        }
        finally
        {
            _syncingColorPicker = false;
        }
    }

    private void StudioColorPicker_ColorChanged(ColorPicker sender, ColorChangedEventArgs args)
    {
        if (_syncingColorPicker) return;
        SyncColorPickerControls(args.NewColor);
    }

    private void PickerRgbHexBox_LostFocus(object sender, RoutedEventArgs e)
    {
        ExitTextInputMode(restoreTaskbarHold: true);
        if (_syncingColorPicker) return;
        if (byte.TryParse(PickerRBox.Text?.Trim(), out var r)
            && byte.TryParse(PickerGBox.Text?.Trim(), out var g)
            && byte.TryParse(PickerBBox.Text?.Trim(), out var b))
        {
            SyncColorPickerControls(Windows.UI.Color.FromArgb(StudioColorPicker.Color.A, r, g, b));
        }
    }

    private void PickerHexBox_LostFocus(object sender, RoutedEventArgs e)
    {
        ExitTextInputMode(restoreTaskbarHold: true);
        if (_syncingColorPicker) return;
        var parsed = ParseThemeHexColor(PickerHexBox.Text);
        if (parsed.HasValue)
        {
            SyncColorPickerControls(parsed.Value);
        }
    }

    private async void ColorPickerEyedropper_Click(object sender, RoutedEventArgs e)
    {
        ColorPickerEyedropperBtn.IsEnabled = false;
        _dialogOpen = true;
        _store.IsModalDialogOpen = true;
        ShowToast(Loc.T("appearance.toast_eyedropper_hint"));
        try
        {
            var (picked, r, g, b) = await Task.Run(Win32Shell.PickScreenPixelColor);
            if (picked)
            {
                SyncColorPickerControls(Windows.UI.Color.FromArgb(255, r, g, b));
                ShowToast(Loc.F("appearance.toast_eyedropper_picked", $"#{r:X2}{g:X2}{b:X2}"));
            }
        }
        finally
        {
            _store.IsModalDialogOpen = false;
            _dialogOpen = false;
            ColorPickerEyedropperBtn.IsEnabled = true;
            if (_store.FlyoutVisible) _ = Win32Shell.TrySetForeground(_hwnd);
        }
    }

    private void ColorPickerApply_Click(object sender, RoutedEventArgs e)
    {
        var c = StudioColorPicker.Color;
        var hex = $"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}";
        ApplySlotColorHex(_activeColorSlot, hex);
        ShowAppearanceSubView();
    }

    private void ColorPickerClear_Click(object sender, RoutedEventArgs e)
    {
        ApplySlotColorHex(_activeColorSlot, null);
        ShowAppearanceSubView();
    }

    private void ApplySlotColorHex(string slot, string? hex)
    {
        switch (slot)
        {
            case "accent":
                _store.UpdateCustomAppearance(accentColor: hex, setAccent: true);
                break;
            case "text_primary":
                _store.UpdateCustomAppearance(textPrimaryColor: hex, setTextPrimary: true);
                break;
            case "text_secondary":
                _store.UpdateCustomAppearance(textSecondaryColor: hex, setTextSecondary: true);
                break;
            default:
                _store.UpdateCustomAppearance(flyoutBackground: hex, setFlyoutBg: true);
                break;
        }
        ApplyThemeAndFont();
    }

    // --- Interactive Background Image Drag-to-Crop ---

    private void CropViewport_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(AppearanceCropViewport);
        if (!pt.Properties.IsLeftButtonPressed) return;
        _isDraggingCrop = true;
        _cropDragStartPt = pt.Position;
        _cropDragStartX = _store.CustomAppearance.BackgroundImageOffsetX;
        _cropDragStartY = _store.CustomAppearance.BackgroundImageOffsetY;
        AppearanceCropViewport.CapturePointer(e.Pointer);
    }

    private void CropViewport_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingCrop) return;
        var pt = e.GetCurrentPoint(AppearanceCropViewport).Position;
        var w = Math.Max(40, AppearanceCropViewport.ActualWidth);
        var h = Math.Max(40, AppearanceCropViewport.ActualHeight);
        var dx = (pt.X - _cropDragStartPt.X) / (w * 0.5);
        var dy = (pt.Y - _cropDragStartPt.Y) / (h * 0.5);
        var newX = Math.Clamp(_cropDragStartX + dx, -1.0, 1.0);
        var newY = Math.Clamp(_cropDragStartY + dy, -1.0, 1.0);
        ApplyCropPreviewTransform(_store.CustomAppearance.BackgroundImageScale, newX, newY);
        _store.UpdateCustomAppearance(imageOffsetX: newX, imageOffsetY: newY);
        ApplyThemeAndFont();
    }

    private void CropViewport_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingCrop) return;
        _isDraggingCrop = false;
        AppearanceCropViewport.ReleasePointerCapture(e.Pointer);
    }

    private void CropViewport_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _isDraggingCrop = false;
    }

    private void AppearanceZoomSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingAppearanceUi) return;
        var pct = (int)Math.Round(e.NewValue);
        AppearanceZoomValueText.Text = $"{pct}%";
        var scale = pct / 100.0;
        _store.UpdateCustomAppearance(imageScale: scale);
        ApplyCropPreviewTransform(scale, _store.CustomAppearance.BackgroundImageOffsetX, _store.CustomAppearance.BackgroundImageOffsetY);
        ApplyThemeAndFont();
    }

    private void AppearanceCropReset_Click(object sender, RoutedEventArgs e)
    {
        _store.UpdateCustomAppearance(imageScale: 1.0, imageOffsetX: 0.0, imageOffsetY: 0.0);
        ApplyThemeAndFont();
        RefreshAppearanceView();
    }

    private void AppearanceTextBox_GotFocus(object sender, RoutedEventArgs e) => EnterTextInputMode();
    private void AppearanceTextBox_LostFocus(object sender, RoutedEventArgs e) => ExitTextInputMode(restoreTaskbarHold: true);

    private void AppearancePickImg_Click(object sender, RoutedEventArgs e)
    {
        string? picked;
        _dialogOpen = true;
        _store.IsModalDialogOpen = true;
        try
        {
            picked = Win32Shell.PickBackgroundImageFile(_hwnd);
        }
        finally
        {
            _store.IsModalDialogOpen = false;
            _dialogOpen = false;
            if (_store.FlyoutVisible) _ = Win32Shell.TrySetForeground(_hwnd);
        }
        if (string.IsNullOrWhiteSpace(picked)) return;
        var (ok, msg) = _store.ImportCustomBackgroundImage(picked);
        if (ok)
        {
            ApplyThemeAndFont();
            RefreshAppearanceView();
            ShowToast(Loc.F("appearance.toast_img_imported", msg));
        }
        else
        {
            ShowToast(msg);
        }
    }

    private void AppearanceClearImg_Click(object sender, RoutedEventArgs e)
    {
        _store.ClearCustomBackgroundImage();
        ApplyThemeAndFont();
        RefreshAppearanceView();
    }

    private void AppearanceOpacitySlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingAppearanceUi) return;
        var pct = (int)Math.Round(e.NewValue);
        AppearanceOpacityValueText.Text = $"{pct}%";
        _store.UpdateCustomAppearance(imageOpacity: pct / 100.0);
        ApplyThemeAndFont();
    }

    private void AppearanceStretch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string stretch })
        {
            _store.UpdateCustomAppearance(imageStretch: stretch);
            ApplyThemeAndFont();
            RefreshAppearanceView();
        }
    }

    private void AppearanceReset_Click(object sender, RoutedEventArgs e)
    {
        _store.ResetCustomAppearance();
        ApplyThemeAndFont();
        RefreshAppearanceView();
        ShowToast(Loc.T("comp.toast_theme_reset"));
    }

    private async void AppearanceExport_Click(object sender, RoutedEventArgs e)
    {
        var themeName = string.IsNullOrWhiteSpace(AppearanceExportNameBox.Text)
            ? Loc.T("appearance.custom_theme")
            : AppearanceExportNameBox.Text.Trim();
        var author = AppearanceExportAuthorBox.Text?.Trim() ?? string.Empty;
        var safeFile = string.Concat(themeName.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')).Trim('-');
        if (string.IsNullOrWhiteSpace(safeFile)) safeFile = "custom-theme";

        string? outPath;
        _dialogOpen = true;
        _store.IsModalDialogOpen = true;
        try
        {
            outPath = Win32Shell.PickSaveThemePackFile(_hwnd, $"{safeFile}-1.0.0.tgcomp");
        }
        finally
        {
            _store.IsModalDialogOpen = false;
            _dialogOpen = false;
            if (_store.FlyoutVisible) _ = Win32Shell.TrySetForeground(_hwnd);
        }
        if (string.IsNullOrWhiteSpace(outPath)) return;

        AppearanceExportBtn.IsEnabled = false;
        try
        {
            var res = await ComponentManagerClient.ExportThemePackAsync(
                outPath,
                themeName,
                author,
                _store.ThemeMode,
                _store.CustomAppearance);
            ShowToast(res.Ok
                ? Loc.F("appearance.toast_exported", Path.GetFileName(outPath))
                : Loc.F("appearance.toast_export_failed", res.Message));
        }
        finally
        {
            AppearanceExportBtn.IsEnabled = true;
        }
    }
}
