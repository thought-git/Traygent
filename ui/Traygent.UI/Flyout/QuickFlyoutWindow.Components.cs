using Traygent.UI.Components;
using Traygent.UI.Interop;
using Traygent.UI.Localization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Traygent.UI.Flyout;

public sealed partial class QuickFlyoutWindow
{
    private string _activeCompKind = "agent-adapter";
    private bool _componentsReturnToMain;
    private bool _compBusy;
    private string? _armedUninstallKey;
    private int _armedUninstallVersion;
    private List<InstalledComponentDto> _installedComps = [];
    private readonly HashSet<string> _expandedCompDocs = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, Win32Shell.AgentBridgeStatus> _cachedLiveBridges = new(StringComparer.OrdinalIgnoreCase);
    private RegistryIndexDto? _cachedRegistry;
    private string? _cachedRegistrySource;

    private void ApplyComponentsLocalization()
    {
        ExtraLocalesLabel.Text = Loc.T("settings.extra_locales_label");
        SettingsCompMgrTitle.Text = Loc.T("settings.comp_mgr_title");
        SettingsCompMgrSub.Text = Loc.T("settings.comp_mgr_sub");

        CompHeaderLabel.Text = Loc.T("comp.header");
        CompBackLabel.Text = Loc.T("common.back");
        CompCheckUpdatesLabel.Text = Loc.T("comp.check_updates");
        CompImportLabel.Text = Loc.T("comp.import_pkg");
        CompDiagAllLabel.Text = Loc.T("diag.btn_short");
        UpdateCompTabStyles();
        UpdateUpdateAllButton();
    }

    private List<RegistryComponentDto> GetUpdatableComponents()
    {
        var list = new List<RegistryComponentDto>();
        if (_cachedRegistry is null) return list;
        foreach (var reg in _cachedRegistry.Components)
        {
            var inst = _installedComps.FirstOrDefault(x =>
                string.Equals(x.Kind, reg.Kind, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(x.Id, reg.Id, StringComparison.OrdinalIgnoreCase));
            if (inst is not null
                && ComponentManagerClient.IsNewerVersion(reg.Version, inst.ActiveVersion)
                && ComponentManagerClient.CheckCompatibility(reg.MinCoreVersion, reg.ProtocolVersion).Compatible)
            {
                list.Add(reg);
            }
        }
        return list;
    }

    private void UpdateUpdateAllButton()
    {
        var updatable = GetUpdatableComponents();
        if (updatable.Count > 0)
        {
            CompUpdateAllLabel.Text = Loc.F("comp.btn_update_all", updatable.Count);
            CompUpdateAllBtn.Visibility = Visibility.Visible;
            CompUpdateAllBtn.IsEnabled = !_compBusy;
        }
        else
        {
            CompUpdateAllBtn.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowCompProgress(string message, double? percent = null)
    {
        CompUpdateProgressText.Text = message;
        if (percent.HasValue)
        {
            CompUpdateProgressBar.IsIndeterminate = false;
            CompUpdateProgressBar.Value = Math.Clamp(percent.Value, 0, 100);
        }
        else
        {
            CompUpdateProgressBar.IsIndeterminate = true;
        }
        CompUpdateProgressHost.Visibility = Visibility.Visible;
    }

    private void HideCompProgress()
    {
        CompUpdateProgressHost.Visibility = Visibility.Collapsed;
        CompUpdateProgressBar.IsIndeterminate = false;
        CompUpdateProgressBar.Value = 0;
    }

    private async void UpdateAllComponents_Click(object sender, RoutedEventArgs e)
    {
        if (_compBusy) return;
        var targets = GetUpdatableComponents();
        if (targets.Count == 0) return;

        _compBusy = true;
        CompCheckUpdatesBtn.IsEnabled = false;
        CompImportBtn.IsEnabled = false;
        CompUpdateAllBtn.IsEnabled = false;
        var okCount = 0;
        var failCount = 0;
        try
        {
            for (var i = 0; i < targets.Count; i++)
            {
                var entry = targets[i];
                var label = LocalizedComponentName(entry.Id, entry.DisplayName);
                ShowCompProgress(
                    Loc.F("comp.progress_batch", label, i + 1, targets.Count),
                    (i * 100.0) / targets.Count);
                try
                {
                    var res = await ComponentManagerClient.InstallFromRegistryAsync(entry, _cachedRegistrySource);
                    if (res.Ok) okCount++;
                    else failCount++;
                }
                catch
                {
                    failCount++;
                }
                ShowCompProgress(
                    Loc.F("comp.progress_batch", label, i + 1, targets.Count),
                    ((i + 1) * 100.0) / targets.Count);
            }

            if (okCount > 0)
            {
                ComponentRegistry.Reload();
            }
            await ReloadComponentsCoreAsync(fetchRegistry: false, notifyUser: false);
            RefreshSettingsView(probeAgents: true);
            RefreshUi();
            ShowToast(failCount == 0
                ? Loc.F("comp.toast_updated_all_ok", okCount)
                : Loc.F("comp.toast_updated_all_partial", okCount, failCount));
        }
        finally
        {
            HideCompProgress();
            _compBusy = false;
            CompCheckUpdatesBtn.IsEnabled = true;
            CompImportBtn.IsEnabled = true;
            UpdateUpdateAllButton();
        }
    }

    private void UpdateCompTabStyles()
    {
        var activeStyle = (Style)Application.Current.Resources["SegmentedTabActiveStyle"];
        var normalStyle = (Style)Application.Current.Resources["SegmentedTabStyle"];
        CompTabAgents.Style = _activeCompKind == "agent-adapter" ? activeStyle : normalStyle;
        CompTabLocales.Style = _activeCompKind == "locale-pack" ? activeStyle : normalStyle;
        CompTabThemes.Style = _activeCompKind == "theme-pack" ? activeStyle : normalStyle;
        CompTabExtensions.Style = _activeCompKind == "extension-pack" ? activeStyle : normalStyle;
        CompTabAgents.Content = BuildCenteredTabLabel(Loc.T("comp.tab_agents"));
        CompTabLocales.Content = BuildCenteredTabLabel(Loc.T("comp.tab_locales"));
        CompTabThemes.Content = BuildCenteredTabLabel(Loc.T("comp.tab_themes"));
        CompTabExtensions.Content = BuildCenteredTabLabel(Loc.T("comp.tab_extensions"));
    }

    private void RefreshExtraLocalesPanel()
    {
        ExtraLocalesPanel.Children.Clear();
        var externals = ComponentRegistry.ExternalLocales;
        if (externals.Count == 0)
        {
            ExtraLocalesHost.Visibility = Visibility.Collapsed;
            return;
        }

        ExtraLocalesHost.Visibility = Visibility.Visible;
        var activeStyle = (Style)Application.Current.Resources["SegmentedTabActiveStyle"];
        var normalStyle = (Style)Application.Current.Resources["SegmentedTabStyle"];

        foreach (var loc in externals)
        {
            var isSelected = string.Equals(_store.LanguageMode, loc.Code, StringComparison.OrdinalIgnoreCase);
            var btn = new Button
            {
                Style = isSelected ? activeStyle : normalStyle,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Tag = loc.Code,
                Padding = new Thickness(10, 6, 10, 6)
            };
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new TextBlock
            {
                Text = $"{loc.NativeName} ({loc.Code})",
                FontSize = 12,
                TextLineBounds = TextLineBounds.Tight,
                VerticalAlignment = VerticalAlignment.Center
            });
            var meta = new TextBlock
            {
                Text = $"v{loc.Version}",
                FontSize = 10.5,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(meta, 1);
            row.Children.Add(meta);
            btn.Content = row;
            btn.Click += LanguageMode_Click;
            ExtraLocalesPanel.Children.Add(btn);
        }
    }

    private void OpenComponents_Click(object sender, RoutedEventArgs e)
        => ShowComponentsSubView(returnToMain: false);

    private void BackFromComponents_Click(object sender, RoutedEventArgs e)
    {
        if (_componentsReturnToMain) ShowMainSubView();
        else ShowSettingsSubView();
    }

    private void ShowComponentsSubView(bool returnToMain, string? initialKind = null, double preserveScrollOffset = 0)
    {
        DisarmClearHistory();
        _armedUninstallKey = null;
        _componentsReturnToMain = returnToMain;
        if (!string.IsNullOrWhiteSpace(initialKind)) _activeCompKind = initialKind;

        MainView.Visibility = Visibility.Collapsed;
        ReviewView.Visibility = Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Collapsed;
        SettingsView.Visibility = Visibility.Collapsed;
        AlertSettingsView.Visibility = Visibility.Collapsed;
        NoticeView.Visibility = Visibility.Collapsed;
        AppearanceView.Visibility = Visibility.Collapsed;
        ColorPickerView.Visibility = Visibility.Collapsed;
        DiagnosticsView.Visibility = Visibility.Collapsed;
        ComponentsView.Visibility = Visibility.Visible;

        UpdateCompTabStyles();
        var targetOffset = Math.Max(0, preserveScrollOffset);
        ComponentsScrollViewer.ChangeView(null, targetOffset, null, disableAnimation: true);
        DispatcherQueue.TryEnqueue(() => ComponentsScrollViewer.ChangeView(null, targetOffset, null, disableAnimation: true));
        _ = RefreshComponentsViewAsync(fetchRegistry: _cachedRegistry is null);
    }

    private void CompTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string kind })
        {
            _activeCompKind = kind;
            _armedUninstallKey = null;
            UpdateCompTabStyles();
            RenderComponentsList();
        }
    }

