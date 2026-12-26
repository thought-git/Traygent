using Traygent.UI.Components;
using Traygent.UI.Protocol;
using Traygent.UI.State;

namespace Traygent.UI.Ipc;

// Created once on the UI dispatcher, independently of the lifetime of the flyout.
public sealed class HubActions
{
    private readonly DockStore _store;
    private readonly HubPipeClient _pipe;
    private readonly HashSet<string> _submittingRequestIds = new(StringComparer.Ordinal);

    public HubActions(DockStore store, HubPipeClient pipe)
    {
        _store = store;
        _pipe = pipe;
        _store.AutoMarkReadRequested += () => _ = MarkResultsReadOnHubAsync();
        _store.AgentAutoMarkReadRequested += agent => _ = MarkAgentResultsReadOnHubAsync(agent);
        _store.AutoApproveRequested += ap => _ = AutoApproveApprovalAsync(ap);
    }

    // Manual and automatic decisions must share the same in-flight set.
    internal bool TryBegin(string requestId) => _submittingRequestIds.Add(requestId);
    internal void End(string requestId) => _submittingRequestIds.Remove(requestId);

    internal async Task MarkResultsReadOnHubAsync()
    {
        if (!string.IsNullOrEmpty(_store.HubEpoch) && _store.HubEpoch != "demo-epoch")
        {
            await _pipe.MarkReadAsync(_store.HubEpoch);
        }
    }

    private async Task MarkAgentResultsReadOnHubAsync(string agentKey)
    {
        if (!string.IsNullOrEmpty(_store.HubEpoch) && _store.HubEpoch != "demo-epoch")
        {
            await _pipe.MarkReadAsync(_store.HubEpoch, agent: agentKey);
        }
    }

    internal static bool IsTerminalError(string? code)
        => string.Equals(code, "request_expired", StringComparison.OrdinalIgnoreCase)
           || string.Equals(code, "already_resolved", StringComparison.OrdinalIgnoreCase)
           || string.Equals(code, "request_not_found", StringComparison.OrdinalIgnoreCase);

    internal static string FormatErrorTag(ErrorDto? err)
    {
        if (err is null || string.IsNullOrWhiteSpace(err.Code)) return "ERROR";
        return string.IsNullOrWhiteSpace(err.DetailCode) ? err.Code : $"{err.Code} ({err.DetailCode})";
    }

    internal static void LogDecideError(string op, ApprovalViewDto ap, ErrorDto? err)
    {
        try
        {
            var dir = ComponentRegistry.ResolveDataRoot();
            Directory.CreateDirectory(dir);
            File.AppendAllText(
                Path.Combine(dir, "ui-error.log"),
                $"[{DateTime.Now:O}] {op} agent={ap.Agent} req={ap.RequestId} rev={ap.Revision} err={FormatErrorTag(err)}\n");
        }
        catch { }
    }

    internal async Task AutoApproveApprovalAsync(ApprovalViewDto ap)
    {
        if (string.IsNullOrEmpty(_store.HubEpoch) || _store.HubEpoch == "demo-epoch") return;
        if (!TryBegin(ap.RequestId)) return;
        try
        {
            var live = _store.TryGetApproval(ap.RequestId) ?? ap;
            ApprovalResolvedDto? resolved = null;
            ErrorDto? err = null;

            if (live.Risk.RequiresReview)
            {
                var (challenge, chErr) = await _pipe.BeginReviewAsync(_store.HubEpoch, live.RequestId, live.Revision);
                if (challenge is not null)
                {
                    (resolved, err) = await _pipe.DecideAsync(
                        _store.HubEpoch,
                        live.RequestId,
                        challenge.Revision,
                        live.PolicyRevision,
                        "approve_once",
                        challenge.ReviewNonce,
                        challenge.RiskCodes,
                        null);
                }
                else
                {
                    err = chErr;
                }
            }
            else
            {
                (resolved, err) = await _pipe.DecideAsync(
                    _store.HubEpoch,
                    live.RequestId,
                    live.Revision,
                    live.PolicyRevision,
                    "approve_once",
                    null,
                    null,
                    null);

                if (resolved is null && err is not null && string.Equals(err.Code, "review_required", StringComparison.OrdinalIgnoreCase))
                {
                    var latest = _store.TryGetApproval(live.RequestId) ?? live;
                    var (challenge, chErr) = await _pipe.BeginReviewAsync(_store.HubEpoch, latest.RequestId, latest.Revision);
                    if (challenge is not null)
                    {
                        (resolved, err) = await _pipe.DecideAsync(
                            _store.HubEpoch,
                            latest.RequestId,
                            challenge.Revision,
                            latest.PolicyRevision,
                            "approve_once",
                            challenge.ReviewNonce,
                            challenge.RiskCodes,
                            null);
                    }
                    else if (chErr is not null)
                    {
                        err = chErr;
                    }
                }
            }

            if (resolved is not null)
            {
                _store.ApplyApprovalResolved(resolved);
            }
            else if (err is not null)
            {
                LogDecideError("auto_approve_session", live, err);
                if (IsTerminalError(err.Code))
                {
                    _store.RemoveStaleApproval(live.RequestId);
                }
            }
        }
        finally
        {
            End(ap.RequestId);
        }
    }
}
