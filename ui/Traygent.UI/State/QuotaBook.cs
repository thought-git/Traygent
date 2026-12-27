using System.Globalization;
using Traygent.UI.Protocol;

namespace Traygent.UI.State;

// No account identity is available. Never stitch windows or trends from different sources.
internal sealed class QuotaBook
{
    internal sealed record Reading(SessionViewDto Source, DateTimeOffset? Time)
    {
        public string Key => $"{Source.Agent}:{Source.SessionId}";
        public QuotaSnapshotDto Quota => Source.Quota!;
    }
    private readonly Dictionary<string, Reading> _data = new();
    public void Clear() => _data.Clear();
    public void Remove(SessionViewDto session) => _data.Remove($"{session.Agent}:{session.SessionId}");
    public Reading? Latest => _data.Values.MaxBy(x => (x.Time, x.Source.UpdatedTickMs));
    public IReadOnlyList<Reading> Readings => _data.Values.OrderByDescending(x => x.Time)
        .ThenByDescending(x => x.Source.UpdatedTickMs).ThenBy(x => x.Key, StringComparer.Ordinal).ToList();

    public void Observe(SessionViewDto session)
    {
        if (session.SessionOrigin == "internal_maintenance") { Remove(session); return; }
        if (session.Quota is not { Kind: "subscription" } q)
        {
            if (session.Quota != null) Remove(session);
            return;
        }
        if (q.FiveHourRemainingPct is not (>= 0 and <= 100) && q.WeeklyRemainingPct is not (>= 0 and <= 100)) return;
        DateTimeOffset? time = null;
        if (DateTimeOffset.TryParse(q.SampledAt, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            && parsed <= DateTimeOffset.UtcNow.AddMinutes(1)) time = parsed;
        var reading = new Reading(session, time);
        if (_data.TryGetValue(reading.Key, out var old) && old.Time.HasValue &&
            (!time.HasValue || time < old.Time)) return;
        _data[reading.Key] = reading;
        if (_data.Count > 128) _data.Remove(Readings[^1].Key);
    }

    public static int? Valid(int? value, ulong? reset, ulong now)
        => value is >= 0 and <= 100 && (reset is null || (reset > now && reset <= 253402300799UL)) ? value : null;
}
