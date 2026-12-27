using System.Text.Json;
namespace Soda.AssetQuickRead;

internal sealed record CandidateEvidence(string Status, int? IssueCount);

internal static class CandidateEvidenceRules
{
    internal const int MaxIssueCount = 100;
    private static readonly HashSet<string> FieldInvalidCodes = new(StringComparer.Ordinal) {
        "u32_overflow", "wrong_wire_type", "malformed_nested", "invalid_response_status",
        "response_status_mapping_unverified", "missing_catalog_id", "invalid_slot", "out_of_range",
        "too_many_substats"
    };
    // Only this closed set of groups can leave the validator. Never copy
    // issue text, asset names, identifiers or source fields into diagnostics.
    private static readonly Dictionary<string, string> IssueGroups = new(StringComparer.Ordinal)
    {
        ["missing_or_duplicate_instance_id"] = "item_identity",
        ["missing_or_duplicate_agent_id"] = "agent_identity",
        ["missing_or_shared_engine_reference"] = "engine_reference",
        ["missing_or_shared_disc_reference"] = "disc_reference",
        ["invalid_or_duplicate_equipped_slot"] = "equipped_slot",
        ["equipped_slot_mismatch"] = "equipped_slot",
        ["repeated_load_requires_scope_review"] = "repeated_load",
        ["handshake_not_observed"] = "session",
        ["ambiguous_session_seed"] = "session",
        ["transport_or_decode_incomplete"] = "incomplete",
        ["capture_direction_conflicts"] = "incomplete",
        ["capture_ip_packets_rejected"] = "incomplete",
        ["capture_receive_failed"] = "incomplete",
        ["capture_timer_failed"] = "incomplete",
    };
    internal static readonly string[] Statuses = [
        "validation_failed",
        "staged_for_field_review",
        "response_semantics_unverified",
        "load_responses_observed",
        "timed_out",
        "cancelled",
        "unknown"
    ];

    internal static CandidateEvidence FromDocument(JsonElement root)
    {
        var rawStatus = root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String
            ? status.GetString()
            : null;
        var safeStatus = rawStatus is not null && Statuses.Contains(rawStatus, StringComparer.Ordinal)
            ? rawStatus
            : "unknown";
        var issueCount = root.TryGetProperty("issues", out var issues) && issues.ValueKind == JsonValueKind.Array
            ? Math.Min(issues.GetArrayLength(), MaxIssueCount)
            : (int?)null;
        return new(safeStatus, issueCount);
    }

    internal static bool SafeStatus(string? status) => status is null || Statuses.Contains(status, StringComparer.Ordinal);

    internal static bool SafeIssueCount(string? status, int? issueCount) =>
        issueCount is null || (status is not null && issueCount is >= 0 and <= MaxIssueCount);

    internal static bool ValidGroup(Progress progress) =>
        progress.CandidateIssueGroup is null ||
        (progress is { State: "error", Phase: "validation", Code: "candidate_validation_issues",
            CandidateStatus: "validation_failed", CandidateIssueCount: > 0 and <= MaxIssueCount }
        && (progress.CandidateIssueGroup == "multiple"
            ? progress.CandidateIssueCount > 1
            : IssueGroups.ContainsValue(progress.CandidateIssueGroup)));

    internal static (string Code, string? Group) ClassifyIssues(JsonElement issues)
    {
        const string validation = "candidate_validation_issues";
        if (issues.GetArrayLength() == 0) return (validation, null);
        string? group = null;
        var field = false;
        foreach (var issue in issues.EnumerateArray().Take(MaxIssueCount))
        {
            if (issue.ValueKind != JsonValueKind.Object || !issue.TryGetProperty("code", out var code) ||
                code.ValueKind != JsonValueKind.String || issue.EnumerateObject().Count(p => p.NameEquals("code")) != 1)
                return (validation, null);
            var value = code.GetString()!;
            if (FieldInvalidCodes.Contains(value)) { field = true; continue; }
            if (!IssueGroups.TryGetValue(value, out var current)) return (validation, null);
            group = group is null || group == current ? current : "multiple";
        }
        if (group is null) return ("candidate_schema_invalid", null);
        if (issues.GetArrayLength() > MaxIssueCount) return (validation, null);
        return (validation, field ? "multiple" : group);
    }
}
