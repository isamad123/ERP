using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Hrm.Application.Attendance;
using Erp.Kernel.Contracts.Geo;

namespace Erp.Hrm.Application.Tasks;

/// <summary>The task events that may capture a location (FR-HRM-TFA-37).</summary>
public static class TaskEventKinds
{
    public const string Start = "start";
    public const string Progress = "progress";
    public const string Checkpoint = "checkpoint";
    public const string Submission = "submission";
    public const string Other = "other";

    public static IReadOnlyList<string> All { get; } = [Start, Progress, Checkpoint, Submission, Other];
}

/// <summary>What happens to a task event outside the assigned location (FR-HRM-TFA-41): refused, kept with a flag and a reason (the default), or kept without validation.</summary>
public static class TaskOutOfArea
{
    public const string Block = "block";
    public const string Flag = "flag";
    public const string Accept = "accept";

    public static IReadOnlyList<string> All { get; } = [Block, Flag, Accept];
}

/// <summary>The result a task event's location is given: the attendance result codes (ATT-49) and <c>not_validated</c>.</summary>
public static class TaskLocationResults
{
    public const string NotValidated = "not_validated";
    public const string LocationUnavailable = "location_unavailable";
    public const string ServicesDisabled = "services_disabled";
    public const string MockSuspected = "mock_suspected";
}

/// <summary>
/// The location policy of a task type or task (FR-HRM-TFA-37 to -41): the events that capture a position, what an out-of-area event does, whether the task must
/// name an assigned location, and the accuracy limit and tolerance in metres. An empty object means no capture at all (the default, TFA-37, -38).
/// </summary>
public sealed record TaskLocationPolicy(IReadOnlyList<string> Events, string OutOfArea, bool RequiresAssignedLocation, decimal? AccuracyThresholdM, decimal ToleranceM)
{
    public static TaskLocationPolicy None { get; } = new([], TaskOutOfArea.Flag, false, null, 0m);

    public bool CapturesAny => Events.Count > 0;

    public bool Captures(string eventKind) => Events.Contains(eventKind, StringComparer.Ordinal);

    /// <summary>Reads a stored or written policy; the problems are field keys (empty when valid).</summary>
    public static (TaskLocationPolicy Policy, IReadOnlyList<string> Problems) Parse(JsonElement? element)
    {
        if (element is not { ValueKind: JsonValueKind.Object } e)
        {
            return element is null or { ValueKind: JsonValueKind.Null } ? (None, []) : (None, [TaskRules.LocationPolicyInvalid]);
        }

        var problems = new List<string>();
        var events = new List<string>();
        if (e.TryGetProperty("events", out var ev))
        {
            if (ev.ValueKind != JsonValueKind.Array || ev.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String || !TaskEventKinds.All.Contains(x.GetString()!, StringComparer.Ordinal)))
            {
                problems.Add(TaskRules.LocationPolicyInvalid);
            }
            else
            {
                events.AddRange(ev.EnumerateArray().Select(x => x.GetString()!).Distinct(StringComparer.Ordinal));
            }
        }

        var outOfArea = TaskOutOfArea.Flag;
        if (e.TryGetProperty("outOfArea", out var o))
        {
            if (o.ValueKind != JsonValueKind.String || !TaskOutOfArea.All.Contains(o.GetString()!, StringComparer.Ordinal))
            {
                problems.Add(TaskRules.LocationPolicyInvalid);
            }
            else
            {
                outOfArea = o.GetString()!;
            }
        }

        var requires = e.TryGetProperty("requiresAssignedLocation", out var r) && r.ValueKind == JsonValueKind.True;
        decimal? threshold = null;
        if (e.TryGetProperty("accuracyThresholdM", out var a) && a.ValueKind != JsonValueKind.Null)
        {
            if (a.ValueKind != JsonValueKind.Number || a.GetDecimal() is <= 0m or > 10_000m)
            {
                problems.Add(TaskRules.LocationPolicyInvalid);
            }
            else
            {
                threshold = a.GetDecimal();
            }
        }

