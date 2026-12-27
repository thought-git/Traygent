using Traygent.UI.Protocol;

namespace Traygent.UI.State;

// Only live, identified turns contribute samples. No model calls or disk history.
internal sealed class SessionInsights
{
    private readonly Dictionary<(string Agent, string Session), Window> _sessions = new();
    private sealed class Window(string turn)
    {
        public string Turn { get; } = turn;
        public ulong Tick;
        public Series Short { get; } = new();
        public Series Week { get; } = new();
    }

    private sealed class Series
    {
        private ulong? _reset;
        private readonly List<int> _values = new(6);
        public void Add(int? value, ulong? reset)
        {
            if (value is not (>= 0 and <= 100)) { _values.Clear(); return; }
            if (_reset != reset) _values.Clear();
            _reset = reset;
            if (_values.Count > 0 && _values[^1] == value.Value) return;
            if (_values.Count == 6) _values.RemoveAt(0);
            _values.Add(value.Value);
        }

        public string? Trend(int? current, ulong? reset, ulong now)
        {
            if (_values.Count < 2 || _values[^1] != current || reset != _reset || reset <= now) return null;
            return string.Join(" → ", _values.Select(v => $"{v}%"));
        }
    }

    public void Clear() => _sessions.Clear();
    public void Remove(SessionViewDto s) => _sessions.Remove((s.Agent, s.SessionId));

    public void Observe(SessionViewDto s)
    {
        var key = (s.Agent, s.SessionId);
        if (string.IsNullOrWhiteSpace(s.TurnId) || string.IsNullOrWhiteSpace(s.SessionId)
            || s.LastActivitySummary == "i18n:status.session_started" || s.State is not ("running" or "waiting")
            || s.SessionOrigin == "internal_maintenance" || s.Quota is not { Kind: "subscription" } q)
        {
            _sessions.Remove(key);
            return;
        }
        if (!_sessions.TryGetValue(key, out var window) || window.Turn != s.TurnId)
        {
            if (_sessions.Count >= 256 && window is null)
                _sessions.Remove(_sessions.MinBy(pair => pair.Value.Tick).Key);
            _sessions[key] = window = new Window(s.TurnId);
        }
        if (s.UpdatedTickMs < window.Tick) return;
        window.Tick = s.UpdatedTickMs;
        window.Short.Add(q.FiveHourRemainingPct, q.FiveHourResetsAt);
        window.Week.Add(q.WeeklyRemainingPct, q.WeeklyResetsAt);
    }

    public (string? Short, string? Week) Trends(SessionViewDto s, ulong now)
    {
        if (!_sessions.TryGetValue((s.Agent, s.SessionId), out var w) || w.Turn != s.TurnId
            || s.Quota is not { Kind: "subscription" } q) return default;
        return (w.Short.Trend(q.FiveHourRemainingPct, q.FiveHourResetsAt, now),
                w.Week.Trend(q.WeeklyRemainingPct, q.WeeklyResetsAt, now));
    }

    public static TimeSpan? Age(SessionViewDto s, long tick)
        => tick > 0 && s.UpdatedTickMs > 0 && s.UpdatedTickMs <= (ulong)tick
            ? TimeSpan.FromMilliseconds(tick - (long)s.UpdatedTickMs) : null;

    public static bool NeedsCheck(SessionViewDto s, TimeSpan? age, bool online)
        => online && s.State == "running" && s.PendingCount == 0 && s.SessionOrigin != "internal_maintenance"
           && age >= TimeSpan.FromMinutes(10);
}
