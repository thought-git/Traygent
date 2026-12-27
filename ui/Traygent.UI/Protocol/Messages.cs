using System.Text.Json;
using System.Text.Json.Serialization;

namespace Traygent.UI.Protocol;

public static class ProtocolConstants
{
    public const ushort Version = 1;
    public const int MaxUiFrameBytes = 1024 * 1024;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    };
}

public sealed class Envelope
{
    [JsonPropertyName("v")]
    public ushort Version { get; set; } = ProtocolConstants.Version;

    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("message_id")]
    public string MessageId { get; set; } = Guid.NewGuid().ToString();

    [JsonPropertyName("payload")]
    public JsonElement Payload { get; set; }
}

public sealed class RiskInfoDto
{
    [JsonPropertyName("level")]
    public string Level { get; set; } = "normal";

    [JsonPropertyName("codes")]
    public List<string> Codes { get; set; } = [];

    [JsonPropertyName("requires_review")]
    public bool RequiresReview { get; set; }
}

public sealed class QuestionItemDto
{
    [JsonPropertyName("question")]
    public string Question { get; set; } = string.Empty;

    [JsonPropertyName("options")]
    public List<string> Options { get; set; } = [];

    [JsonPropertyName("is_multi_select")]
    public bool IsMultiSelect { get; set; }
}

public sealed class ApprovalDisplayDto
{
    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("summary")]
    public string Summary { get; set; } = string.Empty;

    [JsonPropertyName("project_label")]
    public string? ProjectLabel { get; set; }

    [JsonPropertyName("target_paths")]
    public List<string> TargetPaths { get; set; } = [];

    [JsonPropertyName("questions")]
    public List<QuestionItemDto> Questions { get; set; } = [];

    [JsonPropertyName("approve_may_reprompt_natively")]
    public bool ApproveMayRepromptNatively { get; set; }
}

public sealed class ApprovalViewDto
{
    [JsonPropertyName("request_id")]
    public string RequestId { get; set; } = string.Empty;

    [JsonPropertyName("revision")]
    public ulong Revision { get; set; }

    [JsonPropertyName("policy_revision")]
    public ulong PolicyRevision { get; set; }

    [JsonPropertyName("agent")]
    public string Agent { get; set; } = "codex";

    [JsonPropertyName("session_id")]
    public string SessionId { get; set; } = string.Empty;

    [JsonPropertyName("category")]
    public string Category { get; set; } = "command";

    [JsonPropertyName("origin")]
    public string Origin { get; set; } = "native_gate";

    [JsonPropertyName("state")]
    public string State { get; set; } = "pending";

    [JsonPropertyName("risk")]
    public RiskInfoDto Risk { get; set; } = new();

    [JsonPropertyName("allowed_actions")]
    public List<string> AllowedActions { get; set; } = [];

    [JsonPropertyName("display")]
    public ApprovalDisplayDto Display { get; set; } = new();

    [JsonPropertyName("remaining_ms")]
    public ulong RemainingMs { get; set; }
}

public sealed class QuotaSnapshotDto
{
    [JsonPropertyName("sampled_at")]
    public string? SampledAt { get; set; }

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonPropertyName("five_hour_remaining_pct")]
    public int? FiveHourRemainingPct { get; set; }

    [JsonPropertyName("five_hour_resets_at")]
    public ulong? FiveHourResetsAt { get; set; }

    [JsonPropertyName("weekly_remaining_pct")]
    public int? WeeklyRemainingPct { get; set; }

    [JsonPropertyName("weekly_resets_at")]
    public ulong? WeeklyResetsAt { get; set; }

    [JsonPropertyName("currency")]
    public string? Currency { get; set; }

    [JsonPropertyName("balance")]
    public string? Balance { get; set; }

    [JsonPropertyName("plan_type")]
    public string? PlanType { get; set; }

    [JsonPropertyName("turn_input_tokens")]
    public ulong? TurnInputTokens { get; set; }

    [JsonPropertyName("turn_output_tokens")]
    public ulong? TurnOutputTokens { get; set; }

    [JsonPropertyName("turn_total_tokens")]
    public ulong? TurnTotalTokens { get; set; }

    [JsonPropertyName("turn_cost")]
    public string? TurnCost { get; set; }
}

public sealed class SessionViewDto
{
    [JsonPropertyName("turn_id")]
    public string? TurnId { get; set; }

    [JsonPropertyName("agent")]
    public string Agent { get; set; } = "codex";

    [JsonPropertyName("session_id")]
    public string SessionId { get; set; } = string.Empty;

    [JsonPropertyName("project_label")]
    public string? ProjectLabel { get; set; }

    [JsonPropertyName("state")]
    public string State { get; set; } = "idle";