        var tolerance = 0m;
        if (e.TryGetProperty("toleranceM", out var t) && t.ValueKind != JsonValueKind.Null)
        {
            if (t.ValueKind != JsonValueKind.Number || t.GetDecimal() is < 0m or > 10_000m)
            {
                problems.Add(TaskRules.LocationPolicyInvalid);
            }
            else
            {
                tolerance = t.GetDecimal();
            }
        }

        if (events.Count == 0 && requires)
        {
            problems.Add(TaskRules.LocationPolicyInvalid); // an assigned location only matters when some event captures a position
        }

        return (new TaskLocationPolicy(events, outOfArea, requires, threshold, tolerance), problems.Distinct().ToList());
    }

    /// <summary>The stored form (an empty object when nothing is captured).</summary>
    public JsonObject ToJson()
    {
        if (!CapturesAny)
        {
            return [];
        }

        var o = new JsonObject
        {
            ["events"] = new JsonArray([.. Events.Select(x => (JsonNode)x)]),
            ["outOfArea"] = OutOfArea,
            ["requiresAssignedLocation"] = RequiresAssignedLocation,
            ["toleranceM"] = ToleranceM,
        };
        if (AccuracyThresholdM is { } threshold)
        {
            o["accuracyThresholdM"] = threshold;
        }

        return o;
    }
}

/// <summary>What a submission must carry (FR-HRM-TFA-04, -19, -29): photographs, documents, a recipient signature, a summary and the time spent.</summary>
public sealed record TaskEvidenceRules(int Photos, int Documents, bool Signature, bool SummaryRequired, bool WorkMinutesRequired)
{
    public static TaskEvidenceRules None { get; } = new(0, 0, false, false, false);

    public static (TaskEvidenceRules Rules, IReadOnlyList<string> Problems) Parse(JsonElement? element)
    {
        if (element is not { ValueKind: JsonValueKind.Object } e)
        {
            return element is null or { ValueKind: JsonValueKind.Null } ? (None, []) : (None, [TaskRules.EvidenceRulesInvalid]);
        }

        var problems = new List<string>();
        int Count(string name)
        {
            if (!e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null)
            {
                return 0;
            }

            if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var n) || n is < 0 or > 50)
            {
                problems.Add(TaskRules.EvidenceRulesInvalid);
                return 0;
            }

            return n;
        }

        bool Flag(string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        var rules = new TaskEvidenceRules(Count("photos"), Count("documents"), Flag("signature"), Flag("summaryRequired"), Flag("workMinutesRequired"));
        return (rules, problems.Distinct().ToList());
    }

    public JsonObject ToJson() => new()
    {
        ["photos"] = Photos,
        ["documents"] = Documents,
        ["signature"] = Signature,
        ["summaryRequired"] = SummaryRequired,
        ["workMinutesRequired"] = WorkMinutesRequired,
    };
}

/// <summary>A checkpoint as a type, template or task defines it (FR-HRM-TFA-04, -30).</summary>
public sealed record TaskCheckpointDefinition(string Title, bool Required, IReadOnlyList<string> EvidenceKinds);

/// <summary>A checkpoint's state when a submission or a completion is checked.</summary>
public sealed record TaskCheckpointState(int SortOrder, bool Required, bool Completed);

/// <summary>What the submission brings, counted by the service: clean (or still scanning) evidence files of the task by kind, a signature, the texts.</summary>
public sealed record TaskSubmissionFacts(
    IReadOnlyList<TaskCheckpointState> Checkpoints,
    int Photos,
    int Documents,
    bool SignaturePresent,
    bool SummaryPresent,
    bool WorkMinutesPresent);

/// <summary>The facts of a task event's location, as the phone sent them and as the server judged them against the assigned location.</summary>
public sealed record TaskLocationFacts(
    string EventKind,
    string LocationStatus,
    GeoJudgement? Judgement,
    bool HasAssignedLocation,
    bool MockReported,
    bool MockSeenOnDevice,
    string? Reason);

