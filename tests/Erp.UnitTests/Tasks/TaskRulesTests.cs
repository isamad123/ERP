using System.Text.Json;
using Erp.Hrm.Application.Tasks;
using Erp.Kernel.Contracts.Geo;

namespace Erp.UnitTests.Tasks;

/// <summary>Slice S1.67a Build items 1, 4, 5 and 8: location policy, evidence rules and checkpoints as data, what a submission still lacks, checkpoint order, and the location verdict of a task event.</summary>
public sealed class TaskRulesTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static TaskLocationPolicy Policy(string outOfArea) =>
        TaskLocationPolicy.Parse(Json($$"""{"events":["start","submission"],"outOfArea":"{{outOfArea}}","requiresAssignedLocation":true}""")).Policy;

    private static TaskLocationFacts Facts(string result, decimal distance = 0m, string status = "ok", string kind = "start", string? reason = null, bool mock = false, bool assigned = true) =>
        new(kind, status, status == "ok" ? new GeoJudgement(result, distance, distance) : null, assigned, mock, false, reason);

    [Fact]
    public void FR_HRM_TFA_37_a_type_without_a_location_policy_captures_nothing_and_an_empty_object_is_the_stored_form()
    {
        var (none, problems) = TaskLocationPolicy.Parse(null);
        Assert.Empty(problems);
        Assert.False(none.CapturesAny);
        Assert.Empty(none.ToJson());
        Assert.False(TaskLocationPolicy.Parse(Json("{}")).Policy.CapturesAny);
        Assert.Equal(TaskOutOfArea.Flag, TaskLocationPolicy.Parse(Json("""{"events":["start"]}""")).Policy.OutOfArea); // TFA-41: flag is the default
        Assert.NotEmpty(TaskLocationPolicy.Parse(Json("""{"events":["lunch"]}""")).Problems);
        Assert.NotEmpty(TaskLocationPolicy.Parse(Json("""{"events":["start"],"outOfArea":"ignore"}""")).Problems);
        Assert.NotEmpty(TaskLocationPolicy.Parse(Json("""{"requiresAssignedLocation":true}""")).Problems);
        Assert.NotEmpty(TaskLocationPolicy.Parse(Json("""{"events":["start"],"accuracyThresholdM":-1}""")).Problems);
    }

    [Fact]
    public void FR_HRM_TFA_38_an_event_the_policy_does_not_capture_refuses_a_position()
    {
        var d = TaskRules.DecideLocation(Policy("flag"), Facts("inside", kind: "progress"));
        Assert.True(d.Refused);
        Assert.Equal(TaskRules.LocationNotCaptured, d.RefusalKey);
    }

    [Fact]
    public void FR_HRM_TFA_41_out_of_area_is_refused_flagged_with_a_reason_or_kept_unvalidated_by_policy()
    {
        var blocked = TaskRules.DecideLocation(Policy("block"), Facts("outside", 140.256m));
        Assert.True(blocked.Refused);
        Assert.Equal(TaskRules.LocationOutside, blocked.RefusalKey);
        Assert.Equal(140.26m, blocked.DistanceM);

        var noReason = TaskRules.DecideLocation(Policy("flag"), Facts("outside", 50m));
        Assert.Equal(TaskRules.LocationReasonRequired, noReason.RefusalKey);
        var flagged = TaskRules.DecideLocation(Policy("flag"), Facts("outside", 50m, reason: "customer moved to the next building"));
        Assert.False(flagged.Refused);
        Assert.True(flagged.Flagged);
        Assert.Equal("outside", flagged.Result);

        var accepted = TaskRules.DecideLocation(Policy("accept"), Facts("outside", 5000m));
        Assert.False(accepted.Refused);
        Assert.False(accepted.Flagged);
        Assert.Equal(TaskLocationResults.NotValidated, accepted.Result);

        var inside = TaskRules.DecideLocation(Policy("block"), Facts("inside"));
        Assert.Equal(("inside", false, false), (inside.Result, inside.Flagged, inside.Refused));
    }

    [Fact]
    public void FR_HRM_TFA_42_BR_TFA_C_a_missing_position_a_mock_and_poor_accuracy_are_flagged_never_a_silent_pass()
    {
        var missing = TaskRules.DecideLocation(Policy("block"), Facts("inside", status: "unavailable"));
        Assert.Equal((TaskLocationResults.LocationUnavailable, true, false), (missing.Result, missing.Flagged, missing.Refused));
        var off = TaskRules.DecideLocation(Policy("block"), Facts("inside", status: "services_disabled"));
        Assert.Equal(TaskLocationResults.ServicesDisabled, off.Result);
        var mock = TaskRules.DecideLocation(Policy("block"), Facts("inside", mock: true));
        Assert.Equal((TaskLocationResults.MockSuspected, true), (mock.Result, mock.Flagged));
        var poor = TaskRules.DecideLocation(Policy("block"), Facts("accuracy_insufficient", 3m));
        Assert.Equal(("accuracy_insufficient", true, false), (poor.Result, poor.Flagged, poor.Refused));

        // Review S1.67a L5: an assigned site that has no boundary in force that day is judged against nothing: flagged, not refused, never passed silently.
        var nothing = TaskRules.DecideLocation(Policy("block"), new TaskLocationFacts("start", "ok", null, true, false, false, null));
        Assert.Equal((TaskLocationResults.NotValidated, true, false), (nothing.Result, nothing.Flagged, nothing.Refused));
        var unassigned = TaskRules.DecideLocation(Policy("block"), Facts("outside", 9m, assigned: false));
        Assert.Equal((TaskLocationResults.NotValidated, false), (unassigned.Result, unassigned.Flagged));
    }

    [Fact]
    public void FR_HRM_TFA_19_submission_names_what_is_still_missing()
    {
        var (rules, problems) = TaskEvidenceRules.Parse(Json("""{"photos":2,"documents":1,"signature":true,"summaryRequired":true,"workMinutesRequired":true}"""));
        Assert.Empty(problems);
        var nothing = new TaskSubmissionFacts([new(1, true, false), new(2, false, false)], 1, 0, false, false, false);
        Assert.Equal(["checkpoints", "photos", "documents", "signature", "summary", "work_minutes"], TaskRules.Missing(rules, nothing));
        var all = new TaskSubmissionFacts([new(1, true, true), new(2, false, false)], 2, 1, true, true, true);
        Assert.Empty(TaskRules.Missing(rules, all));
        Assert.Empty(TaskRules.Missing(TaskEvidenceRules.None, new TaskSubmissionFacts([], 0, 0, false, false, false)));
        Assert.NotEmpty(TaskEvidenceRules.Parse(Json("""{"photos":-1}""")).Problems);
        Assert.NotEmpty(TaskEvidenceRules.Parse(Json("""{"photos":"two"}""")).Problems);
    }

    [Fact]
    public void FR_HRM_TFA_30_ordered_checkpoints_are_completed_in_order_free_ones_in_any()
    {
        IReadOnlyList<TaskCheckpointState> cps = [new(1, true, true), new(2, true, false), new(3, false, false)];
        Assert.True(TaskRules.MayComplete(true, cps, 2));
        Assert.False(TaskRules.MayComplete(true, cps, 3));
        Assert.True(TaskRules.MayComplete(false, cps, 3));
    }

    [Fact]
    public void FR_HRM_TFA_04_checkpoints_are_read_from_data_with_their_evidence_kinds()
    {
        var (list, ok) = TaskRules.ParseCheckpoints(Json("""[{"title":" Meter photo ","evidenceKinds":["photo"]},{"title":"Customer sign-off","required":false,"evidenceKinds":["signature"]}]"""));
        Assert.True(ok);
        Assert.Equal("Meter photo", list[0].Title);
        Assert.True(list[0].Required);
        Assert.False(list[1].Required);
        Assert.False(TaskRules.ParseCheckpoints(Json("""[{"title":""}]""")).Valid);
        Assert.False(TaskRules.ParseCheckpoints(Json("""[{"title":"x","evidenceKinds":["video"]}]""")).Valid);
        Assert.False(TaskRules.ParseCheckpoints(Json("[" + string.Join(',', Enumerable.Repeat("""{"title":"x"}""", 51)) + "]")).Valid);
    }
}
