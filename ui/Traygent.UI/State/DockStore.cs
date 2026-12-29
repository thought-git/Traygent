using System.Text.Json;
using Traygent.UI.Components;
using Traygent.UI.Interop;
using Traygent.UI.Localization;
using Traygent.UI.Protocol;

namespace Traygent.UI.State;

public enum AgentVisualState
{
    Idle,
    Running,
    DoneUnread,
    Error,
    Pending
}

public enum FlashKind
{
    None,
    Pending,
    Done,
    Error
}

public sealed record AgentCapsuleSummary(
    string AgentKey,
    string DisplayName,
    AgentVisualState State,
    int PendingCount,
    int UnreadDone,
    int UnreadErrors,
    int RunningCount,
    FlashKind ActiveFlash,
    long FlashStartedTickMs);

/// <summary>
/// Single-threaded UI state store (accessed exclusively on the STA UI thread).
/// Separates real protocol state from visual ordering freeze (anti-misclick).
/// </summary>
public sealed class DockStore
{
    public static (string Key, string Name)[] SupportedAgents => ComponentRegistry.GetAgentKeyNames();

    private static string PrefsPath => Path.Combine(ComponentRegistry.ResolveDataRoot(), "ui-prefs.json");
    private static string CustomFontsDir => Path.Combine(ComponentRegistry.ResolveDataRoot(), "fonts");

    public sealed class AgentAlertRuleDto
    {
        public bool NotifyAction { get; set; } = true;
        public bool NotifyDone { get; set; } = true;
        public bool SoundAction { get; set; } = true;
        public bool SoundDone { get; set; } = false;
    }

    public sealed class CustomAppearanceDto
    {
        public string? FlyoutBackground { get; set; }
        public string? AccentColor { get; set; }
        public string? TextPrimaryColor { get; set; }
        public string? TextSecondaryColor { get; set; }
        public string? BackgroundImagePath { get; set; }
        public double BackgroundImageOpacity { get; set; } = 0.25;
        public string BackgroundImageStretch { get; set; } = "UniformToFill";
        public double BackgroundImageScale { get; set; } = 1.0;
        public double BackgroundImageOffsetX { get; set; } = 0.0;
        public double BackgroundImageOffsetY { get; set; } = 0.0;
    }

    private sealed class UiPrefsDto
    {
        public bool SoundEnabled { get; set; } = true;
        public bool HideTrayIcon { get; set; }
        public bool ShowBackgroundSystemTasks { get; set; }
        public bool AntigravityStrictReview { get; set; }
        public bool SkipHighRiskAck { get; set; }
        public int NoticeAcknowledgedVersion { get; set; }
        public int SoundVolumePercent { get; set; } = 80;
        public string ThemeMode { get; set; } = "system";
        public string BackdropMaterial { get; set; } = "acrylic";
        public string? ActiveThemePackId { get; set; }
        public CustomAppearanceDto? CustomAppearance { get; set; }
        public string LanguageMode { get; set; } = "system";
        public string FontPreset { get; set; } = "noto_soft";
        public string CapsuleDisplayMode { get; set; } = "auto";
        public string? CustomFontPath { get; set; }
        public string? CustomFontName { get; set; }
        public List<string>? AgentOrder { get; set; }
        public Dictionary<string, AgentAlertRuleDto>? AlertRules { get; set; }
        public Dictionary<string, string>? CustomLaunchPaths { get; set; }
    }

    public bool IsConnected { get; private set; }
    public string HubEpoch { get; private set; } = string.Empty;
    public ulong PolicyRevision { get; private set; } = 1;
    public bool DoNotDisturb { get; set; }
    public bool SoundEnabled { get; private set; } = true;
    public bool HideTrayIcon { get; private set; }
    public bool ShowBackgroundSystemTasks { get; private set; }
    public bool AntigravityStrictReview { get; private set; }
    public bool SkipHighRiskAck { get; private set; }
    public const int CurrentNoticeVersion = 1;
    public int NoticeAcknowledgedVersion { get; private set; }
    public bool NeedsFirstRunNotice => NoticeAcknowledgedVersion < CurrentNoticeVersion;
    public int SoundVolumePercent { get; private set; } = 80;
    public string ThemeMode { get; private set; } = "system";
    public string BackdropMaterial { get; private set; } = "acrylic";
    public string? ActiveThemePackId { get; private set; }
    public CustomAppearanceDto CustomAppearance { get; private set; } = new();
    public int AppearanceRevision { get; private set; }
    public string LanguageMode { get; private set; } = "system";
    public string FontPreset { get; private set; } = "noto_soft";
    public string CapsuleDisplayMode { get; private set; } = "auto";
    public string? CustomFontPath { get; private set; }
    public string? CustomFontName { get; private set; }
    internal QuotaBook Quotas { get; } = new();
    internal SessionInsights Insights { get; } = new();
    public bool PrivacyMode { get; set; }
    private bool _flyoutVisible;
    public bool FlyoutVisible
    {
        get => _flyoutVisible;
        set
        {
            if (_flyoutVisible == value) return;
            _flyoutVisible = value;
            StateChanged?.Invoke();
        }
    }
    public bool IsEditingTextInput { get; set; }
    public bool IsModalDialogOpen { get; set; }
    public bool SuppressTaskbarHold => IsEditingTextInput || IsModalDialogOpen;
    public bool ListFrozen { get; private set; }

    private readonly List<(string Key, string Name)> _agentOrder = [];
    private readonly Dictionary<string, AgentAlertRuleDto> _alertRules = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _customLaunchPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ApprovalViewDto> _approvals = new();
    private readonly Dictionary<string, SessionViewDto> _sessions = new();
    private readonly Dictionary<string, (FlashKind Kind, long StartedMs)> _flashes = new();
    private readonly List<ApprovalViewDto> _queuedWhileFrozen = [];
    private readonly HashSet<string> _autoApproveSessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (DateTimeOffset Utc, string Kind)> _agentLastActivity = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _observedTaskStarts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _seenAlertKeys = new(StringComparer.Ordinal);
    private string _activityEpoch = string.Empty;

    public IReadOnlyList<(string Key, string Name)> AgentOrder => _agentOrder;
    public IReadOnlyList<ApprovalViewDto> Approvals => SortApprovals(_approvals.Values.Where(a => !ShouldAutoApproveIncoming(a)));
    public IReadOnlyList<SessionViewDto> Sessions => _sessions.Values.OrderByDescending(s => s.UpdatedTickMs).ToList();
    public int QueuedCount => _queuedWhileFrozen.Count;
    public int TotalWaitingSessions => _sessions.Values.Count(s => !IsBackgroundSystemSession(s) && s.State == "waiting" && s.PendingCount == 0 && !IsSessionWaitingMaskedByAutoApprove(s));
    public int TotalPendingCount => _approvals.Values.Count(a => !ShouldAutoApproveIncoming(a))
                                  + _queuedWhileFrozen.Count(a => !ShouldAutoApproveIncoming(a))
                                  + TotalWaitingSessions;

    public static bool IsBackgroundSystemSession(SessionViewDto s)
        => string.Equals(s.SessionOrigin, "internal_maintenance", StringComparison.OrdinalIgnoreCase);

