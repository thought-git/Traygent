using Traygent.UI.State;
using Traygent.UI.Protocol;

var tracker = new SessionInsights();
var q = new QuotaSnapshotDto { Kind = "subscription", FiveHourRemainingPct = 80, WeeklyRemainingPct = 30, FiveHourResetsAt = 100 };
var s = new SessionViewDto { SessionId = "one", TurnId = "A", UpdatedTickMs = 50, State = "running", Quota = q };
void Check(bool ok, string name)
{
    if (!ok) throw new Exception(name);
    Console.WriteLine($"OK {name}");
}
bool Warn(int seconds, bool online = true) => SessionInsights.NeedsCheck(s, SessionInsights.Age(s, 50 + seconds * 1000), online);
Check(!Warn(599) && Warn(600), "threshold");
Check(!Warn(610, false), "offline");
Check(SessionInsights.Age(s, 49) == null, "future tick");
s.PendingCount = 1;
Check(!Warn(610), "approval");
s.PendingCount = 0;
s.State = "waiting";
Check(!Warn(610), "waiting");
s.State = "running";
s.SessionOrigin = "internal_maintenance";
Check(!Warn(610), "maintenance");
s.SessionOrigin = "user";
tracker.Observe(s);
tracker.Observe(s);
Check(tracker.Trends(s, 1) == default, "repeat");
q.FiveHourRemainingPct = 60;
q.WeeklyRemainingPct = 0;
tracker.Observe(s);
Check(tracker.Trends(s, 1) == ("80% → 60%", "30% → 0%"), "two windows and zero");
Check(tracker.Trends(s, 100) == (null, "30% → 0%"), "expired");
s.SessionId = "two";
Check(tracker.Trends(s, 1) == default, "another session");
s.SessionId = "one";
q.FiveHourResetsAt = 200;
tracker.Observe(s);
Check(tracker.Trends(s, 1).Short == null, "reset window");
for (int i = 59; i >= 50; i--) { q.FiveHourRemainingPct = i; tracker.Observe(s); }
Check(tracker.Trends(s, 1).Short == "55% → 54% → 53% → 52% → 51% → 50%", "bounded");
s.TurnId = "B";
tracker.Observe(s);
Check(tracker.Trends(s, 1) == default, "new turn");
s.TurnId = null;
tracker.Observe(s);
q.FiveHourRemainingPct = 9;
tracker.Observe(s);
Check(tracker.Trends(s, 1) == default, "unverified turn");
s.TurnId = "C";
tracker.Observe(s);
q.FiveHourRemainingPct = 8;
tracker.Observe(s);
tracker.Clear();
Check(tracker.Trends(s, 1) == default, "disconnect");

var book = new QuotaBook();
SessionViewDto Data(string id, int? pct, string? stamp, int? week = null) => new() {
    Agent = "codex", SessionId = id, TurnId = "A", State = "running",
    Quota = pct == null ? null : new() { Kind = "subscription", SampledAt = stamp, FiveHourRemainingPct = pct, WeeklyRemainingPct = week }
};
const string early = "2025-12-10T09:00:00.000Z", late = "2025-12-10T10:00:00Z";
book.Observe(Data("a", 90, early, 70));
book.Observe(Data("b", 60, late));
book.Observe(Data("a", 90, early));
Check(book.Readings.Count == 2 && book.Readings[0].Quota.FiveHourRemainingPct == 60, "source time outranks replay");
Check(book.Readings[0].Quota.WeeklyRemainingPct == null, "no window mixing");
book.Observe(Data("b", 99, early));
book.Observe(Data("b", 98, null));
book.Observe(Data("b", null, null));
Check(book.Readings[0].Quota.FiveHourRemainingPct == 60, "old, undated and empty events retain last timed sample");
var bg = Data("c", 4, late);
bg.SessionOrigin = "internal_maintenance";
book.Observe(bg);
Check(book.Readings.Count == 2, "no background quota");
Check(QuotaBook.Valid(5, 100, 100) == null && QuotaBook.Valid(0, 101, 100) == 0, "zero distinct from expired");
book.Clear();
Check(book.Readings.Count == 0, "epoch cleared");
Check(book.Latest == null, "no current reading");
book.Observe(Data("b", 60, late));
var replay = Data("a", 90, early);
replay.UpdatedTickMs = 999;
book.Observe(replay);
Check(book.Latest?.Quota.FiveHourRemainingPct == 60, "latest sample wins despite later session activity");
book.Observe(Data("a", 42, "2025-12-10T11:00:00Z"));
Check(book.Latest?.Quota.FiveHourRemainingPct == 42, "newer source automatically takes over");
