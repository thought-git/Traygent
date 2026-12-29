using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Traygent.UI.Interop;
using Traygent.UI.Localization;
using Windows.ApplicationModel.DataTransfer;

namespace Traygent.UI.Flyout;

public sealed partial class QuickFlyoutWindow
{
    private bool _diagBusy;
    private string? _diagFilterAgentId;
    private string _diagReturnTo = "components";
    private double _diagReturnScrollOffset;
    private List<BridgeProbe.AgentDiagnosticReport> _lastDiagReports = [];

    private void ApplyDiagnosticsLocalization()
    {
        DiagHeaderLabel.Text = Loc.T("diag.header");
        DiagBackLabel.Text = Loc.T("common.back");
        DiagRerunLabel.Text = Loc.T("diag.btn_rerun");
        DiagCopyLabel.Text = Loc.T("diag.btn_copy_summary");
        DiagReadOnlyNote.Text = Loc.T("diag.readonly_note");
    }

    private void OpenDiagnosticsAll_Click(object sender, RoutedEventArgs e)
        => ShowDiagnosticsSubView(returnTo: "components", filterAgentId: null);

    private void BackFromDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        if (_diagReturnTo == "settings")
        {
            ShowSettingsSubView(preserveScrollOffset: _diagReturnScrollOffset);
        }
        else
        {
            ShowComponentsSubView(returnToMain: _componentsReturnToMain, preserveScrollOffset: _diagReturnScrollOffset);
        }
    }

    private void ShowDiagnosticsSubView(string returnTo, string? filterAgentId)
    {
        DisarmClearHistory();
        _diagReturnTo = returnTo;
        _diagFilterAgentId = string.IsNullOrWhiteSpace(filterAgentId) ? null : filterAgentId;
        _diagReturnScrollOffset = returnTo == "settings"
            ? SettingsScrollViewer.VerticalOffset
            : ComponentsScrollViewer.VerticalOffset;

        MainView.Visibility = Visibility.Collapsed;
        ReviewView.Visibility = Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Collapsed;
        SettingsView.Visibility = Visibility.Collapsed;
        AlertSettingsView.Visibility = Visibility.Collapsed;
        ComponentsView.Visibility = Visibility.Collapsed;
        AppearanceView.Visibility = Visibility.Collapsed;
        ColorPickerView.Visibility = Visibility.Collapsed;
        NoticeView.Visibility = Visibility.Collapsed;
        DiagnosticsView.Visibility = Visibility.Visible;

        ApplyDiagnosticsLocalization();
        DiagScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
        _ = RunDiagnosticsAsync();
    }

    private async void DiagRerun_Click(object sender, RoutedEventArgs e)
    {
        await RunDiagnosticsAsync();
    }

    private void DiagCopySummary_Click(object sender, RoutedEventArgs e)
    {
        if (_lastDiagReports.Count == 0)
        {
            ShowToast(Loc.T("diag.toast_no_data"));
            return;
        }
        try
        {
            var text = BridgeProbe.BuildRedactedSummary("1.0.4", _lastDiagReports, Loc.T,
                (key, arg) => Loc.F(key, arg), report => ResolveDiagOverallBadge(report).Label);
            var dp = new DataPackage();
            dp.SetText(text);
            Clipboard.SetContent(dp);
            Clipboard.Flush();
            ShowToast(Loc.T("diag.toast_copied"));
        }
        catch (Exception ex)
        {
            ShowToast(Loc.F("diag.toast_copy_failed", ex.Message));
        }
    }

    private async Task RunDiagnosticsAsync()
    {
        if (_diagBusy) return;
        _diagBusy = true;
        DiagRerunBtn.IsEnabled = false;
        DiagCopyBtn.IsEnabled = false;
        DiagStatusText.Text = Loc.T("diag.running");
        DiagPanel.Children.Clear();
        try
        {
            var activities = _store.GetAgentLastActivitiesSnapshot();
            var filter = _diagFilterAgentId;
            var reports = await Task.Run(() => Win32Shell.RunDiagnosticsFast(activities, filter));
            _lastDiagReports = reports;
            RenderDiagnosticsReports(reports);
            var issueCount = reports.Sum(r => r.Checks.Count(c => c.Status == BridgeProbe.DiagnosticStatus.ActionNeeded));
            DiagStatusText.Text = issueCount == 0
                ? Loc.F("diag.summary_ok", reports.Count)
                : Loc.F("diag.summary_issues", reports.Count, issueCount);
        }
        catch (Exception ex)
        {
            DiagStatusText.Text = Loc.F("diag.failed", ex.Message);
        }
        finally
        {
            _diagBusy = false;
            DiagRerunBtn.IsEnabled = true;
            DiagCopyBtn.IsEnabled = _lastDiagReports.Count > 0;
        }
    }

    private void RenderDiagnosticsReports(IReadOnlyList<BridgeProbe.AgentDiagnosticReport> reports)
    {
        DiagPanel.Children.Clear();
        if (reports.Count == 0)
        {
            DiagPanel.Children.Add(new TextBlock
            {
                Text = Loc.T("diag.empty"),
                FontSize = 12,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(12, 28, 12, 12),
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });
            return;
        }

        foreach (var r in reports)
        {
            var cardBody = new StackPanel { Spacing = 8 };

            // Header: Agent dot + Name + Version + Overall badge
            var header = new Grid { ColumnSpacing = 8 };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse
            {
                Width = 8,
                Height = 8,
                Fill = new SolidColorBrush(AgentBrandColor(r.AgentId)),
                VerticalAlignment = VerticalAlignment.Center
            });
            left.Children.Add(new TextBlock
            {
                Text = r.DisplayName,
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
            left.Children.Add(new TextBlock
            {
                Text = $"v{r.ComponentVersion}",
                FontSize = 10.5,
                Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"],
                VerticalAlignment = VerticalAlignment.Center
            });
            header.Children.Add(left);

            var (ovLabel, ovColor) = ResolveDiagOverallBadge(r);
            var ovBadge = BuildStatusBadge(ovLabel, ovColor);
            Grid.SetColumn(ovBadge, 1);
            header.Children.Add(ovBadge);
            cardBody.Children.Add(header);

            // Check items
            foreach (var chk in r.Checks)
            {
                var (glyph, color, statusText) = chk.Status switch
                {
                    BridgeProbe.DiagnosticStatus.Pass => ("\uE73E", Windows.UI.Color.FromArgb(255, 81, 213, 148), Loc.T("diag.st_pass")),
                    BridgeProbe.DiagnosticStatus.ActionNeeded => ("\uE7BA", Windows.UI.Color.FromArgb(255, 232, 90, 99), Loc.T("diag.st_action")),
                    BridgeProbe.DiagnosticStatus.Warn => ("\uE946", Windows.UI.Color.FromArgb(255, 246, 187, 82), Loc.T("diag.st_warn")),
                    _ => ("\uE897", Windows.UI.Color.FromArgb(255, 148, 163, 184), Loc.T("diag.st_unknown"))
                };

                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                row.Children.Add(new FontIcon
                {
                    Glyph = glyph,
                    FontSize = 12,
                    Foreground = new SolidColorBrush(color),
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 2, 0, 0)
                });

                var detailStack = new StackPanel { Spacing = 2 };
                detailStack.Children.Add(new TextBlock
                {
                    Text = Loc.T(chk.TitleKey),
                    FontSize = 12,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                });

                var detailText = chk.Id == "recent_event" && r.LastEventUtc.HasValue
                    ? Loc.F("diag.detail_event_recent_ago", FormatRelativeTime(r.LastEventUtc.Value))
                    : (string.IsNullOrWhiteSpace(chk.DetailArg)
                        ? Loc.T(chk.DetailKey)
                        : Loc.F(chk.DetailKey, chk.DetailArg!));
                detailStack.Children.Add(new TextBlock
                {
                    Text = detailText,
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
                });

                if (!string.IsNullOrWhiteSpace(chk.ActionHintKey))
                {
                    detailStack.Children.Add(new TextBlock
                    {
                        Text = Loc.T(chk.ActionHintKey!),
                        FontSize = 11,
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = new SolidColorBrush(color)
                    });
                }

                Grid.SetColumn(detailStack, 1);
                row.Children.Add(detailStack);

                var stLabel = new TextBlock
                {
                    Text = statusText,
                    FontSize = 10.5,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(color),
                    VerticalAlignment = VerticalAlignment.Top
                };
                Grid.SetColumn(stLabel, 2);
                row.Children.Add(stLabel);

                cardBody.Children.Add(row);
            }

            DiagPanel.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                Padding = new Thickness(12, 10, 12, 10),
                Child = cardBody
            });
        }
    }

    private static (string Label, Windows.UI.Color Color) ResolveDiagOverallBadge(BridgeProbe.AgentDiagnosticReport r)
    {
        var amber = Windows.UI.Color.FromArgb(255, 246, 187, 82);
        var green = Windows.UI.Color.FromArgb(255, 81, 213, 148);
        var blue = Windows.UI.Color.FromArgb(255, 96, 180, 255);
        var slate = Windows.UI.Color.FromArgb(255, 148, 163, 184);

        return r.OverallState switch
        {
            "review" => (Loc.T("badge.review"), amber),
            "disabled" => (Loc.T("badge.disabled"), amber),
            "missing" => (Loc.T("badge.not_configured"), amber),
            "unavailable" or "unknown" => (Loc.T("badge.unverified"), amber),
            "configured" when r.LastEventUtc.HasValue => (Loc.T("badge.active_recent"), green),
            "configured" when r.HostRunning => (Loc.T("badge.configured"), blue),
            "configured" => (Loc.T("badge.configured_stopped"), slate),
            _ => (Loc.T("badge.unverified"), amber)
        };
    }

    internal static string FormatRelativeTime(DateTimeOffset utcTime)
    {
        var diff = DateTimeOffset.UtcNow - utcTime;
        if (diff.TotalSeconds < 60) return Loc.T("time.just_now");
        if (diff.TotalMinutes < 60) return Loc.F("time.minutes_ago", Math.Max(1, (int)diff.TotalMinutes));
        if (diff.TotalHours < 24) return Loc.F("time.hours_ago", Math.Max(1, (int)diff.TotalHours));
        return Loc.F("time.days_ago", Math.Max(1, (int)diff.TotalDays));
    }
}