    public bool IsSessionWaitingMaskedByAutoApprove(SessionViewDto s)
    {
        if (s.State != "waiting" || !IsSessionAutoApproveEnabled(s.Agent, s.SessionId)) return false;
        return !_approvals.Values.Concat(_queuedWhileFrozen).Any(a =>
            !ShouldAutoApproveIncoming(a)
            && string.Equals(a.Agent, s.Agent, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.SessionId, s.SessionId, StringComparison.OrdinalIgnoreCase));
    }

    public event Action? StateChanged;
    public event Action<string, FlashKind>? AttentionTriggered;
    public event Action? AutoMarkReadRequested;
    public event Action<string>? AgentAutoMarkReadRequested;
    public event Action<ApprovalViewDto>? AutoApproveRequested;

    public DockStore()
    {
        _agentOrder.AddRange(SupportedAgents);
        LoadPrefs();
        Loc.SetLanguage(LanguageMode);
        Win32Shell.SetSoundVolume(SoundVolumePercent);
        ComponentRegistry.Changed += SyncAgentsFromRegistry;
    }

    private void SyncAgentsFromRegistry()
    {
        var registered = SupportedAgents;
        var map = registered.ToDictionary(a => a.Key, a => a.Name, StringComparer.OrdinalIgnoreCase);
        var rebuilt = new List<(string Key, string Name)>();
        foreach (var existing in _agentOrder)
        {
            if (map.TryGetValue(existing.Key, out var freshName) && rebuilt.All(x => !x.Key.Equals(existing.Key, StringComparison.OrdinalIgnoreCase)))
            {
                rebuilt.Add((existing.Key, freshName));
            }
        }
        foreach (var item in registered)
        {
            if (rebuilt.All(x => !x.Key.Equals(item.Key, StringComparison.OrdinalIgnoreCase)))
            {
                rebuilt.Add(item);
            }
        }
        _agentOrder.Clear();
        _agentOrder.AddRange(rebuilt);
        StateChanged?.Invoke();
    }

    private void EnsureAgentKnown(string agentKey)
    {
        if (string.IsNullOrWhiteSpace(agentKey)) return;
        if (_agentOrder.Any(a => string.Equals(a.Key, agentKey, StringComparison.OrdinalIgnoreCase))) return;
        _agentOrder.Add((agentKey, ComponentRegistry.GetAgentDisplayName(agentKey)));
    }

    public void SetSoundEnabled(bool enabled)
    {
        SoundEnabled = enabled;
        SavePrefs();
        StateChanged?.Invoke();
    }

    public string? GetCustomLaunchPath(string agentKey)
    {
        if (string.IsNullOrWhiteSpace(agentKey)) return null;
        return _customLaunchPaths.TryGetValue(agentKey, out var path) && !string.IsNullOrWhiteSpace(path)
            ? path
            : null;
    }

    public void SetCustomLaunchPath(string agentKey, string? path)
    {
        if (string.IsNullOrWhiteSpace(agentKey)) return;
        var trimmed = path?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            if (!_customLaunchPaths.Remove(agentKey)) return;
        }
        else
        {
            if (_customLaunchPaths.TryGetValue(agentKey, out var existing)
                && string.Equals(existing, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            _customLaunchPaths[agentKey] = trimmed;
        }
        SavePrefs();
        StateChanged?.Invoke();
    }

    public void SetActiveThemePack(string? themePackId)
    {
        var normalized = string.IsNullOrWhiteSpace(themePackId) ? null : themePackId.Trim();
        if (string.Equals(ActiveThemePackId, normalized, StringComparison.OrdinalIgnoreCase)) return;
        ActiveThemePackId = normalized;
        AppearanceRevision++;
        SavePrefs();
        StateChanged?.Invoke();
    }

    public void UpdateCustomAppearance(
        string? flyoutBackground = null,
        bool setFlyoutBg = false,
        string? accentColor = null,
        bool setAccent = false,
        string? textPrimaryColor = null,
        bool setTextPrimary = false,
        string? textSecondaryColor = null,
        bool setTextSecondary = false,
        double? imageOpacity = null,
        string? imageStretch = null,
        double? imageScale = null,
        double? imageOffsetX = null,
        double? imageOffsetY = null)
    {
        if (setFlyoutBg) CustomAppearance.FlyoutBackground = string.IsNullOrWhiteSpace(flyoutBackground) ? null : flyoutBackground.Trim();
        if (setAccent) CustomAppearance.AccentColor = string.IsNullOrWhiteSpace(accentColor) ? null : accentColor.Trim();
        if (setTextPrimary) CustomAppearance.TextPrimaryColor = string.IsNullOrWhiteSpace(textPrimaryColor) ? null : textPrimaryColor.Trim();
        if (setTextSecondary) CustomAppearance.TextSecondaryColor = string.IsNullOrWhiteSpace(textSecondaryColor) ? null : textSecondaryColor.Trim();
        if (imageOpacity.HasValue) CustomAppearance.BackgroundImageOpacity = Math.Clamp(imageOpacity.Value, 0.0, 1.0);
        if (!string.IsNullOrWhiteSpace(imageStretch)) CustomAppearance.BackgroundImageStretch = imageStretch.Trim();
        if (imageScale.HasValue) CustomAppearance.BackgroundImageScale = Math.Clamp(imageScale.Value, 1.0, 3.0);
        if (imageOffsetX.HasValue) CustomAppearance.BackgroundImageOffsetX = Math.Clamp(imageOffsetX.Value, -1.0, 1.0);
        if (imageOffsetY.HasValue) CustomAppearance.BackgroundImageOffsetY = Math.Clamp(imageOffsetY.Value, -1.0, 1.0);
        ActiveThemePackId = null;
        AppearanceRevision++;
        SavePrefs();
        StateChanged?.Invoke();
    }

    public (bool Ok, string Message) ImportCustomBackgroundImage(string sourcePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
                return (false, Loc.T("appearance.file_missing"));
            var ext = Path.GetExtension(sourcePath).ToLowerInvariant();
            if (ext is not (".png" or ".jpg" or ".jpeg" or ".webp"))
                return (false, Loc.T("appearance.file_type"));
            var fi = new FileInfo(sourcePath);
            if (fi.Length <= 0 || fi.Length > 8 * 1024 * 1024)
                return (false, Loc.T("appearance.file_size"));

            var dir = Path.Combine(ComponentRegistry.ResolveDataRoot(), "appearance");
            Directory.CreateDirectory(dir);
            var dst = Path.Combine(dir, $"custom-bg-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}{ext}");
            using (var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var outFs = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.Read))
            {
                src.CopyTo(outFs);
            }

            // Best-effort cleanup of previous copied image.
            var old = CustomAppearance.BackgroundImagePath;
            if (!string.IsNullOrWhiteSpace(old) && old.StartsWith(dir, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(old); } catch { }
            }

            CustomAppearance.BackgroundImagePath = dst;
            CustomAppearance.BackgroundImageScale = 1.0;
            CustomAppearance.BackgroundImageOffsetX = 0.0;
            CustomAppearance.BackgroundImageOffsetY = 0.0;
            ActiveThemePackId = null;
            AppearanceRevision++;
            SavePrefs();
            StateChanged?.Invoke();
            return (true, Path.GetFileName(sourcePath));
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public void ClearCustomBackgroundImage()
    {
        CustomAppearance.BackgroundImagePath = null;
        AppearanceRevision++;
        SavePrefs();
        StateChanged?.Invoke();
    }

    public void ResetCustomAppearance()
    {
        ActiveThemePackId = null;
        CustomAppearance = new CustomAppearanceDto();
        AppearanceRevision++;
        SavePrefs();
        StateChanged?.Invoke();
    }

    public void SetHideTrayIcon(bool hide)
    {
        if (HideTrayIcon == hide) return;
        HideTrayIcon = hide;
        SavePrefs();
        StateChanged?.Invoke();
    }

    public void SetShowBackgroundSystemTasks(bool show)
    {
        if (ShowBackgroundSystemTasks == show) return;
        ShowBackgroundSystemTasks = show;
        SavePrefs();
        StateChanged?.Invoke();
    }

    public void SetAntigravityStrictReview(bool strict)
    {
        if (AntigravityStrictReview == strict) return;
        AntigravityStrictReview = strict;
        SavePrefs();
        StateChanged?.Invoke();
    }

    public void SetSkipHighRiskAck(bool skip)
    {
        if (SkipHighRiskAck == skip) return;
        SkipHighRiskAck = skip;
        SavePrefs();
        StateChanged?.Invoke();
    }

    public void AcknowledgeFirstRunNotice()
    {
        if (NoticeAcknowledgedVersion >= CurrentNoticeVersion) return;
        NoticeAcknowledgedVersion = CurrentNoticeVersion;
        SavePrefs();
        StateChanged?.Invoke();
    }

    public static bool CanAutoApprove(ApprovalViewDto ap)
    {
        if (string.Equals(ap.Category, "question", StringComparison.OrdinalIgnoreCase)) return false;
        if (ap.Display.Questions is { Count: > 0 }) return false;
        return ap.AllowedActions.Contains("approve_once", StringComparer.OrdinalIgnoreCase);
    }

    public static string BuildSessionAutoApproveKey(string agent, string sessionId)
        => $"{agent}:{sessionId}";

    public bool IsSessionAutoApproveEnabled(string agent, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(agent) || string.IsNullOrWhiteSpace(sessionId)) return false;
        return _autoApproveSessions.Contains(BuildSessionAutoApproveKey(agent, sessionId));
    }

