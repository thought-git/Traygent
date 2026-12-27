using Traygent.UI.Localization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Traygent.UI.Protocol;

namespace Traygent.UI.Flyout;

public sealed partial class QuickFlyoutWindow
{
    internal void ShowPreview()
    {
        Title = "Traygent · " + Loc.T("preview.title");
        _appWindow.Resize(new Windows.Graphics.SizeInt32(540, 810));
        SettingsButton.Visibility = Visibility.Collapsed;
        SoundPanelToggle.IsEnabled = DndToggle.IsEnabled = false;
        ScenarioPicker.Visibility = Visibility.Visible;
        ScenarioPicker.ItemsSource = new[] { "normal", "low", "expired", "offline", "empty" }.Select(key => Loc.T("preview." + key)).ToList();
        ScenarioPicker.SelectedIndex = 0;
        ScenarioPicker.SelectionChanged += (_, _) => PreviewScenario(ScenarioPicker.SelectedIndex);
        _store.FlyoutVisible = true;
        PreviewScenario(0);
        Activate();
    }

    private void PreviewScenario(int mode)
    {
        LowQuotaFilter.IsChecked = false;
        SessionSearch.Text = "";
        if (ProjectFilter.SelectedIndex > 0) ProjectFilter.SelectedIndex = 0;
        var epoch = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        SessionViewDto Sample(string project, int pct, int minutes, string state = "running")
        {
            var t = now.AddMinutes(-minutes);
            return new SessionViewDto
            {
                Agent = "codex", SessionId = "preview-" + project, ProjectLabel = project, TurnId = "sample",
                State = state, UpdatedTickMs = (ulong)Math.Max(1, Environment.TickCount64 - minutes * 60000L),
                LastActivitySummary = state == "idle" ? "i18n:status.completed" : "i18n:activity.command",
                Quota = mode == 4 ? null : new QuotaSnapshotDto {
                    Kind = "subscription", SampledAt = t.ToString("O"), FiveHourRemainingPct = pct,
                    WeeklyRemainingPct = 82, TurnTotalTokens = 3200,
                    FiveHourResetsAt = (ulong)now.AddMinutes(mode == 2 ? -1 : 127).ToUnixTimeSeconds(),
                    WeeklyResetsAt = (ulong)now.AddDays(mode == 2 ? -1 : 3).ToUnixTimeSeconds()
                }
            };
        }
        _store.SetConnected(true);
        _store.ApplySnapshot(new UiSnapshotDto { HubEpoch = epoch, Sessions =
            [Sample("AgentDock", 80, 15), Sample("Traygent", 72, 12), Sample("QMusicLite", 90, 40, "idle")] });
        foreach (var sample in new[] { Sample("AgentDock", 80, 15), Sample("AgentDock", 76, 6),
                     Sample("AgentDock", mode == 1 ? 9 : 68, 0) })
            _store.ApplySessionUpdated(new SessionUpdatedDto { HubEpoch = epoch, Session = sample });
        if (mode == 3) _store.SetConnected(false);
        RefreshUi();
    }
}
