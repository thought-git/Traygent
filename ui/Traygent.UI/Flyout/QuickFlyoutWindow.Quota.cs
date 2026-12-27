using Traygent.UI.State;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Traygent.UI.Localization;

namespace Traygent.UI.Flyout;

public sealed partial class QuickFlyoutWindow
{
    private void QuotaToggle_Click(object sender, RoutedEventArgs e) => RefreshQuotaPanel();
    private void RefreshQuotaPanel()
    {
        var reading = _store.Quotas.Latest;
        var expanded = QuotaToggle.IsChecked == true;
        QuotaDetails.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        QuotaPanel.Visibility = reading != null || _store.Sessions.Any(s => s.Agent == "codex" &&
            s.SessionOrigin != "internal_maintenance" && s.Quota == null)
            ? Visibility.Visible : Visibility.Collapsed;
        QuotaToggle.IsEnabled = reading != null;
        if (reading == null)
        {
            QuotaTitle.Text = Loc.T("quota.waiting");
            QuotaDetails.Visibility = Visibility.Collapsed;
            ToolTipService.SetToolTip(QuotaToggle, null);
            return;
        }
        var q = reading.Quota;
        var now = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var shortPct = QuotaBook.Valid(q.FiveHourRemainingPct, q.FiveHourResetsAt, now);
        var week = QuotaBook.Valid(q.WeeklyRemainingPct, q.WeeklyResetsAt, now);
        var agent = AgentDisplayName(reading.Source.Agent);
        string Pct(int? p) => p.HasValue ? $"{p}%" : "—";
        var origin = reading.Time == null ? Loc.T("panel.unknown") : Loc.T("panel.latest");
        var marker = !_store.IsConnected ? Loc.T("status.offline") : origin;
        var values = shortPct == null && week == null ? Loc.T("quota.awaiting_refresh")
            : $"5h {Pct(shortPct)}   {Loc.T("panel.week")} {Pct(week)}";
        QuotaTitle.Text = $"{(expanded ? "▴" : "▾")}  {agent}  ·  {values}  ·  {marker}";
        var when = reading.Time?.ToLocalTime().ToString("MM-dd HH:mm:ss") ?? Loc.T("panel.unknown");
        var source = reading.Source;
        var sourceLabel = _store.PrivacyMode ? agent :
            $"{agent} · {source.ProjectLabel} #{source.SessionId[^Math.Min(6, source.SessionId.Length)..]}";
        ToolTipService.SetToolTip(QuotaToggle, $"{sourceLabel} · {when}");
        if (!expanded) return;
        QuotaBars.Children.Clear();
        var hints = new List<string>();
        if (shortPct is int p) QuotaBars.Children.Add(BuildQuotaBarLine(Loc.T("quota.bar_5h"), p, q.FiveHourResetsAt, hints));
        if (week is int w) QuotaBars.Children.Add(BuildQuotaBarLine(Loc.T("quota.bar_7d"), w, q.WeeklyResetsAt, hints));
        var trends = _store.Insights.Trends(reading.Source, now);
        var notes = new List<string> { $"{sourceLabel} · {when}" };
        if (shortPct.HasValue && trends.Short != null) notes.Add(Loc.F("activity.short", trends.Short));
        if (week.HasValue && trends.Week != null) notes.Add(Loc.F("activity.week", trends.Week));
        notes.Add(Loc.T("panel.note"));
        QuotaFootnote.Text = string.Join("\n", notes);
        ToolTipService.SetToolTip(QuotaBars, string.Join("\n", hints));
    }
}