    /// <summary>
    /// Memory-only per-conversation auto-approval toggle (resets cleanly on restart).
    /// When enabled, returns any currently pending non-question approvable cards in that conversation
    /// so the caller can immediately resolve them.
    /// </summary>
    public List<ApprovalViewDto> SetSessionAutoApprove(string agent, string sessionId, bool enabled)
    {
        var immediate = new List<ApprovalViewDto>();
        if (string.IsNullOrWhiteSpace(agent) || string.IsNullOrWhiteSpace(sessionId)) return immediate;
        var key = BuildSessionAutoApproveKey(agent, sessionId);
        if (!enabled)
        {
            if (_autoApproveSessions.Remove(key))
            {
                StateChanged?.Invoke();
            }
            return immediate;
        }

        _autoApproveSessions.Add(key);
        immediate.AddRange(SortApprovals(_approvals.Values).Where(ap =>
            CanAutoApprove(ap)
            && string.Equals(ap.Agent, agent, StringComparison.OrdinalIgnoreCase)
            && string.Equals(ap.SessionId, sessionId, StringComparison.Ordinal)));
        StateChanged?.Invoke();
        return immediate;
    }

    public bool ShouldAutoApproveIncoming(ApprovalViewDto ap)
        => CanAutoApprove(ap) && IsSessionAutoApproveEnabled(ap.Agent, ap.SessionId);

    public void SetSoundVolume(int percent)
    {
        var clamped = Math.Clamp(percent, 0, 100);
        if (SoundVolumePercent == clamped) return;
        SoundVolumePercent = clamped;
        Win32Shell.SetSoundVolume(clamped);
        SavePrefs();
        StateChanged?.Invoke();
    }

    public void SetThemeMode(string mode)
    {
        var normalized = mode is "light" or "dark" ? mode : "system";
        if (ThemeMode == normalized) return;
        ThemeMode = normalized;
        SavePrefs();
        StateChanged?.Invoke();
    }

    public void SetBackdropMaterial(string material)
    {
        var normalized = string.Equals(material, "mica", StringComparison.OrdinalIgnoreCase) ? "mica" : "acrylic";
        if (string.Equals(BackdropMaterial, normalized, StringComparison.OrdinalIgnoreCase)) return;
        BackdropMaterial = normalized;
        SavePrefs();
        StateChanged?.Invoke();
    }

    public void SetLanguageMode(string mode)
    {
        var normalized = Loc.IsKnownLocale(mode) ? mode : "system";
        if (string.Equals(LanguageMode, normalized, StringComparison.OrdinalIgnoreCase)) return;
        LanguageMode = normalized;
        Loc.SetLanguage(normalized);
        SavePrefs();
        StateChanged?.Invoke();
    }

    public bool ResolveIsDarkFlyout() => ThemeMode switch
    {
        "dark" => true,
        "light" => false,
        _ => !Win32Shell.IsSystemLightApps()
    };

    public void SetFontPreset(string preset)
    {
        var normalized = preset switch
        {
            "custom" when !string.IsNullOrWhiteSpace(CustomFontPath) && File.Exists(CustomFontPath) => "custom",
            "system" => "system",
            _ => "noto_soft"
        };
        if (FontPreset == normalized) return;
        FontPreset = normalized;
        SavePrefs();
        StateChanged?.Invoke();
    }

    public void SetCapsuleDisplayMode(string mode)
    {
        var normalized = mode is "expanded" or "compact" ? mode : "auto";
        if (string.Equals(CapsuleDisplayMode, normalized, StringComparison.OrdinalIgnoreCase)) return;
        CapsuleDisplayMode = normalized;
        SavePrefs();
        StateChanged?.Invoke();
    }

    public (DateTimeOffset Utc, string Kind)? GetAgentLastActivity(string agentKey)
    {
        if (string.IsNullOrWhiteSpace(agentKey)) return null;
        return _agentLastActivity.TryGetValue(agentKey, out var rec) ? rec : null;
    }

    public IReadOnlyDictionary<string, (DateTimeOffset Utc, string Kind)> GetAgentLastActivitiesSnapshot()
        => new Dictionary<string, (DateTimeOffset Utc, string Kind)>(_agentLastActivity, StringComparer.OrdinalIgnoreCase);

    public long? TryGetObservedTaskStartMs(string agent, string sessionId, string? turnId)
    {
        var key = BuildTaskStartKey(agent, sessionId, turnId);
        return _observedTaskStarts.TryGetValue(key, out var tick) ? tick : null;
    }

    private static string BuildTaskStartKey(string agent, string sessionId, string? turnId)
        => $"{agent}:{sessionId}:{turnId ?? ""}";

    private void SyncActivityEpoch(string epoch)
    {
        if (string.IsNullOrWhiteSpace(epoch) || string.Equals(epoch, "demo-epoch", StringComparison.OrdinalIgnoreCase))
            return;
        if (!string.Equals(_activityEpoch, epoch, StringComparison.Ordinal))
        {
            Insights.Clear();
            Quotas.Clear();
            _activityEpoch = epoch;
            _agentLastActivity.Clear();
            _observedTaskStarts.Clear();
            _seenAlertKeys.Clear();
        }
    }