    private async void CheckComponentUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (_compBusy) return;
        try
        {
            await RefreshComponentsViewAsync(fetchRegistry: true, notifyUser: true);
        }
        catch (Exception ex)
        {
            ShowToast(Loc.F("comp.toast_check_failed", ex.Message));
        }
    }

    private async void ImportComponentPackage_Click(object sender, RoutedEventArgs e)
    {
        if (_compBusy) return;
        string? picked;
        _dialogOpen = true;
        _store.IsModalDialogOpen = true;
        try
        {
            picked = Win32Shell.PickComponentPackageFile(_hwnd);
        }
        finally
        {
            _store.IsModalDialogOpen = false;
            _dialogOpen = false;
            if (_store.FlyoutVisible) _ = Win32Shell.TrySetForeground(_hwnd);
        }

        if (string.IsNullOrWhiteSpace(picked)) return;

        _compBusy = true;
        CompCheckUpdatesBtn.IsEnabled = false;
        CompImportBtn.IsEnabled = false;
        try
        {
            var res = await ComponentManagerClient.InstallPackageAsync(picked);
            if (res.Ok)
            {
                ComponentRegistry.Reload();
                if (res.Kind is "locale-pack" or "agent-adapter" or "theme-pack" or "extension-pack")
                {
                    _activeCompKind = res.Kind;
                    UpdateCompTabStyles();
                }

                var notice = PickLocalizedNotice(res.PostInstallNotice);
                ShowToast(!string.IsNullOrWhiteSpace(notice)
                    ? notice!
                    : Loc.F("comp.toast_installed", res.Id ?? Path.GetFileName(picked), res.Version ?? ""));
                await ReloadComponentsCoreAsync(fetchRegistry: false, notifyUser: false);
                RefreshSettingsView();
                RefreshUi();
            }
            else
            {
                ShowToast(Loc.F("comp.toast_install_failed", res.Message));
            }
        }
        catch (Exception ex)
        {
            ShowToast(Loc.F("comp.toast_install_failed", ex.Message));
        }
        finally
        {
            _compBusy = false;
            CompCheckUpdatesBtn.IsEnabled = true;
            CompImportBtn.IsEnabled = true;
        }
    }

    private async Task RefreshComponentsViewAsync(bool fetchRegistry, bool notifyUser = false)
    {
        if (_compBusy) return;
        _compBusy = true;
        CompCheckUpdatesBtn.IsEnabled = false;
        CompImportBtn.IsEnabled = false;
        try
        {
            await ReloadComponentsCoreAsync(fetchRegistry, notifyUser);
        }
        finally
        {
            _compBusy = false;
            CompCheckUpdatesBtn.IsEnabled = true;
            CompImportBtn.IsEnabled = true;
        }
    }

    private async Task ReloadComponentsCoreAsync(bool fetchRegistry, bool notifyUser)
    {
        if (fetchRegistry) CompRegistryStatusText.Text = Loc.T("comp.checking");

        var listTask = ComponentManagerClient.ListInstalledAsync();
        var probeTask = Task.Run(() => Win32Shell.ProbeAgentBridgesFast());
        _installedComps = await listTask;
        var bridges = await probeTask;
        _cachedLiveBridges = bridges.ToDictionary(b => b.Key, StringComparer.OrdinalIgnoreCase);

        if (fetchRegistry)
        {
            var regTask = ComponentManagerClient.FetchRegistryAsync();
            var appTask = ComponentManagerClient.CheckAppUpdateAsync();
            await Task.WhenAll(regTask, appTask);
            var (idx, src, err) = regTask.Result;
            var appRes = appTask.Result;
            if (idx is not null)
            {
                _cachedRegistry = idx;
                _cachedRegistrySource = src;
                if (notifyUser)
                {
                    var updates = CountAvailableUpdates();
                    var conflicts = CountRegistryConflicts();
                    if (appRes.Ok && appRes.HasUpdate && !string.IsNullOrWhiteSpace(appRes.LatestVersion))
                    {
                        ShowToast(Loc.F("comp.toast_checked_with_app", appRes.LatestVersion!, updates));
                    }
                    else if (conflicts > 0)
                    {
                        ShowToast(Loc.F("comp.toast_checked_conflicts", updates, conflicts));
                    }
                    else
                    {
                        ShowToast(Loc.F("comp.toast_checked", updates));
                    }
                }
            }
            else if (notifyUser && !string.IsNullOrWhiteSpace(err))
            {
                ShowToast(Loc.F("comp.toast_check_failed", err));
            }
        }
        UpdateRegistryStatusBanner();
        UpdateUpdateAllButton();
        RenderComponentsList();
    }

    private void UpdateRegistryStatusBanner()
    {
        if (_armedUninstallKey is not null)
        {
            CompRegistryStatusText.Text = Loc.T("comp.toast_uninstall_arm");
            CompRegistryStatusText.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 232, 90, 99));
            return;
        }
        CompRegistryStatusText.Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        if (_cachedRegistry is null || string.IsNullOrWhiteSpace(_cachedRegistrySource))
        {
            CompRegistryStatusText.Text = Loc.T("comp.source_offline");
            return;
        }
        var isRemote = _cachedRegistrySource.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || _cachedRegistrySource.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        CompRegistryStatusText.Text = isRemote
            ? Loc.F("comp.source_remote", _cachedRegistry.Components.Count)
            : Loc.F("comp.source_local", _cachedRegistry.Components.Count);
    }

    private int CountAvailableUpdates()
    {
        if (_cachedRegistry is null) return 0;
        var count = 0;
        foreach (var reg in _cachedRegistry.Components)
        {
            var inst = _installedComps.FirstOrDefault(x =>
                string.Equals(x.Kind, reg.Kind, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(x.Id, reg.Id, StringComparison.OrdinalIgnoreCase));
            if (inst is not null
                && ComponentManagerClient.IsNewerVersion(reg.Version, inst.ActiveVersion)
                && ComponentManagerClient.CheckCompatibility(reg.MinCoreVersion, reg.ProtocolVersion).Compatible)
            {
                count++;
            }
        }
        return count;
    }

    private int CountRegistryConflicts()
    {
        var conflicts = ComponentManagerClient.CountInstalledConflicts();
        if (_cachedRegistry is null) return conflicts;
        foreach (var reg in _cachedRegistry.Components)
        {
            if (!ComponentManagerClient.CheckCompatibility(reg.MinCoreVersion, reg.ProtocolVersion).Compatible)
            {
                conflicts++;
            }
        }
        return conflicts;
    }

    private static string LocalizedComponentName(string id, string fallback)
    {
        if (id == "turn_summary_logger") return Loc.T("comp.logger");
        if (id == "midnight_aurora") return Loc.T("comp.aurora");
        return Loc.GetAvailableLocales().FirstOrDefault(x => x.Code.Equals(id, StringComparison.OrdinalIgnoreCase))?.NativeName
            ?? KnownLocaleNames.GetValueOrDefault(id, fallback);
    }

    private static readonly Dictionary<string, string> KnownLocaleNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["de-DE"] = "Deutsch",
        ["es-ES"] = "Español",
        ["fr-FR"] = "Français",
        ["it-IT"] = "Italiano",
        ["ja-JP"] = "日本語",
        ["ko-KR"] = "한국어",
        ["pt-BR"] = "Português (Brasil)",
        ["ru-RU"] = "Русский",
        ["zh-TW"] = "繁體中文",
    };

    private void RenderComponentsList()
    {
        ComponentsPanel.Children.Clear();
        var liveBridges = _activeCompKind == "agent-adapter"
            ? _cachedLiveBridges
            : new Dictionary<string, Win32Shell.AgentBridgeStatus>(StringComparer.OrdinalIgnoreCase);

        var installedOfKind = _installedComps
            .Where(c => string.Equals(c.Kind, _activeCompKind, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        var remoteOfKind = (_cachedRegistry?.Components ?? [])
            .Where(c => string.Equals(c.Kind, _activeCompKind, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);

        var allIds = installedOfKind.Keys
            .Union(remoteOfKind.Keys, StringComparer.OrdinalIgnoreCase)
            .OrderBy(id =>
            {
                if (installedOfKind.TryGetValue(id, out var i)) return LocalizedComponentName(id, i.DisplayName);
                if (remoteOfKind.TryGetValue(id, out var r)) return LocalizedComponentName(id, r.DisplayName);
                return id;
            }, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (allIds.Count == 0)
        {
            var emptyKey = _activeCompKind switch
            {
                "agent-adapter" => "comp.empty_agents",
                "locale-pack" => "comp.empty_locales",
                "theme-pack" => "comp.empty_themes",
                _ => "comp.empty_extensions"
            };
            ComponentsPanel.Children.Add(new TextBlock
            {
                Text = Loc.T(emptyKey),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(12, 36, 12, 12),
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });
            return;
        }

        foreach (var id in allIds)
        {
            installedOfKind.TryGetValue(id, out var inst);
            remoteOfKind.TryGetValue(id, out var rem);
            liveBridges.TryGetValue(id, out var bridge);
            ComponentsPanel.Children.Add(BuildComponentCard(id, inst, rem, bridge));
        }
    }

    private UIElement BuildComponentCard(
        string id,
        InstalledComponentDto? inst,
        RegistryComponentDto? rem,
        Win32Shell.AgentBridgeStatus? bridge)
    {
        var isAgent = _activeCompKind == "agent-adapter";
        var isLocale = _activeCompKind == "locale-pack";
        var isTheme = _activeCompKind == "theme-pack";
        var displayName = LocalizedComponentName(id, inst?.DisplayName ?? rem?.DisplayName ?? ComponentRegistry.GetAgentDisplayName(id));
        var version = inst?.ActiveVersion ?? rem?.Version ?? "1.0.0";
        var trustTier = inst?.TrustTier ?? rem?.TrustTier ?? "community";
        var author = !string.IsNullOrWhiteSpace(inst?.Author) ? inst!.Author : (rem?.Author ?? "");
        var hasUpdate = inst is not null && rem is not null && ComponentManagerClient.IsNewerVersion(rem.Version, inst.ActiveVersion);
        var compat = rem is not null
            ? ComponentManagerClient.CheckCompatibility(rem.MinCoreVersion, rem.ProtocolVersion)
            : new CompatibilityResult(true);

        var body = new StackPanel { Spacing = 8 };

        // Row 1: Title (truncated cleanly) + Version + Trust badge + Status badge
        var topRow = new Grid { ColumnSpacing = 8 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleGrid = new Grid { ColumnSpacing = 5, VerticalAlignment = VerticalAlignment.Center };
        titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        FrameworkElement leadIcon = isAgent
            ? new Microsoft.UI.Xaml.Shapes.Ellipse
            {
                Width = 8,
                Height = 8,
                Fill = new SolidColorBrush(AgentBrandColor(id)),
                VerticalAlignment = VerticalAlignment.Center
            }
            : new FontIcon
            {
                Glyph = isLocale ? "\uE774" : isTheme ? "\uE790" : "\uEA86",
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            };
        Grid.SetColumn(leadIcon, 0);
        titleGrid.Children.Add(leadIcon);

        var nameTb = new TextBlock
        {
            Text = displayName,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            TextLineBounds = TextLineBounds.Tight,
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(nameTb, displayName);
        Grid.SetColumn(nameTb, 1);
        titleGrid.Children.Add(nameTb);

        var verTb = new TextBlock
        {
            Text = $"v{version}",
            FontSize = 10.5,
            Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"],
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(verTb, 2);
        titleGrid.Children.Add(verTb);

        var isOfficial = string.Equals(trustTier, "official", StringComparison.OrdinalIgnoreCase);
        var trustBadge = BuildStatusBadge(
            isOfficial ? Loc.T("comp.trust_official") : Loc.T("comp.trust_community"),
            isOfficial
                ? Windows.UI.Color.FromArgb(255, 66, 153, 255)
                : Windows.UI.Color.FromArgb(255, 168, 132, 245));
        Grid.SetColumn(trustBadge, 3);
        titleGrid.Children.Add(trustBadge);
        topRow.Children.Add(titleGrid);

        var (badgeText, badgeColor) = !compat.Compatible
            ? (Loc.T("comp.badge_conflict"), Windows.UI.Color.FromArgb(255, 232, 90, 99))
            : ResolveComponentBadge(isAgent, id, inst, rem, bridge, hasUpdate);
        var statusBadge = BuildStatusBadge(badgeText, badgeColor);
        Grid.SetColumn(statusBadge, 1);
        topRow.Children.Add(statusBadge);
        body.Children.Add(topRow);

        if (!compat.Compatible && !string.IsNullOrWhiteSpace(compat.ConflictReasonKey))
        {
            body.Children.Add(new TextBlock
            {
                Text = Loc.F(compat.ConflictReasonKey!, compat.Detail ?? ""),
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 232, 90, 99))
            });
        }

        // Row 2: Subtitle (live bridge status + recent activity, or author/summary)
        var subText = isAgent && bridge is not null
            ? ResolveBridgeDetail(bridge)
            : bridge?.Detail;
        if (string.IsNullOrWhiteSpace(subText))
        {
            if (isLocale)
                subText = Loc.F("comp.about_language", displayName);
            else if (id is "codex" or "antigravity" or "deepseek_harness" or "turn_summary_logger" or "midnight_aurora")
                subText = Loc.T("comp.about_" + id);
            else if (rem?.Summary is { Count: > 0 })
            {
                subText = rem.Summary.TryGetValue(Loc.ActiveLocale, out var s1) ? s1 : rem.Summary.Values.First();
            }
            else if (!string.IsNullOrWhiteSpace(author))
            {
                subText = author;
            }
        }
        if (!string.IsNullOrWhiteSpace(subText))
        {
            body.Children.Add(new TextBlock
            {
                Text = subText,
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });
        }

        var customExePath = isAgent && inst is not null ? _store.GetCustomLaunchPath(id) : null;
        if (!string.IsNullOrWhiteSpace(customExePath))
        {
            var pathTb = new TextBlock
            {
                Text = Loc.F("comp.custom_exe_label", Path.GetFileName(customExePath)),
                FontSize = 11,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
                Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"]
            };
            ToolTipService.SetToolTip(pathTb, customExePath);
            body.Children.Add(pathTb);
        }

        // Row 3: Action buttons (auto-wrapping flow layout with uniform bordered buttons)
        var actions = new SimpleWrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6 };
        var accentStyle = Application.Current.Resources.TryGetValue("AccentButtonStyle", out var accObj) ? accObj as Style : null;
        if (inst is null && rem is not null)
        {
            var installBtn = new Button
            {
                Style = accentStyle,
                IsEnabled = compat.Compatible,
                Padding = new Thickness(10, 5, 10, 5),
                CornerRadius = new CornerRadius(6),
                Content = new TextBlock
                {
                    Text = isAgent
                        ? Loc.T("comp.btn_install")
                        : (isLocale ? Loc.T("comp.btn_install_locale") : Loc.T("comp.btn_install_generic")),
                    FontSize = 11.5,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    TextLineBounds = TextLineBounds.Tight
                }
            };
            installBtn.Click += async (_, _) => await RunRegistryInstallAsync(rem);
            actions.Children.Add(installBtn);
        }
        else if (inst is not null)
        {
            if (hasUpdate && rem is not null)
            {
                var updBtn = new Button
                {
                    Style = accentStyle,
                    IsEnabled = compat.Compatible,
                    Padding = new Thickness(10, 5, 10, 5),
                    CornerRadius = new CornerRadius(6),
                    Content = new TextBlock
                    {
                        Text = Loc.F("comp.btn_update", rem.Version),
                        FontSize = 11.5,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        TextLineBounds = TextLineBounds.Tight
                    }
                };
                updBtn.Click += async (_, _) => await RunRegistryInstallAsync(rem);
                actions.Children.Add(updBtn);
            }

            if (isLocale && !string.Equals(_store.LanguageMode, id, StringComparison.OrdinalIgnoreCase))
            {
                var useBtn = new Button
                {
                    Padding = new Thickness(10, 5, 10, 5),
                    CornerRadius = new CornerRadius(6),
                    Content = new TextBlock
                    {
                        Text = Loc.T("comp.btn_use_locale"),
                        FontSize = 11.5,
                        TextLineBounds = TextLineBounds.Tight
                    }
                };
                useBtn.Click += (_, _) =>
                {
                    _store.SetLanguageMode(id);
                    ApplyLocalization(force: true);
                    RefreshUi();
                    RefreshSettingsView();
                    RenderComponentsList();
                    ShowToast(Loc.F("comp.toast_locale_switched", displayName));
                };
                actions.Children.Add(useBtn);
            }

            if (isTheme)
            {
                var isActiveTheme = string.Equals(_store.ActiveThemePackId, id, StringComparison.OrdinalIgnoreCase);
                var themeBtn = new Button
                {
                    Padding = new Thickness(10, 5, 10, 5),
                    CornerRadius = new CornerRadius(6),
                    Content = new TextBlock
                    {
                        Text = isActiveTheme ? Loc.T("comp.btn_reset_theme") : Loc.T("comp.btn_use_theme"),
                        FontSize = 11.5,
                        TextLineBounds = TextLineBounds.Tight
                    }
                };
                themeBtn.Click += (_, _) =>
                {
                    if (isActiveTheme)
                    {
                        _store.SetActiveThemePack(null);
                        ShowToast(Loc.T("comp.toast_theme_reset"));
                    }
                    else
                    {
                        _store.SetActiveThemePack(id);
                        var th = ComponentRegistry.GetTheme(id);
                        if (th?.BaseMode is "light" or "dark" or "system")
                        {
                            _store.SetThemeMode(th.BaseMode);
                        }
                        ShowToast(Loc.F("comp.toast_theme_switched", displayName));
                    }
                    ApplyThemeAndFont();
                    RefreshUi();
                    RefreshSettingsView();
                    RenderComponentsList();
                };
                actions.Children.Add(themeBtn);
            }

            if (_activeCompKind == "extension-pack")
            {
                var extInfo = ComponentRegistry.Extensions.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
                if (extInfo is not null)
                {
                    var cfgPath = Path.Combine(extInfo.RootDir, "config.json");
                    if (File.Exists(cfgPath))
                    {
                        try
                        {
                            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(cfgPath));
                            if (doc.RootElement.TryGetProperty("relative_log_path", out var relProp))
                            {
                                var rel = relProp.GetString();
                                if (!string.IsNullOrWhiteSpace(rel))
                                {
                                    var logPath = Path.GetFullPath(Path.Combine(ComponentRegistry.ResolveDataRoot(), rel));
                                    var openLogBtn = new Button
                                    {
                                        Padding = new Thickness(9, 5, 9, 5),
                                        CornerRadius = new CornerRadius(6),
                                        Content = new TextBlock
                                        {
                                            Text = Loc.T("comp.btn_open_ext_log"),
                                            FontSize = 11.5,
                                            TextLineBounds = TextLineBounds.Tight
                                        }
                                    };
                                    openLogBtn.Click += (_, _) =>
                                    {
                                        try
                                        {
                                            var dir = Path.GetDirectoryName(logPath);
                                            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                                            if (!File.Exists(logPath))
                                            {
                                                File.WriteAllText(logPath, "# Traygent Turn Journal\n\n");
                                            }
                                            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                                            {
                                                FileName = logPath,
                                                UseShellExecute = true
                                            });
                                        }
                                        catch { }
                                    };
                                    actions.Children.Add(openLogBtn);
                                }
                            }
                        }
                        catch { }
                    }
                }
            }

            if (isAgent)
            {
                var diagBtn = new Button
                {
                    Padding = new Thickness(9, 5, 9, 5),
                    CornerRadius = new CornerRadius(6),
                    Content = new TextBlock
                    {
                        Text = Loc.T("diag.btn_short"),
                        FontSize = 11.5,
                        TextLineBounds = TextLineBounds.Tight
                    }
                };
                diagBtn.Click += (_, _) => ShowDiagnosticsSubView(returnTo: "components", filterAgentId: id);
                actions.Children.Add(diagBtn);

                var locateBtn = new Button
                {
                    Padding = new Thickness(9, 5, 9, 5),
                    CornerRadius = new CornerRadius(6),
                    Content = new TextBlock
                    {
                        Text = Loc.T("comp.btn_locate_exe"),
                        FontSize = 11.5,
                        TextLineBounds = TextLineBounds.Tight
                    }
                };
                ToolTipService.SetToolTip(locateBtn, Loc.T("comp.btn_locate_exe_tip"));
                locateBtn.Click += (_, _) =>
                {
                    string? picked;
                    _dialogOpen = true;
                    _store.IsModalDialogOpen = true;
                    try
                    {
                        picked = Win32Shell.PickAgentExecutableFile(_hwnd, displayName);
                    }
                    finally
                    {
                        _store.IsModalDialogOpen = false;
                        _dialogOpen = false;
                        if (_store.FlyoutVisible) _ = Win32Shell.TrySetForeground(_hwnd);
                    }
                    if (!string.IsNullOrWhiteSpace(picked))
                    {
                        _store.SetCustomLaunchPath(id, picked);
                        RenderComponentsList();
                        ShowToast(Loc.F("comp.toast_exe_saved", displayName));
                    }
                };
                actions.Children.Add(locateBtn);

                if (!string.IsNullOrWhiteSpace(customExePath))
                {
                    var clearExeBtn = new Button
                    {
                        Padding = new Thickness(9, 5, 9, 5),
                        CornerRadius = new CornerRadius(6),
                        Content = new TextBlock
                        {
                            Text = Loc.T("comp.btn_clear_exe"),
                            FontSize = 11.5,
                            TextLineBounds = TextLineBounds.Tight
                        }
                    };
                    clearExeBtn.Click += (_, _) =>
                    {
                        _store.SetCustomLaunchPath(id, null);
                        RenderComponentsList();
                        ShowToast(Loc.F("comp.toast_exe_cleared", displayName));
                    };
                    actions.Children.Add(clearExeBtn);
                }
            }

            if (inst.CanRollback && !string.IsNullOrWhiteSpace(inst.PreviousVersion))
            {
                var rbBtn = new Button
                {
                    Padding = new Thickness(9, 5, 9, 5),
                    CornerRadius = new CornerRadius(6),
                    Content = new TextBlock
                    {
                        Text = Loc.F("comp.btn_rollback", inst.PreviousVersion!),
                        FontSize = 11.5,
                        TextLineBounds = TextLineBounds.Tight
                    }
                };
                rbBtn.Click += async (_, _) => await RunRollbackAsync(inst.Kind, inst.Id, displayName);
                actions.Children.Add(rbBtn);
            }

            var armKey = $"{inst.Kind}:{inst.Id}";
            var isArmed = _armedUninstallKey == armKey;
            var rmBtn = new Button
            {
                Padding = new Thickness(9, 5, 9, 5),
                CornerRadius = new CornerRadius(6),
                BorderBrush = isArmed
                    ? new SolidColorBrush(Windows.UI.Color.FromArgb(180, 232, 90, 99))
                    : (Brush)Application.Current.Resources["ControlStrokeColorDefaultBrush"],
                Content = new TextBlock
                {
                    Text = isArmed ? Loc.T("comp.btn_uninstall_confirm") : Loc.T("comp.btn_uninstall"),
                    FontSize = 11.5,
                    TextLineBounds = TextLineBounds.Tight,
                    Foreground = isArmed
                        ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 232, 90, 99))
                        : (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"]
                }
            };
            rmBtn.Click += async (_, _) =>
            {
                if (_armedUninstallKey != armKey)
                {
                    _armedUninstallKey = armKey;
                    var ver = ++_armedUninstallVersion;
                    UpdateRegistryStatusBanner();
                    RenderComponentsList();
                    _ = Task.Delay(5000).ContinueWith(_ => DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_armedUninstallVersion == ver && _armedUninstallKey == armKey)
                        {
                            _armedUninstallKey = null;
                            if (ComponentsView.Visibility == Visibility.Visible)
                            {
                                UpdateRegistryStatusBanner();
                                RenderComponentsList();
                            }
                        }
                    }));
                    return;
                }
                _armedUninstallKey = null;
                UpdateRegistryStatusBanner();
                await RunUninstallAsync(inst.Kind, inst.Id, displayName);
            };
            actions.Children.Add(rmBtn);
        }

        var docKey = $"{_activeCompKind}:{id}";
        var (guideText, limitsText) = ResolveComponentDocs(_activeCompKind, id, inst, rem);
        var hasDocs = !string.IsNullOrWhiteSpace(guideText) || !string.IsNullOrWhiteSpace(limitsText);
        if (hasDocs)
        {
            var expanded = _expandedCompDocs.Contains(docKey);
            var guideBtn = new Button
            {
                Padding = new Thickness(9, 5, 9, 5),
                CornerRadius = new CornerRadius(6),
                Content = new TextBlock
                {
                    Text = expanded ? Loc.T("comp.btn_guide_hide") : Loc.T("comp.btn_guide"),
                    FontSize = 11.5,
                    TextLineBounds = TextLineBounds.Tight
                }
            };
            guideBtn.Click += (_, _) =>
            {
                if (!_expandedCompDocs.Add(docKey)) _expandedCompDocs.Remove(docKey);
                RenderComponentsList();
            };
            actions.Children.Add(guideBtn);
        }

        if (actions.Children.Count > 0)
        {
            body.Children.Add(actions);
        }

        if (hasDocs && _expandedCompDocs.Contains(docKey))
        {
            body.Children.Add(BuildComponentDocsPanel(guideText, limitsText));
        }

        return new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
            Padding = new Thickness(12, 10, 12, 10),
            Child = body
        };
    }

    private static (string? Guide, string? Limitations) ResolveComponentDocs(
        string kind,
        string id,
        InstalledComponentDto? inst,
        RegistryComponentDto? rem)
    {
        Dictionary<string, string>? guideMap = null;
        Dictionary<string, string>? limitsMap = null;

        if (string.Equals(kind, "agent-adapter", StringComparison.OrdinalIgnoreCase))
        {
            var ag = ComponentRegistry.GetAgent(id);
            guideMap = ag?.Manifest.UsageGuide;
            limitsMap = ag?.Manifest.Limitations;
        }

        if ((guideMap is null || guideMap.Count == 0) && (limitsMap is null || limitsMap.Count == 0)
            && inst is not null && !string.IsNullOrWhiteSpace(inst.InstallDir))
        {
            try
            {
                var manifestPath = Path.Combine(inst.InstallDir, "manifest.json");
                if (File.Exists(manifestPath))
                {
                    var m = System.Text.Json.JsonSerializer.Deserialize<ComponentManifestDto>(File.ReadAllText(manifestPath));
                    if (m is not null)
                    {
                        guideMap ??= m.UsageGuide;
                        limitsMap ??= m.Limitations;
                    }
                }
            }
            catch { }
        }

        if (guideMap is null || guideMap.Count == 0) guideMap = rem?.UsageGuide;
        if (limitsMap is null || limitsMap.Count == 0) limitsMap = rem?.Limitations;

        var guide = PickLocalizedText(guideMap);
        var limits = PickLocalizedText(limitsMap);

        if (string.IsNullOrWhiteSpace(guide) && string.IsNullOrWhiteSpace(limits)
            && string.Equals(kind, "locale-pack", StringComparison.OrdinalIgnoreCase))
        {
            guide = Loc.T("comp.locale_default_guide");
            limits = Loc.T("comp.locale_default_limits");
        }
        return (guide, limits);
    }

    private static string? PickLocalizedText(Dictionary<string, string>? map)
    {
        if (map is null || map.Count == 0) return null;
        var active = Loc.ActiveLocale;
        if (map.TryGetValue(active, out var exact) && !string.IsNullOrWhiteSpace(exact))
            return exact.Trim();
        var langPrefix = active.Split('-', '_')[0];
        foreach (var kv in map)
        {
            if (kv.Key.StartsWith(langPrefix, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value))
                return kv.Value.Trim();
        }
        if (map.TryGetValue("en-US", out var en) && !string.IsNullOrWhiteSpace(en))
            return en.Trim();
        if (map.TryGetValue("zh-CN", out var zh) && !string.IsNullOrWhiteSpace(zh))
            return zh.Trim();
        return map.Values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
    }

    private static UIElement BuildComponentDocsPanel(string? guideText, string? limitsText)
    {
        var stack = new StackPanel { Spacing = 8 };
        if (!string.IsNullOrWhiteSpace(guideText))
        {
            var gStack = new StackPanel { Spacing = 3 };
            var gHead = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            gHead.Children.Add(new FontIcon
            {
                Glyph = "\uE946",
                FontSize = 11,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 96, 180, 255)),
                VerticalAlignment = VerticalAlignment.Center
            });
            gHead.Children.Add(new TextBlock
            {
                Text = Loc.T("comp.guide_title"),
                FontSize = 11.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
            gStack.Children.Add(gHead);
            gStack.Children.Add(new TextBlock
            {
                Text = guideText,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });
            stack.Children.Add(gStack);
        }

        if (!string.IsNullOrWhiteSpace(limitsText))
        {
            var lStack = new StackPanel { Spacing = 3 };
            var lHead = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            lHead.Children.Add(new FontIcon
            {
                Glyph = "\uE7BA",
                FontSize = 11,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 246, 187, 82)),
                VerticalAlignment = VerticalAlignment.Center
            });
            lHead.Children.Add(new TextBlock
            {
                Text = Loc.T("comp.limits_title"),
                FontSize = 11.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
            lStack.Children.Add(lHead);
            lStack.Children.Add(new TextBlock
            {
                Text = limitsText,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });
            stack.Children.Add(lStack);
        }

        return new Border
        {
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(10, 8, 10, 8),
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"],
            BorderBrush = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1),
            Child = stack
        };
    }

    private string ResolveBridgeDetail(Win32Shell.AgentBridgeStatus bridge)
    {
        if (!bridge.Configured) return bridge.Detail;
        var act = _store.GetAgentLastActivity(bridge.Key);
        if (act.HasValue)
        {
            return Loc.F("probe.recent_event_ago", FormatRelativeTime(act.Value.Utc));
        }
        return bridge.Running
            ? Loc.T("probe.configured_waiting")
            : Loc.T("probe.configured_stopped_hint");
    }

    private (string Label, Windows.UI.Color Color) BridgeBadge(Win32Shell.AgentBridgeStatus bridge)
    {
        var amber = Windows.UI.Color.FromArgb(255, 246, 187, 82);
        if (!bridge.Configured)
        {
            return bridge.BadgeKey is { } key
                ? (Loc.T(key), amber)
                : (Loc.T("badge.not_configured"), amber);
        }
        if (_store.GetAgentLastActivity(bridge.Key) is not null)
        {
            return (Loc.T("badge.active_recent"), Windows.UI.Color.FromArgb(255, 81, 213, 148));
        }
        return bridge.Running
            ? (Loc.T("badge.configured"), Windows.UI.Color.FromArgb(255, 96, 180, 255))
            : (Loc.T("badge.configured_stopped"), Windows.UI.Color.FromArgb(255, 148, 163, 184));
    }

    private (string Label, Windows.UI.Color Color) ResolveComponentBadge(
        bool isAgent,
        string id,
        InstalledComponentDto? inst,
        RegistryComponentDto? rem,
        Win32Shell.AgentBridgeStatus? bridge,
        bool hasUpdate)
    {
        if (inst is null)
            return (Loc.T("comp.badge_not_installed"), Windows.UI.Color.FromArgb(255, 148, 163, 184));
        if (isAgent && !inst.Enabled)
            return (Loc.T("badge.disabled"), Windows.UI.Color.FromArgb(255, 246, 187, 82));
        if (isAgent && bridge is { Configured: false }) return BridgeBadge(bridge);
        if (hasUpdate && rem is not null)
            return (Loc.F("comp.badge_update", rem.Version), Windows.UI.Color.FromArgb(255, 246, 187, 82));
        if (!isAgent)
        {
            if (_activeCompKind == "locale-pack")
            {
                var isCurrent = string.Equals(_store.LanguageMode, id, StringComparison.OrdinalIgnoreCase);
                return isCurrent
                    ? (Loc.T("comp.badge_active_locale"), Windows.UI.Color.FromArgb(255, 81, 213, 148))
                    : (Loc.T("comp.badge_installed"), Windows.UI.Color.FromArgb(255, 96, 180, 255));
            }
            if (_activeCompKind == "theme-pack")
            {
                var isActive = string.Equals(_store.ActiveThemePackId, id, StringComparison.OrdinalIgnoreCase);
                return isActive
                    ? (Loc.T("comp.badge_active_theme"), Windows.UI.Color.FromArgb(255, 81, 213, 148))
                    : (Loc.T("comp.badge_installed"), Windows.UI.Color.FromArgb(255, 96, 180, 255));
            }
            return (Loc.T("comp.badge_installed"), Windows.UI.Color.FromArgb(255, 96, 180, 255));
        }
        if (bridge is not null)
        {
            return BridgeBadge(bridge);
        }
        return (Loc.T("comp.badge_installed"), Windows.UI.Color.FromArgb(255, 81, 213, 148));
    }

    private async Task RunRegistryInstallAsync(RegistryComponentDto entry)
    {
        if (_compBusy) return;
        _compBusy = true;
        CompCheckUpdatesBtn.IsEnabled = false;
        CompImportBtn.IsEnabled = false;
        CompUpdateAllBtn.IsEnabled = false;
        var label = LocalizedComponentName(entry.Id, entry.DisplayName);
        ShowCompProgress(Loc.F("comp.progress_single", label, entry.Version));
        try
        {
            var res = await ComponentManagerClient.InstallFromRegistryAsync(entry, _cachedRegistrySource);
            if (res.Ok)
            {
                ComponentRegistry.Reload();
                var notice = PickLocalizedNotice(res.PostInstallNotice);
                ShowToast(!string.IsNullOrWhiteSpace(notice)
                    ? notice!
                    : Loc.F("comp.toast_installed", label, entry.Version));
                await ReloadComponentsCoreAsync(fetchRegistry: false, notifyUser: false);
                RefreshSettingsView(probeAgents: true);
                RefreshUi();
            }
            else
            {
                ShowToast(Loc.F("comp.toast_install_failed", res.Message));
            }
        }
        catch (Exception ex)
        {
            ShowToast(Loc.F("comp.toast_install_failed", ex.Message));
        }
        finally
        {
            HideCompProgress();
            _compBusy = false;
            CompCheckUpdatesBtn.IsEnabled = true;
            CompImportBtn.IsEnabled = true;
            UpdateUpdateAllButton();
        }
    }

    private async Task RunRollbackAsync(string kind, string id, string displayName)
    {
        if (_compBusy) return;
        _compBusy = true;
        CompCheckUpdatesBtn.IsEnabled = false;
        CompImportBtn.IsEnabled = false;
        try
        {
            var res = await ComponentManagerClient.RollbackComponentAsync(kind, id);
            if (res.Ok)
            {
                ComponentRegistry.Reload();
                if (kind == "locale-pack") Loc.SetLanguage(_store.LanguageMode, forceReload: true);
                ApplyLocalization(force: true);
                ShowToast(Loc.F("comp.toast_rolled_back", displayName));
                await ReloadComponentsCoreAsync(fetchRegistry: false, notifyUser: false);
                RefreshSettingsView();
                RefreshUi();
            }
            else
            {
                ShowToast(Loc.F("comp.toast_rollback_failed", res.Message));
            }
        }
        catch (Exception ex)
        {
            ShowToast(Loc.F("comp.toast_rollback_failed", ex.Message));
        }
        finally
        {
            _compBusy = false;
            CompCheckUpdatesBtn.IsEnabled = true;
            CompImportBtn.IsEnabled = true;
        }
    }

    private async Task RunUninstallAsync(string kind, string id, string displayName)
    {
        if (_compBusy) return;
        _compBusy = true;
        CompCheckUpdatesBtn.IsEnabled = false;
        CompImportBtn.IsEnabled = false;
        try
        {
            var res = await ComponentManagerClient.UninstallComponentAsync(kind, id);
            if (res.Ok)
            {
                ComponentRegistry.Reload();
                if (kind == "locale-pack" && string.Equals(_store.LanguageMode, id, StringComparison.OrdinalIgnoreCase))
                {
                    _store.SetLanguageMode("system");
                    ApplyLocalization(force: true);
                }
                ShowToast(Loc.F("comp.toast_uninstalled", displayName));
                await ReloadComponentsCoreAsync(fetchRegistry: false, notifyUser: false);
                RefreshSettingsView();
                RefreshUi();
            }
            else
            {
                ShowToast(Loc.F("comp.toast_uninstall_failed", res.Message));
            }
        }
        catch (Exception ex)
        {
            ShowToast(Loc.F("comp.toast_uninstall_failed", ex.Message));
        }
        finally
        {
            _compBusy = false;
            CompCheckUpdatesBtn.IsEnabled = true;
            CompImportBtn.IsEnabled = true;
        }
    }

    private static string? PickLocalizedNotice(Dictionary<string, string>? notices)
    {
        if (notices is null || notices.Count == 0) return null;
        if (notices.TryGetValue(Loc.ActiveLocale, out var exact) && !string.IsNullOrWhiteSpace(exact)) return exact;
        if (notices.TryGetValue("en-US", out var en) && !string.IsNullOrWhiteSpace(en)) return en;
        return notices.Values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
    }
}