/// <summary>The verdict on a task event's location: refused with a key, or kept with its result, a flag and the distance outside.</summary>
public sealed record TaskLocationDecision(bool Refused, string? RefusalKey, string Result, bool Flagged, decimal? DistanceM);

/// <summary>Pure rules of field tasks (slice S1.67a Build items 1 to 8).</summary>
public static class TaskRules
{
    public const string LocationPolicyInvalid = "errors.hrm.task.location_policy_invalid";
    public const string EvidenceRulesInvalid = "errors.hrm.task.evidence_rules_invalid";
    public const string CheckpointsInvalid = "errors.hrm.task.checkpoints_invalid";
    public const string CheckpointOutOfOrder = "errors.hrm.task.checkpoint_out_of_order";
    public const string LocationOutside = "errors.hrm.task.location.outside";
    public const string LocationReasonRequired = "errors.hrm.task.location.reason_required";
    public const string LocationNotCaptured = "errors.hrm.task.location.not_captured_for_event";

    public const int MaxCheckpoints = 50;
    public const int MaxTitle = 200;

    public static IReadOnlyList<string> EvidenceKinds { get; } = ["photo", "document", "signature"];

    /// <summary>What a submission still lacks (FR-HRM-TFA-19), as keys: <c>checkpoints</c>, <c>photos</c>, <c>documents</c>, <c>signature</c>, <c>summary</c>, <c>work_minutes</c>.</summary>
    public static IReadOnlyList<string> Missing(TaskEvidenceRules rules, TaskSubmissionFacts facts)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(facts);
        var missing = new List<string>();
        if (facts.Checkpoints.Any(c => c.Required && !c.Completed))
        {
            missing.Add("checkpoints");
        }

        if (facts.Photos < rules.Photos)
        {
            missing.Add("photos");
        }

        if (facts.Documents < rules.Documents)
        {
            missing.Add("documents");
        }

        if (rules.Signature && !facts.SignaturePresent)
        {
            missing.Add("signature");
        }

        if (rules.SummaryRequired && !facts.SummaryPresent)
        {
            missing.Add("summary");
        }

        if (rules.WorkMinutesRequired && !facts.WorkMinutesPresent)
        {
            missing.Add("work_minutes");
        }