    private void RecordLiveAgentActivity(string agentKey, string kind)
    {
        if (string.IsNullOrWhiteSpace(agentKey)) return;
        if (string.Equals(HubEpoch, "demo-epoch", StringComparison.OrdinalIgnoreCase)) return;
        _agentLastActivity[agentKey] = (DateTimeOffset.UtcNow, kind);
    }

    public (bool Ok, string Message) ImportCustomFont(string sourcePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            {
                return (false, Loc.T("toast.font_missing"));
            }
            var ext = Path.GetExtension(sourcePath).ToLowerInvariant();
            if (ext is not ".ttf" and not ".otf")
            {
                return (false, Loc.T("toast.font_unsupported"));
            }

            Directory.CreateDirectory(CustomFontsDir);
            var safeName = Path.GetFileName(sourcePath);
            var destPath = Path.Combine(CustomFontsDir, safeName);
            if (!string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(destPath), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(sourcePath, destPath, overwrite: true);
            }

            var family = Win32Shell.ReadFontFamilyNameFromFile(destPath);
            if (string.IsNullOrWhiteSpace(family))
            {
                return (false, Loc.T("toast.font_unreadable"));
            }

            CustomFontPath = destPath;
            CustomFontName = family;
            FontPreset = "custom";
            SavePrefs();
            StateChanged?.Invoke();
            return (true, Loc.F("toast.font_imported", family));
        }
        catch (Exception ex)
        {
            return (false, Loc.F("toast.font_failed", ex.Message));
        }
    }

    public string ResolveFontFamilyName() => FontPreset switch
    {
        "custom" when !string.IsNullOrWhiteSpace(CustomFontPath) && File.Exists(CustomFontPath) && !string.IsNullOrWhiteSpace(CustomFontName)
            => $"{new Uri(CustomFontPath).AbsoluteUri}#{CustomFontName}, Segoe UI Variable Text, Noto Sans SC Medium, Microsoft YaHei UI",
        "system" => "Segoe UI Variable Text, Microsoft YaHei UI",
        _ => "Segoe UI Variable Text, Noto Sans SC Medium, Noto Sans SC, Microsoft YaHei UI"
    };

    public (bool NotifyAction, bool NotifyDone, bool SoundAction, bool SoundDone) GetAlertRule(string agentKey)
    {
        if (_alertRules.TryGetValue(agentKey, out var rule))
        {
            return (rule.NotifyAction, rule.NotifyDone, rule.SoundAction, rule.SoundDone);
        }
        return (true, true, true, false);
    }

    public bool ShouldNotify(string agentKey, FlashKind kind)
    {
        var (notifyAction, notifyDone, _, _) = GetAlertRule(agentKey);
        return kind switch
        {
            FlashKind.Pending or FlashKind.Error => notifyAction,
            FlashKind.Done => notifyDone,
            _ => false
        };
    }

    public bool ShouldPlaySound(string agentKey, FlashKind kind)
    {
        var (_, _, soundAction, soundDone) = GetAlertRule(agentKey);
        return kind switch
        {
            FlashKind.Pending or FlashKind.Error => soundAction,
            FlashKind.Done => soundDone,
            _ => false
        };
    }

    public void SetAlertRule(string agentKey, bool notifyAction, bool notifyDone, bool soundAction, bool soundDone)
    {
        _alertRules[agentKey] = new AgentAlertRuleDto
        {
            NotifyAction = notifyAction,
            NotifyDone = notifyDone,
            SoundAction = soundAction,
            SoundDone = soundDone
        };
        if (!notifyAction && _flashes.TryGetValue(agentKey, out var f1) && f1.Kind is FlashKind.Pending or FlashKind.Error)
        {
            _flashes.Remove(agentKey);
            Win32Shell.StopFlashingAgentWindow(agentKey);
        }
        if (!notifyDone && _flashes.TryGetValue(agentKey, out var f2) && f2.Kind == FlashKind.Done)
        {
            _flashes.Remove(agentKey);
            Win32Shell.StopFlashingAgentWindow(agentKey);
        }
        SavePrefs();
        StateChanged?.Invoke();
    }

    public void SetAllAlertRules(bool notifyAction, bool notifyDone, bool soundAction, bool soundDone)
    {
        foreach (var (key, _) in _agentOrder)
        {
            _alertRules[key] = new AgentAlertRuleDto
            {
                NotifyAction = notifyAction,
                NotifyDone = notifyDone,
                SoundAction = soundAction,
                SoundDone = soundDone
            };
        }
        foreach (var key in _flashes.Keys.ToList())
        {
            if (!ShouldNotify(key, _flashes[key].Kind))
            {
                _flashes.Remove(key);
                Win32Shell.StopFlashingAgentWindow(key);
            }
        }
        SavePrefs();
        StateChanged?.Invoke();
    }

    public void ReorderAgent(int fromIndex, int toIndex)
    {
        if (fromIndex < 0 || fromIndex >= _agentOrder.Count) return;
        if (toIndex < 0 || toIndex >= _agentOrder.Count || fromIndex == toIndex) return;
        var item = _agentOrder[fromIndex];
        _agentOrder.RemoveAt(fromIndex);
        _agentOrder.Insert(toIndex, item);
        SavePrefs();
        StateChanged?.Invoke();
    }

    public void ResetAgentOrder()
    {
        _agentOrder.Clear();
        _agentOrder.AddRange(SupportedAgents);
        SavePrefs();
        StateChanged?.Invoke();
    }

    private void LoadPrefs()
    {
        try
        {
            if (!File.Exists(PrefsPath)) return;
            var json = File.ReadAllText(PrefsPath);
            var prefs = JsonSerializer.Deserialize<UiPrefsDto>(json);
            if (prefs is null) return;
            SoundEnabled = prefs.SoundEnabled;
            HideTrayIcon = prefs.HideTrayIcon;
            ShowBackgroundSystemTasks = prefs.ShowBackgroundSystemTasks;
            AntigravityStrictReview = prefs.AntigravityStrictReview;
            SkipHighRiskAck = prefs.SkipHighRiskAck;
            NoticeAcknowledgedVersion = prefs.NoticeAcknowledgedVersion;
            SoundVolumePercent = Math.Clamp(prefs.SoundVolumePercent, 0, 100);
            ThemeMode = prefs.ThemeMode is "light" or "dark" ? prefs.ThemeMode : "system";
            BackdropMaterial = string.Equals(prefs.BackdropMaterial, "mica", StringComparison.OrdinalIgnoreCase) ? "mica" : "acrylic";
            ActiveThemePackId = string.IsNullOrWhiteSpace(prefs.ActiveThemePackId) ? null : prefs.ActiveThemePackId.Trim();
            if (prefs.CustomAppearance is not null)
            {
                CustomAppearance = new CustomAppearanceDto
                {
                    FlyoutBackground = prefs.CustomAppearance.FlyoutBackground,
                    AccentColor = prefs.CustomAppearance.AccentColor,
                    TextPrimaryColor = prefs.CustomAppearance.TextPrimaryColor,
                    TextSecondaryColor = prefs.CustomAppearance.TextSecondaryColor,
                    BackgroundImagePath = !string.IsNullOrWhiteSpace(prefs.CustomAppearance.BackgroundImagePath)
                        && File.Exists(prefs.CustomAppearance.BackgroundImagePath)
                        ? prefs.CustomAppearance.BackgroundImagePath
                        : null,
                    BackgroundImageOpacity = Math.Clamp(prefs.CustomAppearance.BackgroundImageOpacity, 0.0, 1.0),
                    BackgroundImageStretch = prefs.CustomAppearance.BackgroundImageStretch is "Uniform" or "Fill"
                        ? prefs.CustomAppearance.BackgroundImageStretch
                        : "UniformToFill",
                    BackgroundImageScale = Math.Clamp(prefs.CustomAppearance.BackgroundImageScale <= 0 ? 1.0 : prefs.CustomAppearance.BackgroundImageScale, 1.0, 3.0),
                    BackgroundImageOffsetX = Math.Clamp(prefs.CustomAppearance.BackgroundImageOffsetX, -1.0, 1.0),
                    BackgroundImageOffsetY = Math.Clamp(prefs.CustomAppearance.BackgroundImageOffsetY, -1.0, 1.0)
                };
            }
            LanguageMode = Loc.IsKnownLocale(prefs.LanguageMode) ? prefs.LanguageMode : "system";
            CapsuleDisplayMode = prefs.CapsuleDisplayMode is "expanded" or "compact" ? prefs.CapsuleDisplayMode : "auto";
            CustomFontPath = prefs.CustomFontPath;
            CustomFontName = prefs.CustomFontName;
            FontPreset = prefs.FontPreset switch
            {
                "custom" when !string.IsNullOrWhiteSpace(CustomFontPath) && File.Exists(CustomFontPath) => "custom",
                "system" => "system",
                _ => "noto_soft"
            };
            if (prefs.AlertRules is { Count: > 0 })
            {
                _alertRules.Clear();
                foreach (var kv in prefs.AlertRules)
                {
                    if (kv.Value is not null)
                    {
                        _alertRules[kv.Key] = new AgentAlertRuleDto
                        {
                            NotifyAction = kv.Value.NotifyAction,
                            NotifyDone = kv.Value.NotifyDone,
                            SoundAction = kv.Value.SoundAction,
                            SoundDone = kv.Value.SoundDone
                        };
                    }
                }
            }
            if (prefs.CustomLaunchPaths is { Count: > 0 })
            {
                _customLaunchPaths.Clear();
                foreach (var kv in prefs.CustomLaunchPaths)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                    {
                        _customLaunchPaths[kv.Key] = kv.Value.Trim();
                    }
                }
            }
            if (prefs.AgentOrder is { Count: > 0 })
            {
                var known = SupportedAgents.ToDictionary(a => a.Key, a => a.Name);
                var rebuilt = new List<(string Key, string Name)>();
                foreach (var k in prefs.AgentOrder)
                {
                    if (known.TryGetValue(k, out var name) && rebuilt.All(x => x.Key != k))
                    {
                        rebuilt.Add((k, name));
                    }
                }
                foreach (var fallback in SupportedAgents)
                {
                    if (rebuilt.All(x => x.Key != fallback.Key))
                    {
                        rebuilt.Add(fallback);
                    }
                }
                _agentOrder.Clear();
                _agentOrder.AddRange(rebuilt);
            }
        }
        catch { }
    }

    private void SavePrefs()
    {
        try
        {
            var dir = Path.GetDirectoryName(PrefsPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var prefs = new UiPrefsDto
            {
                SoundEnabled = SoundEnabled,
                HideTrayIcon = HideTrayIcon,
                ShowBackgroundSystemTasks = ShowBackgroundSystemTasks,
                AntigravityStrictReview = AntigravityStrictReview,
                SkipHighRiskAck = SkipHighRiskAck,
                NoticeAcknowledgedVersion = NoticeAcknowledgedVersion,
                SoundVolumePercent = SoundVolumePercent,
                ThemeMode = ThemeMode,
                BackdropMaterial = BackdropMaterial,
                ActiveThemePackId = ActiveThemePackId,
                CustomAppearance = CustomAppearance,
                LanguageMode = LanguageMode,
                FontPreset = FontPreset,
                CapsuleDisplayMode = CapsuleDisplayMode,
                CustomFontPath = CustomFontPath,
                CustomFontName = CustomFontName,
                AgentOrder = _agentOrder.Select(a => a.Key).ToList(),
                AlertRules = _alertRules.ToDictionary(
                    kv => kv.Key,
                    kv => new AgentAlertRuleDto
                    {
                        NotifyAction = kv.Value.NotifyAction,
                        NotifyDone = kv.Value.NotifyDone,
                        SoundAction = kv.Value.SoundAction,
                        SoundDone = kv.Value.SoundDone
                    }),
                CustomLaunchPaths = _customLaunchPaths.Count > 0
                    ? new Dictionary<string, string>(_customLaunchPaths, StringComparer.OrdinalIgnoreCase)
                    : null
            };
            File.WriteAllText(PrefsPath, JsonSerializer.Serialize(prefs, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    public void SetConnected(bool connected)
    {
        IsConnected = connected;
        if (!connected)
        {
            _approvals.Clear();
            _queuedWhileFrozen.Clear();
            _agentLastActivity.Clear();
            _observedTaskStarts.Clear();
            _seenAlertKeys.Clear();
            Insights.Clear();
            _activityEpoch = string.Empty;
        }
        StateChanged?.Invoke();
    }

    // Keep a dismissed status out of reconnect snapshots until new host activity arrives.
    private readonly Dictionary<string, (string Epoch, ulong Tick, string? Turn)> _dismissed = new();

    public bool IsCurrentTask(SessionViewDto target, string epoch)
    {
        var key = $"{target.Agent}:{target.SessionId}";
        return HubEpoch == epoch && _sessions.TryGetValue(key, out var current)
            && current.State is "running" or "waiting" && current.PendingCount == 0
            && current.TurnId == target.TurnId && current.UpdatedTickMs == target.UpdatedTickMs
            && !_approvals.Values.Concat(_queuedWhileFrozen).Any(a =>
                a.Agent == target.Agent && a.SessionId == target.SessionId);
    }

    public bool DismissTask(SessionViewDto target, string epoch)
    {
        if (!IsCurrentTask(target, epoch)) return false;
        var key = $"{target.Agent}:{target.SessionId}";
        _dismissed[key] = (epoch, target.UpdatedTickMs, target.TurnId);
        Quotas.Remove(target);
        Insights.Remove(target);
        _sessions.Remove(key);
        _autoApproveSessions.Remove(BuildSessionAutoApproveKey(target.Agent, target.SessionId));
        if (!_sessions.Values.Any(s => s.Agent == target.Agent && (s.State == "waiting" ||
                s.UnreadCompleted > 0 || s.UnreadErrors > 0)) &&
            !_approvals.Values.Concat(_queuedWhileFrozen).Any(a => a.Agent == target.Agent))
            _flashes.Remove(target.Agent);
        StateChanged?.Invoke();
        return true;
    }

    private bool IsDismissed(string key, SessionViewDto session)
    {
        if (!_dismissed.TryGetValue(key, out var hidden)) return false;
        if (hidden.Epoch == HubEpoch && hidden.Tick == session.UpdatedTickMs &&
            hidden.Turn == session.TurnId && session.State is "running" or "waiting" &&
            session.PendingCount == 0) return true;
        _dismissed.Remove(key);
        return false;
    }
 
    public void ApplySnapshot(UiSnapshotDto snap)
    {
        HubEpoch = snap.HubEpoch;
        SyncActivityEpoch(snap.HubEpoch);
        PolicyRevision = snap.PolicyRevision;
        _approvals.Clear();
        _queuedWhileFrozen.Clear();
        foreach (var ap in snap.Approvals)
        {
            _approvals[ap.RequestId] = ap;
            _seenAlertKeys.Add($"{HubEpoch}:{ap.RequestId}");
            if (ShouldAutoApproveIncoming(ap))
            {
                AutoApproveRequested?.Invoke(ap);
            }
        }
        var prevSessions = new Dictionary<string, SessionViewDto>(_sessions, StringComparer.OrdinalIgnoreCase);
        _sessions.Clear();
        foreach (var s in snap.Sessions)
        {
            var key = $"{s.Agent}:{s.SessionId}";
            if (IsDismissed(key, s)) continue;
            if (prevSessions.TryGetValue(key, out var prevS)
                && (s.UnreadCompleted > prevS.UnreadCompleted
                    || (prevS.State is "running" or "waiting" && s.State == "idle")))
            {
                _autoApproveSessions.Remove(BuildSessionAutoApproveKey(s.Agent, s.SessionId));
            }
            _sessions[key] = s;
            Quotas.Observe(s);
        }
        StateChanged?.Invoke();
    }

    public void ApplyApprovalCreated(ApprovalEventDto evt)
    {
        HubEpoch = evt.HubEpoch;
        SyncActivityEpoch(evt.HubEpoch);
        RecordLiveAgentActivity(evt.Approval.Agent, "approval_created");
        // Always display incoming approvals immediately so open flyout never requires manual refresh.
        _approvals[evt.Approval.RequestId] = evt.Approval;
        if (ShouldAutoApproveIncoming(evt.Approval))
        {
            AutoApproveRequested?.Invoke(evt.Approval);
            StateChanged?.Invoke();
            return;
        }
        var alertKey = $"{HubEpoch}:{evt.Approval.RequestId}";
        if (_seenAlertKeys.Add(alertKey))
        {
            TriggerFlash(evt.Approval.Agent, FlashKind.Pending);
        }
        StateChanged?.Invoke();
    }

    public void ApplyApprovalUpdated(ApprovalEventDto evt)
    {
        HubEpoch = evt.HubEpoch;
        SyncActivityEpoch(evt.HubEpoch);
        RecordLiveAgentActivity(evt.Approval.Agent, "approval_updated");
        if (_approvals.ContainsKey(evt.Approval.RequestId))
        {
            _approvals[evt.Approval.RequestId] = evt.Approval;
        }
        else
        {
            var idx = _queuedWhileFrozen.FindIndex(a => a.RequestId == evt.Approval.RequestId);
            if (idx >= 0) _queuedWhileFrozen[idx] = evt.Approval;
        }
        StateChanged?.Invoke();
    }

    public ApprovalViewDto? TryGetApproval(string requestId)
    {
        if (string.IsNullOrWhiteSpace(requestId)) return null;
        if (_approvals.TryGetValue(requestId, out var ap)) return ap;
        return _queuedWhileFrozen.FirstOrDefault(a => a.RequestId == requestId);
    }

    public void RemoveStaleApproval(string requestId)
    {
        if (string.IsNullOrWhiteSpace(requestId)) return;
        var removed = _approvals.Remove(requestId);
        removed |= _queuedWhileFrozen.RemoveAll(a => a.RequestId == requestId) > 0;
        if (removed)
        {
            StateChanged?.Invoke();
        }
    }

    public void ApplyApprovalResolved(ApprovalResolvedDto evt)
    {
        string? resolvedAgent = null;
        if (_approvals.TryGetValue(evt.RequestId, out var existing))
        {
            resolvedAgent = existing.Agent;
            RecordLiveAgentActivity(resolvedAgent, "approval_resolved");
        }
        _approvals.Remove(evt.RequestId);
        _queuedWhileFrozen.RemoveAll(a => a.RequestId == evt.RequestId);

        if (!string.IsNullOrEmpty(resolvedAgent))
        {
            var stillPendingForAgent = _approvals.Values.Any(a => a.Agent == resolvedAgent)
                || _queuedWhileFrozen.Any(a => a.Agent == resolvedAgent);
            if (!stillPendingForAgent && _flashes.TryGetValue(resolvedAgent, out var fl) && fl.Kind == FlashKind.Pending)
            {
                _flashes.Remove(resolvedAgent);
            }
        }

        if (TotalPendingCount == 0)
        {
            // Clear any leftover pending flashes (and stop native taskbar flash when nothing needs attention).
            foreach (var k in _flashes.Where(kv => kv.Value.Kind == FlashKind.Pending).Select(kv => kv.Key).ToList())
            {
                _flashes.Remove(k);
            }
            if (!HasUnreadResults() || FlyoutVisible)
            {
                _flashes.Clear();
                Win32Shell.StopFlashingAgentWindows();
            }
        }
        StateChanged?.Invoke();
    }

    private static void DispatchPostTurnExtensions(SessionViewDto session)
    {
        DispatchExtensionEvent("on_turn_complete", session, new
        {
            @event = "on_turn_complete",
            agent = session.Agent,
            session_id = session.SessionId,
            project_label = session.ProjectLabel,
            state = session.State,
            quota = session.Quota
        });
    }

    private static void DispatchExtensionEvent(string capability, SessionViewDto? session, object payload)
    {
        var exts = ComponentRegistry.Extensions
            .Where(e => e.Capabilities.Any(c =>
                string.Equals(c, capability, StringComparison.OrdinalIgnoreCase)
                || (capability == "on_turn_complete" && string.Equals(c, "post_turn_hook", StringComparison.OrdinalIgnoreCase))))
            .ToList();
        if (exts.Count == 0) return;

        var jsonPayload = JsonSerializer.Serialize(payload);
        _ = Task.Run(() =>
        {
            var dataRoot = Path.GetFullPath(ComponentRegistry.ResolveDataRoot());
            foreach (var ext in exts)
            {
                try
                {
                    // 1. Declarative Markdown journal logging (zero-code safe path)
                    if (session is not null && capability is "on_turn_complete" or "on_turn_error")
                    {
                        var cfgPath = Path.Combine(ext.RootDir, "config.json");
                        if (File.Exists(cfgPath))
                        {
                            using var doc = JsonDocument.Parse(File.ReadAllText(cfgPath));
                            if (doc.RootElement.TryGetProperty("relative_log_path", out var relProp))
                            {
                                var rel = relProp.GetString();
                                if (!string.IsNullOrWhiteSpace(rel))
                                {
                                    var fullPath = Path.GetFullPath(Path.Combine(dataRoot, rel));
                                    if (fullPath.StartsWith(dataRoot, StringComparison.OrdinalIgnoreCase))
                                    {
                                        var dir = Path.GetDirectoryName(fullPath);
                                        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                                        var agentName = ComponentRegistry.GetAgentDisplayName(session.Agent);
                                        var proj = string.IsNullOrWhiteSpace(session.ProjectLabel) ? session.SessionId : session.ProjectLabel;
                                        var quotaSummary = FormatQuotaForJournal(session.Quota);
                                        var tag = capability == "on_turn_error" ? " [ERROR]" : "";
                                        var line = $"- **{DateTime.Now:yyyy-MM-dd HH:mm:ss}** | `{agentName}`{tag} | {proj}{quotaSummary}{Environment.NewLine}";
                                        File.AppendAllText(fullPath, line);
                                    }
                                }
                            }
                        }
                    }

                    // 2. Optional executable hook entry (receives JSON event via STDIN, 5s bounded timeout)
                    if (!string.IsNullOrWhiteSpace(ext.Entry) && !ext.Entry.Contains(".."))
                    {
                        var entryPath = Path.GetFullPath(Path.Combine(ext.RootDir, ext.Entry));
                        var extRoot = Path.GetFullPath(ext.RootDir);
                        if (entryPath.StartsWith(extRoot, StringComparison.OrdinalIgnoreCase) && File.Exists(entryPath))
                        {
                            RunExtensionEntryBounded(entryPath, jsonPayload, 5000);
                        }
                    }
                }
                catch { }
            }
        });
    }

    private static void RunExtensionEntryBounded(string entryPath, string stdinJson, int timeoutMs)
    {
        var ext = Path.GetExtension(entryPath).ToLowerInvariant();
        var psi = ext switch
        {
            ".ps1" => new System.Diagnostics.ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{entryPath}\"",
                UseShellExecute = false,
                RedirectStandardInput = true,
                CreateNoWindow = true
            },
            ".js" or ".mjs" => new System.Diagnostics.ProcessStartInfo
            {
                FileName = "node",
                Arguments = $"\"{entryPath}\"",
                UseShellExecute = false,
                RedirectStandardInput = true,
                CreateNoWindow = true
            },
            ".cmd" or ".bat" => new System.Diagnostics.ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/C \"\"{entryPath}\"\"",
                UseShellExecute = false,
                RedirectStandardInput = true,
                CreateNoWindow = true
            },
            _ => new System.Diagnostics.ProcessStartInfo
            {
                FileName = entryPath,
                UseShellExecute = false,
                RedirectStandardInput = true,
                CreateNoWindow = true
            }
        };
        using var proc = System.Diagnostics.Process.Start(psi);
        if (proc is null) return;
        try
        {
            proc.StandardInput.Write(stdinJson);
            proc.StandardInput.Close();
        }
        catch { }
        if (!proc.WaitForExit(timeoutMs))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
        }
    }

    private static string FormatQuotaForJournal(QuotaSnapshotDto? q)
    {
        if (q is null) return string.Empty;
        var items = new List<string>();
        if (!string.IsNullOrWhiteSpace(q.TurnCost)) items.Add($"Turn {q.Currency ?? ""} {q.TurnCost}".Trim());
        if (q.TurnTotalTokens is > 0) items.Add($"{q.TurnTotalTokens.Value} tokens");
        if (q.FiveHourRemainingPct.HasValue) items.Add($"5h left {q.FiveHourRemainingPct.Value}%");
        if (q.WeeklyRemainingPct.HasValue) items.Add($"7d left {q.WeeklyRemainingPct.Value}%");
        if (!string.IsNullOrWhiteSpace(q.Balance)) items.Add($"Balance {q.Currency ?? ""} {q.Balance}".Trim());
        return items.Count > 0 ? $" | {string.Join(" · ", items)}" : string.Empty;
    }

    public void ApplySessionUpdated(SessionUpdatedDto evt)
    {
        HubEpoch = evt.HubEpoch;
        SyncActivityEpoch(evt.HubEpoch);
        RecordLiveAgentActivity(evt.Session.Agent, $"session_{evt.Session.State}");
        EnsureAgentKnown(evt.Session.Agent);
        var key = $"{evt.Session.Agent}:{evt.Session.SessionId}";
        if (IsDismissed(key, evt.Session)) return;
        _sessions.TryGetValue(key, out var prev);
        _sessions[key] = evt.Session;
        Insights.Observe(evt.Session);
        Quotas.Observe(evt.Session);

        var startKey = BuildTaskStartKey(evt.Session.Agent, evt.Session.SessionId, evt.Session.TurnId);
        if (evt.Session.State is "running" or "waiting")
        {
            if (!_observedTaskStarts.ContainsKey(startKey)
                && (prev is null || prev.State == "idle" || prev.TurnId != evt.Session.TurnId))
            {
                _observedTaskStarts[startKey] = Environment.TickCount64;
            }
        }
        else if (evt.Session.State == "idle")
        {
            _observedTaskStarts.Remove(startKey);
        }

        var prevErrors = prev?.UnreadErrors ?? 0;
        var prevDone = prev?.UnreadCompleted ?? 0;
        if (evt.Session.UnreadCompleted > prevDone
            || (prev?.State is "running" or "waiting" && evt.Session.State == "idle"))
        {
            // Automatically disable per-conversation auto-approve once the conversation reaches Completed.
            _autoApproveSessions.Remove(BuildSessionAutoApproveKey(evt.Session.Agent, evt.Session.SessionId));
            DispatchPostTurnExtensions(evt.Session);
        }
        if (IsBackgroundSystemSession(evt.Session))
        {
            // Background internal maintenance tasks never trigger user notifications or flashes.
            StateChanged?.Invoke();
            return;
        }
        if (evt.Session.State == "waiting" && prev?.State != "waiting" && evt.Session.PendingCount == 0
            && !IsSessionWaitingMaskedByAutoApprove(evt.Session))
        {
            TriggerFlash(evt.Session.Agent, FlashKind.Pending);
        }
        if (evt.Session.UnreadErrors > prevErrors)
        {
            DispatchExtensionEvent("on_turn_error", evt.Session, new
            {
                @event = "on_turn_error",
                agent = evt.Session.Agent,
                session_id = evt.Session.SessionId,
                project_label = evt.Session.ProjectLabel,
                state = evt.Session.State
            });
            if (FlyoutVisible)
            {
                // Already displayed live in the open flyout -> treat as read automatically.
                evt.Session.UnreadErrors = 0;
                AutoMarkReadRequested?.Invoke();
            }
            else
            {
                TriggerFlash(evt.Session.Agent, FlashKind.Error);
            }
        }
        else if (evt.Session.UnreadCompleted > prevDone)
        {
            if (FlyoutVisible)
            {
                evt.Session.UnreadCompleted = 0;
                AutoMarkReadRequested?.Invoke();
            }
            else
            {
                TriggerFlash(evt.Session.Agent, FlashKind.Done);
            }
        }

        StateChanged?.Invoke();
    }

    public bool HasUnreadResults()
        => _sessions.Values.Any(s => s.UnreadCompleted > 0 || s.UnreadErrors > 0);

    /// <summary>
    /// Mark all displayed completion/error notifications as read without touching pending approvals.
    /// </summary>
    public void MarkLocalResultsRead()
    {
        var changed = false;
        foreach (var s in _sessions.Values)
        {
            if (s.UnreadCompleted > 0 || s.UnreadErrors > 0)
            {
                s.UnreadCompleted = 0;
                s.UnreadErrors = 0;
                changed = true;
            }
        }
        if (changed)
        {
            StateChanged?.Invoke();
        }
    }

    public void SetListFrozen(bool frozen)
    {
        // Disabled: new approval cards now render live inside the open flyout without requiring refresh.
        ListFrozen = false;
        if (_queuedWhileFrozen.Count > 0)
        {
            FlushQueued();
        }
    }

    public void FlushQueued()
    {
        foreach (var item in _queuedWhileFrozen)
        {
            _approvals[item.RequestId] = item;
        }
        _queuedWhileFrozen.Clear();
        StateChanged?.Invoke();
    }

    public void ClearFlashesOnView()
    {
        Win32Shell.StopFlashingAgentWindows();
        if (_flashes.Count == 0) return;
        _flashes.Clear();
        StateChanged?.Invoke();
    }

    /// <summary>
    /// Called when the user switches directly to an Agent's own window without going through Traygent:
    /// clears that Agent's flash, taskbar attention hold, and unread completion/error markers immediately.
    /// </summary>
    public void ClearAttentionForAgent(string agentKey)
    {
        if (string.IsNullOrWhiteSpace(agentKey)) return;
        var changed = _flashes.Remove(agentKey);
        Win32Shell.StopFlashingAgentWindow(agentKey);

        var clearedUnread = false;
        foreach (var s in _sessions.Values)
        {
            if (s.Agent == agentKey && (s.UnreadCompleted > 0 || s.UnreadErrors > 0))
            {
                s.UnreadCompleted = 0;
                s.UnreadErrors = 0;
                clearedUnread = true;
                changed = true;
            }
        }
        if (clearedUnread)
        {
            AgentAutoMarkReadRequested?.Invoke(agentKey);
        }
        if (changed)
        {
            StateChanged?.Invoke();
        }
    }

    public bool HasActiveFlash()
    {
        if (DoNotDisturb) return false;
        return _flashes.Count > 0;
    }

    public List<AgentCapsuleSummary> GetCapsuleSummaries()
    {
        var list = new List<AgentCapsuleSummary>(_agentOrder.Count);
        foreach (var (key, name) in _agentOrder)
        {
            var pending = _approvals.Values.Count(a => a.Agent == key && !ShouldAutoApproveIncoming(a))
                        + _queuedWhileFrozen.Count(a => a.Agent == key && !ShouldAutoApproveIncoming(a));
            var sessions = _sessions.Values.Where(s => s.Agent == key && !IsBackgroundSystemSession(s)).ToList();
            var waitingInApp = sessions.Count(s => s.State == "waiting" && s.PendingCount == 0 && !IsSessionWaitingMaskedByAutoApprove(s));
            var totalPending = pending + waitingInApp;
            var unreadErrors = sessions.Sum(s => s.UnreadErrors);
            var unreadDone = sessions.Sum(s => s.UnreadCompleted);
            var running = sessions.Count(s => s.State == "running" || IsSessionWaitingMaskedByAutoApprove(s));

            var (notifyAction, notifyDone, _, _) = GetAlertRule(key);
            var state = totalPending > 0 ? AgentVisualState.Pending
                      : (unreadErrors > 0 && notifyAction) ? AgentVisualState.Error
                      : (unreadDone > 0 && notifyDone) ? AgentVisualState.DoneUnread
                      : running > 0 ? AgentVisualState.Running
                      : AgentVisualState.Idle;

            var (flash, started) = !DoNotDisturb && _flashes.TryGetValue(key, out var f) && ShouldNotify(key, f.Kind)
                ? f
                : (FlashKind.None, 0L);

            list.Add(new AgentCapsuleSummary(key, name, state, totalPending, unreadDone, unreadErrors, running, flash, started));
        }
        return list;
    }

    public void LoadDemoData()
    {
        IsConnected = true;
        HubEpoch = "demo-epoch";
        _approvals.Clear();
        _sessions.Clear();
        _approvals["demo-cmd"] = new ApprovalViewDto
        {
            RequestId = "demo-cmd",
            Revision = 1,
            PolicyRevision = 1,
            Agent = "codex",
            SessionId = "demo-cx-1",
            Category = "command",
            Origin = "native_gate",
            State = "pending",
            Risk = new RiskInfoDto { Level = "normal", Codes = [], RequiresReview = false },
            AllowedActions = ["approve_once", "deny_once", "delegate"],
            Display = new ApprovalDisplayDto
            {
                Title = "i18n:title.run_command",
                Summary = "cargo test --workspace",
                ProjectLabel = "Traygent"
            },
            RemainingMs = 55_000
        };
        _approvals["demo-danger"] = new ApprovalViewDto
        {
            RequestId = "demo-danger",
            Revision = 1,
            PolicyRevision = 1,
            Agent = "antigravity",
            SessionId = "demo-ag-1",
            Category = "command",
            Origin = "extra_gate",
            State = "review_required",
            Risk = new RiskInfoDto
            {
                Level = "high",
                Codes = ["DESTRUCTIVE_OPERATION", "OUTSIDE_WORKSPACE"],
                RequiresReview = true
            },
            AllowedActions = ["approve_once", "deny_once", "require_fresh_native_prompt"],
            Display = new ApprovalDisplayDto
            {
                Title = "i18n:demo.delete_archive",
                Summary = "rm -rf D:\\Services\\Production-API\\logs\\archive",
                ProjectLabel = "Production-API",
                TargetPaths = ["D:\\Services\\Production-API\\logs\\archive"],
                ApproveMayRepromptNatively = true
            },
            RemainingMs = 52_000
        };
        _sessions["deepseek_harness:demo-ds-1"] = new SessionViewDto
        {
            Agent = "deepseek_harness",
            SessionId = "demo-ds-1",
            ProjectLabel = "API-Service",
            State = "idle",
            // When triggered from inside an already-open flyout, the completed card is immediately viewed -> unread = 0.
            UnreadCompleted = FlyoutVisible ? 0 : 1,
            LastActivitySummary = "i18n:status.completed",
            UpdatedTickMs = (ulong)Environment.TickCount64
        };
        if (!FlyoutVisible)
        {
            TriggerFlash("codex", FlashKind.Pending);
        }
        StateChanged?.Invoke();
    }

    private void TriggerFlash(string agentKey, FlashKind kind)
    {
        if (DoNotDisturb) return;
        var wantVisual = ShouldNotify(agentKey, kind);
        var wantSound = SoundEnabled && ShouldPlaySound(agentKey, kind);
        if (!wantVisual && !wantSound) return;
        if (wantVisual)
        {
            _flashes[agentKey] = (kind, Environment.TickCount64);
        }
        AttentionTriggered?.Invoke(agentKey, kind);
    }

    private static List<ApprovalViewDto> SortApprovals(IEnumerable<ApprovalViewDto> source)
    {
        return source
            .OrderByDescending(a => a.Risk.RequiresReview ? 1 : 0)
            .ThenBy(a => a.RemainingMs)
            .ToList();
    }
}
