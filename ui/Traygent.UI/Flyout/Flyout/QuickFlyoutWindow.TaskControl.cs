using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Traygent.UI.Ipc;
using Traygent.UI.Localization;
using Traygent.UI.Protocol;

namespace Traygent.UI.Flyout;

public sealed partial class QuickFlyoutWindow
{
    private bool _stopping;

    private Button StopButton(SessionViewDto target)
    {
        var button = new Button
        {
            Content = Loc.T("task.stop"), HorizontalAlignment = HorizontalAlignment.Right,
            FontSize = 12, Padding = new Thickness(10, 3, 10, 3),
            Style = (Style)Application.Current.Resources["DangerSoftButtonStyle"]
        };
        button.Click += async (_, _) =>
        {
            if (_stopping || _dialogOpen) return;
            _stopping = true;
            var epoch = _store.HubEpoch;
            try
            {
                bool canSend = epoch != "demo-epoch" && _store.IsConnected &&
                    Guid.TryParseExact(target.TurnId, "D", out _) &&
                    target.Agent is "codex" or "antigravity" or "deepseek_harness";
                var outcome = await ConfirmTaskAsync(target, canSend, false);
                if (outcome == ContentDialogResult.None) return;
                if (!_store.IsCurrentTask(target, epoch)) { ShowToast(Loc.T("task.changed")); return; }
                if (canSend && outcome == ContentDialogResult.Primary)
                {
                    ShowToast(Loc.T("task.sending"));
                    bool requested = await TaskControl.RequestAsync(target);
                    if (requested) { ShowToast(Loc.T("task.requested")); return; }
                    if (!_store.FlyoutVisible || !_store.IsCurrentTask(target, epoch))
                    {
                        ShowToast(Loc.T("task.changed"));
                        return;
                    }
                    outcome = await ConfirmTaskAsync(target, false, true);
                }
                if (outcome == ContentDialogResult.Secondary)
                    ShowToast(Loc.T(_store.DismissTask(target, epoch) ? "task.hidden" : "task.changed"));
            }
            catch (Exception) { ShowToast(Loc.T("task.failed")); }
            finally { _stopping = false; }
        };
        return button;
    }

    private async Task<ContentDialogResult> ConfirmTaskAsync(SessionViewDto task, bool canSend, bool failed)
    {
        var label = AgentDisplayName(task.Agent) + " · " +
            (_store.PrivacyMode ? "…" + task.SessionId[^Math.Min(6,task.SessionId.Length)..] : task.SessionId);
        var detail = canSend ? Loc.T(task.Agent == "antigravity" ? "task.boundary" : "task.confirm")
            : Loc.T(failed ? "task.failed" : "task.unavailable");
        var dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot, RequestedTheme = ThemeHost.ActualTheme,
            Title = Loc.T("task.stop"),
            Content = new TextBlock { Text = label + "\n\n" + detail + "\n\n" + Loc.T("task.explain"),
                TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = canSend ? Loc.T("task.send") : "",
            SecondaryButtonText = Loc.T("task.clear"), CloseButtonText = Loc.T("task.back"),
            DefaultButton = ContentDialogButton.Close
        };
        _dialogOpen = _store.IsModalDialogOpen = true;
        try { return await dialog.ShowAsync(); }
        finally { _dialogOpen = _store.IsModalDialogOpen = false; }
    }
}