    [JsonPropertyName("pending_count")]
    public int PendingCount { get; set; }

    [JsonPropertyName("unread_completed")]
    public int UnreadCompleted { get; set; }

    [JsonPropertyName("unread_errors")]
    public int UnreadErrors { get; set; }

    [JsonPropertyName("last_activity_summary")]
    public string? LastActivitySummary { get; set; }

    [JsonPropertyName("quota")]
    public QuotaSnapshotDto? Quota { get; set; }

    [JsonPropertyName("session_origin")]
    public string? SessionOrigin { get; set; }

    [JsonPropertyName("updated_tick_ms")]
    public ulong UpdatedTickMs { get; set; }
}

public sealed class UiSnapshotDto
{
    [JsonPropertyName("hub_epoch")]
    public string HubEpoch { get; set; } = string.Empty;

    [JsonPropertyName("seq")]
    public ulong Seq { get; set; }

    [JsonPropertyName("policy_revision")]
    public ulong PolicyRevision { get; set; }

    [JsonPropertyName("approvals")]
    public List<ApprovalViewDto> Approvals { get; set; } = [];

    [JsonPropertyName("sessions")]
    public List<SessionViewDto> Sessions { get; set; } = [];
}

public sealed class ApprovalEventDto
{
    [JsonPropertyName("hub_epoch")]
    public string HubEpoch { get; set; } = string.Empty;

    [JsonPropertyName("seq")]
    public ulong Seq { get; set; }

    [JsonPropertyName("approval")]
    public ApprovalViewDto Approval { get; set; } = new();
}

public sealed class ApprovalResolvedDto
{
    [JsonPropertyName("hub_epoch")]
    public string HubEpoch { get; set; } = string.Empty;

    [JsonPropertyName("seq")]
    public ulong Seq { get; set; }

    [JsonPropertyName("request_id")]
    public string RequestId { get; set; } = string.Empty;

    [JsonPropertyName("revision")]
    public ulong Revision { get; set; }

    [JsonPropertyName("state")]
    public string State { get; set; } = string.Empty;

    [JsonPropertyName("delivery")]
    public string Delivery { get; set; } = string.Empty;

    [JsonPropertyName("reason_code")]
    public string ReasonCode { get; set; } = string.Empty;
}

public sealed class SessionUpdatedDto
{
    [JsonPropertyName("hub_epoch")]
    public string HubEpoch { get; set; } = string.Empty;

    [JsonPropertyName("seq")]
    public ulong Seq { get; set; }

    [JsonPropertyName("session")]
    public SessionViewDto Session { get; set; } = new();
}

public sealed class ReviewChallengeDto
{
    [JsonPropertyName("hub_epoch")]
    public string HubEpoch { get; set; } = string.Empty;

    [JsonPropertyName("request_id")]
    public string RequestId { get; set; } = string.Empty;

    [JsonPropertyName("revision")]
    public ulong Revision { get; set; }

    [JsonPropertyName("review_nonce")]
    public string ReviewNonce { get; set; } = string.Empty;

    [JsonPropertyName("risk_codes")]
    public List<string> RiskCodes { get; set; } = [];

    [JsonPropertyName("expires_in_ms")]
    public ulong ExpiresInMs { get; set; }
}

public sealed class HistoryRecordDto
{
    [JsonPropertyName("record_id")]
    public string RecordId { get; set; } = string.Empty;

    [JsonPropertyName("timestamp_unix_ms")]
    public ulong TimestampUnixMs { get; set; }

    [JsonPropertyName("agent")]
    public string Agent { get; set; } = string.Empty;

    [JsonPropertyName("session_tag")]
    public string SessionTag { get; set; } = string.Empty;

    [JsonPropertyName("project_label")]
    public string? ProjectLabel { get; set; }

    [JsonPropertyName("category")]
    public string Category { get; set; } = string.Empty;

    [JsonPropertyName("risk_level")]
    public string RiskLevel { get; set; } = string.Empty;

    [JsonPropertyName("outcome")]
    public string Outcome { get; set; } = string.Empty;

    [JsonPropertyName("duration_ms")]
    public ulong DurationMs { get; set; }

    [JsonPropertyName("reason_code")]
    public string ReasonCode { get; set; } = string.Empty;
}

public sealed class HistoryListDto
{
    [JsonPropertyName("hub_epoch")]
    public string HubEpoch { get; set; } = string.Empty;

    [JsonPropertyName("records")]
    public List<HistoryRecordDto> Records { get; set; } = [];
}

public sealed class ErrorDto
{
    [JsonPropertyName("code")]
    public string Code { get; set; } = string.Empty;

    [JsonPropertyName("request_id")]
    public string? RequestId { get; set; }

    [JsonPropertyName("detail_code")]
    public string? DetailCode { get; set; }
}