        return missing;
    }

    /// <summary>A checkpoint of an ordered task may be completed only when every earlier one is (FR-HRM-TFA-30); a free task takes them in any order.</summary>
    public static bool MayComplete(bool ordered, IReadOnlyList<TaskCheckpointState> checkpoints, int sortOrder)
    {
        ArgumentNullException.ThrowIfNull(checkpoints);
        return !ordered || checkpoints.Where(c => c.SortOrder < sortOrder).All(c => c.Completed);
    }

    /// <summary>Reads a list of checkpoints (types, templates, a task's own): 0 to 50, each with a title of 1 to 200 characters and known evidence kinds.</summary>
    public static (IReadOnlyList<TaskCheckpointDefinition> Checkpoints, bool Valid) ParseCheckpoints(JsonElement? element)
    {
        if (element is null || element.Value.ValueKind == JsonValueKind.Null)
        {
            return ([], true);
        }

        if (element.Value.ValueKind != JsonValueKind.Array || element.Value.GetArrayLength() > MaxCheckpoints)
        {
            return ([], false);
        }

        var list = new List<TaskCheckpointDefinition>();
        foreach (var c in element.Value.EnumerateArray())
        {
            if (c.ValueKind != JsonValueKind.Object || !c.TryGetProperty("title", out var t) || t.ValueKind != JsonValueKind.String
                || t.GetString()!.Trim() is not { Length: > 0 and <= MaxTitle } title)
            {
                return ([], false);
            }

            var kinds = new List<string>();
            if (c.TryGetProperty("evidenceKinds", out var k) && k.ValueKind != JsonValueKind.Null)
            {
                if (k.ValueKind != JsonValueKind.Array || k.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String || !EvidenceKinds.Contains(x.GetString()!, StringComparer.Ordinal)))
                {
                    return ([], false);
                }

                kinds.AddRange(k.EnumerateArray().Select(x => x.GetString()!).Distinct(StringComparer.Ordinal));
            }

            list.Add(new TaskCheckpointDefinition(title, !c.TryGetProperty("required", out var r) || r.ValueKind != JsonValueKind.False, kinds));
        }

        return (list, true);
    }

    /// <summary>One step is another by its title; spaces around it and capitals do not count (R-3730).</summary>
    public static bool SameStep(TaskCheckpointDefinition a, TaskCheckpointDefinition b) => string.Equals(a.Title.Trim(), b.Title.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>The compulsory steps of a kind of task that <paramref name="steps"/> lack, or hold only as optional (FR-HRM-TFA-07).</summary>
    public static IReadOnlyList<TaskCheckpointDefinition> MissingCompulsory(IReadOnlyList<TaskCheckpointDefinition> ofKind, IReadOnlyList<TaskCheckpointDefinition> steps) =>
        [.. ofKind.Where(k => k.Required && !steps.Any(s => s.Required && SameStep(k, s)))];

    public static JsonArray CheckpointsJson(IEnumerable<TaskCheckpointDefinition> checkpoints) =>
        [.. checkpoints.Select(c => (JsonNode)new JsonObject
        {
            ["title"] = c.Title,
            ["required"] = c.Required,
            ["evidenceKinds"] = new JsonArray([.. c.EvidenceKinds.Select(k => (JsonNode)k)]),
        })];

    /// <summary>
    /// The location of a task event (FR-HRM-TFA-37 to -43, BR-TFA-C): an event the policy does not capture takes no position; a missing position is flagged, never
    /// a silent pass; a suspected mock position is flagged; outside the assigned location the policy refuses (block, with the distance), flags and asks a reason
    /// (flag, the default) or keeps it unvalidated (accept); with no assigned location the position is kept unvalidated. Accuracy-insufficient is flagged.
    /// </summary>
    public static TaskLocationDecision DecideLocation(TaskLocationPolicy policy, TaskLocationFacts facts)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(facts);
        if (!policy.Captures(facts.EventKind))
        {
            return new(true, LocationNotCaptured, TaskLocationResults.NotValidated, false, null);
        }

        if (facts.LocationStatus != LocationStatuses.Ok)
        {
            var result = facts.LocationStatus == LocationStatuses.ServicesDisabled ? TaskLocationResults.ServicesDisabled : TaskLocationResults.LocationUnavailable;
            return new(false, null, result, true, null);
        }

        if (facts.MockReported || facts.MockSeenOnDevice)
        {
            return new(false, null, TaskLocationResults.MockSuspected, true, null);
        }

        if (policy.OutOfArea == TaskOutOfArea.Accept || !facts.HasAssignedLocation)
        {
            return new(false, null, TaskLocationResults.NotValidated, false, null);
        }

        if (facts.Judgement is null)
        {
            return new(false, null, TaskLocationResults.NotValidated, true, null); // review S1.67a L5: an assigned site with no boundary that day is flagged, never a silent pass
        }

        var j = facts.Judgement;
        if (j.Result == GeoResults.Inside)
        {
            return new(false, null, GeoResults.Inside, false, 0m);
        }

        if (j.Result == GeoResults.AccuracyInsufficient)
        {
            return new(false, null, GeoResults.AccuracyInsufficient, true, null);
        }

        var distance = Math.Max(0m, Math.Round(j.BoundaryDistanceM, 2));
        if (policy.OutOfArea == TaskOutOfArea.Block)
        {
            return new(true, LocationOutside, GeoResults.Outside, true, distance);
        }

        return string.IsNullOrWhiteSpace(facts.Reason)
            ? new(true, LocationReasonRequired, GeoResults.Outside, true, distance)
            : new(false, null, GeoResults.Outside, true, distance);
    }
}
