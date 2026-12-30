using System.Text.Json;
using Erp.Hrm.Application.Attendance;
using Erp.Kernel.Application.Geo;
using Erp.Kernel.Contracts.Geo;

namespace Erp.UnitTests.Attendance;

/// <summary>
/// The decision on a phone punch (slice S1.64b Build items 7 to 10; FR-HRM-ATT-36 to -39, -47 to -49, -51, -55, -57, -65, -66; BR-ATT-A, BR-ATT-B): the spec's
/// acceptance cases (mode A 400 m away refused with the distance, mode B the same punch flagged with the reason, mode C kept), the routing by distance, the refusals
/// shared by every mode, the late punch held for review and the pure helpers. The boundaries are judged by the kernel's real geospatial rules.
/// </summary>
public sealed class LocationCaptureUnitTests
{
    private static readonly GeoPoint Site = new(24.860700m, 67.001100m);
    private static readonly GeoShape Circle = GeoShape.Circle(Site, 100m);
    private static readonly Guid SiteId = Guid.Parse("00000000-0000-7000-8000-000000000001");
    private static readonly Guid FenceId = Guid.Parse("00000000-0000-7000-8000-000000000002");

    /// <summary>A point about <paramref name="metres"/> north of the site's centre (one degree of latitude is about 111,195 m on the method's sphere).</summary>
    private static GeoPoint North(decimal metres) => new(Math.Round(Site.Latitude + (metres / 111_194.93m), 6), Site.Longitude);

    private static AttendanceLocationPolicy Policy(string mode, string mock = "flag", bool reason = false, bool offline = true, string types = "[]",
        string routes = """[{"fromDistanceM":0,"severity":"low","route":"supervisor"},{"fromDistanceM":250,"severity":"medium","route":"manager"},{"fromDistanceM":1000,"severity":"high","route":"hr"}]""") =>
        AttendanceLocationPolicy.Parse(JsonDocument.Parse($$"""
            {"mode":"{{mode}}","accuracyThresholdM":50,"defaultRadiusM":100,"toleranceM":0,"allowedEventTypes":["in","out"],"offlineAllowed":{{(offline ? "true" : "false")}},
             "photoRequired":false,"reasonMandatory":{{(reason ? "true" : "false")}},"mockLocation":"{{mock}}","remoteWork":false,"exceptionRoutes":{{routes}},"exceptionTypes":{{types}}}
            """).RootElement.Clone());

    private static CaptureFacts At(decimal metresNorth, decimal accuracy = 10m, string direction = "in", string status = LocationStatuses.Ok, bool sites = true, bool mock = false,
        bool deviceMock = false, bool skew = false, bool late = false, bool offline = false, string? reason = null, bool field = false)
    {
        var judgements = sites && status == LocationStatuses.Ok
            ? new[] { new FenceJudgement(SiteId, FenceId, GeoRules.Judge(Circle, North(metresNorth), accuracy, 0m, 50m)) }
            : [];
        return new CaptureFacts(direction, status, judgements, sites, field, status == LocationStatuses.Ok ? accuracy : null, mock, deviceMock, skew, late, offline, reason);
    }

    [Trait("Requirement", "FR-HRM-ATT-36")]
    [Fact]
    public void FR_HRM_ATT_36_mode_A_refuses_a_punch_400_m_away_with_the_distance_and_accepts_one_inside()
    {
        var refused = LocationCaptureRules.Decide(Policy("A"), At(400m));
        Assert.Equal(CaptureOutcome.Rejected, refused.Outcome);
        Assert.Equal(LocationCaptureRules.RefusedOutside, refused.RefusalKey);
        Assert.Equal(LocationResults.Outside, refused.Result);
        Assert.InRange(refused.DistanceM!.Value, 299m, 301m); // 400 m from the centre, 300 m outside the 100 m circle
        Assert.Equal(SiteId, refused.SiteId);

        var inside = LocationCaptureRules.Decide(Policy("A"), At(20m));
        Assert.Equal(CaptureOutcome.Accepted, inside.Outcome);
        Assert.Equal(LocationResults.Inside, inside.Result);
        Assert.Equal(0m, inside.DistanceM);
        Assert.Equal(LocationCaptureRules.BandNone, inside.DistanceBand);
        Assert.Null(inside.ExceptionKind);
    }

    [Trait("Requirement", "FR-HRM-ATT-36")]
    [Theory]
    [InlineData(LocationStatuses.Unavailable, LocationCaptureRules.RefusedUnavailable, LocationResults.LocationUnavailable)]
    [InlineData(LocationStatuses.ServicesDisabled, LocationCaptureRules.RefusedServicesDisabled, LocationResults.ServicesDisabled)]
    public void FR_HRM_ATT_36_mode_A_refuses_a_punch_without_a_position(string status, string key, string result)
    {
        var d = LocationCaptureRules.Decide(Policy("A"), At(0m, status: status));
        Assert.Equal((CaptureOutcome.Rejected, key, result), (d.Outcome, d.RefusalKey, d.Result));
    }

    [Trait("Requirement", "FR-HRM-ATT-36")]
    [Fact]
    public void FR_HRM_ATT_36_BR_ATT_A_mode_A_refuses_a_position_too_inaccurate_to_tell_and_a_person_with_no_site()
    {
        var unsure = LocationCaptureRules.Decide(Policy("A"), At(95m, accuracy: 30m));
        Assert.Equal((CaptureOutcome.Rejected, LocationCaptureRules.RefusedAccuracy, LocationResults.AccuracyInsufficient), (unsure.Outcome, unsure.RefusalKey, unsure.Result));
        var tooRough = LocationCaptureRules.Decide(Policy("A"), At(0m, accuracy: 80m)); // above the 50 m threshold
        Assert.Equal(LocationResults.AccuracyInsufficient, tooRough.Result);
        var nobody = LocationCaptureRules.Decide(Policy("A"), At(0m, sites: false));
        Assert.Equal((CaptureOutcome.Rejected, LocationCaptureRules.RefusedUnrecognized, LocationResults.UnrecognizedLocation), (nobody.Outcome, nobody.RefusalKey, nobody.Result));
    }

    [Trait("Requirement", "FR-HRM-ATT-37")]
    [Fact]
    public void FR_HRM_ATT_37_mode_B_accepts_the_same_punch_as_a_flagged_exception_routed_by_distance_with_the_reason()
    {
        var d = LocationCaptureRules.Decide(Policy("B", reason: true), At(400m, reason: "Client visit"));
        Assert.Equal(CaptureOutcome.Flagged, d.Outcome);
        Assert.Equal(LocationExceptionKinds.OutsideFence, d.ExceptionKind);
        Assert.Equal(("medium", LocationRoutes.Manager), (d.Severity, d.Route)); // 300 m outside: the 250 m step
        Assert.Equal("medium", d.DistanceBand);
        Assert.InRange(d.DistanceM!.Value, 299m, 301m);

        var noReason = LocationCaptureRules.Decide(Policy("B", reason: true), At(400m, reason: "  "));
        Assert.Equal((CaptureOutcome.Rejected, LocationCaptureRules.ReasonRequired), (noReason.Outcome, noReason.RefusalKey));
        Assert.Equal(CaptureOutcome.Accepted, LocationCaptureRules.Decide(Policy("B", reason: true), At(10m)).Outcome); // inside asks no reason
    }

    [Trait("Requirement", "FR-HRM-ATT-57")]
    [Theory]
    [InlineData(150, "low", LocationRoutes.Supervisor)]
    [InlineData(400, "medium", LocationRoutes.Manager)]
    [InlineData(1500, "high", LocationRoutes.Hr)]
    public void FR_HRM_ATT_57_FR_HRM_ATT_66_the_reviewer_follows_the_distance_thresholds(int metresNorth, string severity, string route)
    {
        var d = LocationCaptureRules.Decide(Policy("B"), At(metresNorth));
        Assert.Equal((severity, route), (d.Severity, d.Route));
    }

    [Trait("Requirement", "FR-HRM-ATT-38")]
    [Fact]
    public void FR_HRM_ATT_38_mode_C_accepts_any_place_and_keeps_the_verdict_but_flags_a_missing_position()
    {
        var far = LocationCaptureRules.Decide(Policy("C"), At(5000m));
        Assert.Equal((CaptureOutcome.Accepted, LocationResults.Outside), (far.Outcome, far.Result));
        Assert.Null(far.ExceptionKind);
        var noSite = LocationCaptureRules.Decide(Policy("C"), At(0m, sites: false));
        Assert.Equal((CaptureOutcome.Accepted, LocationResults.UnrecognizedLocation), (noSite.Outcome, noSite.Result));
        var off = LocationCaptureRules.Decide(Policy("C", types: """[{"type":"services_disabled","severity":"low","route":"none"}]"""), At(0m, status: LocationStatuses.ServicesDisabled));
        Assert.Equal((CaptureOutcome.Flagged, LocationExceptionKinds.ServicesDisabled, "low"), (off.Outcome, off.ExceptionKind, off.Severity));
        Assert.Null(off.Route); // listed only: the policy asks for no review
    }

    [Trait("Requirement", "FR-HRM-ATT-39")]
    [Trait("Requirement", "FR-HRM-ATT-70")]
    [Fact]
    public void G25_FR_HRM_ATT_39_FR_HRM_ATT_70_a_punch_at_the_place_of_a_field_duty_keeps_its_verdict_and_says_where_it_was()
    {
        (bool, string, string?) Of(CaptureFacts facts, string mode = "D") => LocationCaptureRules.Decide(Policy(mode), facts) is var d ? (d.AtFieldDuty, d.Result, d.ExceptionKind) : default;
        Assert.Equal((true, LocationResults.Outside, null), Of(At(3000m, field: true)));
        Assert.Equal((true, LocationResults.UnrecognizedLocation, null), Of(At(0m, sites: false, field: true)));
        Assert.Equal((true, LocationResults.AccuracyInsufficient, null), Of(At(95m, accuracy: 30m, field: true)));
        Assert.Equal((true, LocationResults.Outside, LocationExceptionKinds.LateSync), Of(At(3000m, field: true, late: true))); // held because it came late, not because of the place
        Assert.Equal((false, LocationResults.Inside, null), Of(At(10m, field: true))); // one's own site says more
        Assert.Equal((false, LocationResults.Outside, LocationExceptionKinds.FieldDutyOutside), Of(At(3000m)));
        Assert.Equal((false, LocationResults.MockSuspected, LocationExceptionKinds.MockSuspected), Of(At(3000m, field: true, mock: true)));
        Assert.Equal((false, LocationResults.LocationUnavailable, LocationExceptionKinds.LocationUnavailable), Of(At(0m, status: LocationStatuses.Unavailable, field: true)));
    }

    [Trait("Requirement", "FR-HRM-ATT-39")]
    [Trait("Requirement", "FR-HRM-ATT-49")]
    [Theory]
    [InlineData(50, true)] // exactly the threshold is still exact enough
    [InlineData(50.01, false)]
    [InlineData(60000, false)]
    public void G25_FR_HRM_ATT_39_FR_HRM_ATT_49_the_accuracy_threshold_holds_for_the_place_of_a_field_duty(decimal accuracy, bool exact)
    {
        foreach (var facts in new[] { At(3000m, accuracy, field: true), At(0m, accuracy, sites: false, field: true) })
        {
            var decision = LocationCaptureRules.Decide(Policy("D", types: """[{"type":"accuracy_insufficient","severity":"medium","route":"supervisor"}]"""), facts);
            Assert.Equal(exact ? (CaptureOutcome.Accepted, true, null, null) : (CaptureOutcome.Flagged, false, LocationExceptionKinds.AccuracyInsufficient, LocationRoutes.Supervisor),
                (decision.Outcome, decision.AtFieldDuty, decision.ExceptionKind, decision.Route));
            Assert.Equal(!exact, decision.Result == LocationResults.AccuracyInsufficient);
        }

        // Away from the place nothing depends on it: outside, and the distance decides who reviews.
        var away = LocationCaptureRules.Decide(Policy("D"), At(3000m, accuracy));
        Assert.Equal((LocationExceptionKinds.FieldDutyOutside, LocationRoutes.Hr), (away.ExceptionKind, away.Route));
    }

    [Trait("Requirement", "FR-HRM-ATT-39")]
    [Trait("Requirement", "FR-HRM-ATT-57")]
    [Fact]
    public void G25_FR_HRM_ATT_39_FR_HRM_ATT_57_an_inaccurate_position_at_the_place_of_a_field_duty_always_finds_the_reviewer_of_field_duty()
    {
        (string?, string?) Of(CaptureFacts facts, string types = "[]") => LocationCaptureRules.Decide(Policy("D", types: types), facts) is { ExceptionKind: LocationExceptionKinds.AccuracyInsufficient } d ? (d.Severity, d.Route) : default;
        const string duty = """{"type":"field_duty_outside","severity":"medium","route":"supervisor"}""";
        Assert.Equal(("high", LocationRoutes.Hr), Of(At(3000m, 60_000m, field: true))); // by the distance to the person's own site
        Assert.Equal(("medium", LocationRoutes.Supervisor), Of(At(0m, 60_000m, sites: false, field: true), $"[{duty}]")); // no own site, so no distance: the entry of the kind
        Assert.Equal(("low", LocationRoutes.Hr), Of(At(3000m, 60_000m, field: true), """[{"type":"accuracy_insufficient","severity":"low","route":"none"}]""")); // listed only is not enough here
        Assert.Equal(("low", LocationRoutes.Manager), Of(At(3000m, 60_000m, field: true), $$"""[{"type":"accuracy_insufficient","severity":"low","route":"manager"},{{duty}}]""")); // the policy's own reviewer wins
    }

    [Trait("Requirement", "FR-HRM-ATT-39")]
    [Fact]
    public void FR_HRM_ATT_39_mode_D_accepts_inside_the_person_s_sites_or_assignment_and_flags_field_duty_elsewhere()
    {
        Assert.Equal(CaptureOutcome.Accepted, LocationCaptureRules.Decide(Policy("D"), At(10m)).Outcome);
        Assert.Equal(CaptureOutcome.Accepted, LocationCaptureRules.Decide(Policy("D"), At(3000m, field: true)).Outcome);
        var outside = LocationCaptureRules.Decide(Policy("D"), At(3000m));
        Assert.Equal((CaptureOutcome.Flagged, LocationExceptionKinds.FieldDutyOutside, LocationRoutes.Hr), (outside.Outcome, outside.ExceptionKind, outside.Route));
        var noSite = LocationCaptureRules.Decide(Policy("D", types: """[{"type":"field_duty_outside","severity":"medium","route":"supervisor"}]"""), At(0m, sites: false));
        Assert.Equal((LocationExceptionKinds.FieldDutyOutside, "medium", LocationRoutes.Supervisor), (noSite.ExceptionKind, noSite.Severity, noSite.Route));
    }

    [Trait("Requirement", "FR-HRM-ATT-65")]
    [Fact]
    public void FR_HRM_ATT_65_a_faked_position_is_a_signal_flagged_for_review_and_refused_only_where_mode_A_blocks_it()
    {
        var blocked = LocationCaptureRules.Decide(Policy("A", mock: "block"), At(10m, mock: true));
        Assert.Equal((CaptureOutcome.Rejected, LocationCaptureRules.MockBlocked, LocationResults.MockSuspected), (blocked.Outcome, blocked.RefusalKey, blocked.Result));
        var flaggedA = LocationCaptureRules.Decide(Policy("A"), At(10m, deviceMock: true));
        Assert.Equal((CaptureOutcome.Flagged, LocationExceptionKinds.MockSuspected), (flaggedA.Outcome, flaggedA.ExceptionKind));
        var flaggedC = LocationCaptureRules.Decide(Policy("C"), At(10m, mock: true));
        Assert.Equal((CaptureOutcome.Flagged, LocationExceptionKinds.MockSuspected), (flaggedC.Outcome, flaggedC.ExceptionKind));
    }

    [Trait("Requirement", "FR-HRM-ATT-40")]
    [Fact]
    public void FR_HRM_ATT_40_every_mode_refuses_a_punch_type_or_offline_capture_the_policy_does_not_allow()
    {
        foreach (var mode in AttendanceLocationPolicy.Modes)
        {
            Assert.Equal(LocationCaptureRules.EventTypeNotAllowed, LocationCaptureRules.Decide(Policy(mode), At(10m, direction: "break_out")).RefusalKey);
            Assert.Equal(LocationCaptureRules.OfflineNotAllowed, LocationCaptureRules.Decide(Policy(mode, offline: false), At(10m, offline: true)).RefusalKey);
            Assert.Equal(CaptureOutcome.Accepted, LocationCaptureRules.Decide(Policy(mode), At(10m, offline: true)).Outcome);
        }
    }

    [Trait("Requirement", "FR-HRM-OFF-08")]
    [Fact]
    public void FR_HRM_OFF_08_FR_HRM_ATT_47_a_punch_after_the_backdating_window_is_held_for_review_by_HR_unless_the_policy_names_a_reviewer()
    {
        var held = LocationCaptureRules.Decide(Policy("B"), At(10m, late: true));
        Assert.Equal((CaptureOutcome.InReview, LocationExceptionKinds.LateSync, LocationRoutes.Hr), (held.Outcome, held.ExceptionKind, held.Route));
        var named = LocationCaptureRules.Decide(Policy("C", types: """[{"type":"late_sync","severity":"low","route":"supervisor"}]"""), At(10m, late: true));
        Assert.Equal(LocationRoutes.Supervisor, named.Route);
        var none = LocationCaptureRules.Decide(Policy("C", types: """[{"type":"late_sync","severity":"low","route":"none"}]"""), At(10m, late: true));
        Assert.Equal(LocationRoutes.Hr, none.Route); // a held punch always has a reviewer
        Assert.Contains(LocationExceptionKinds.LateSync, LocationExceptionKinds.Holding);
    }

    [Trait("Requirement", "FR-HRM-ATT-48")]
    [Fact]
    public void FR_HRM_ATT_48_a_phone_clock_far_from_the_server_s_is_flagged_when_nothing_else_is()
    {
        var skew = LocationCaptureRules.Decide(Policy("B"), At(10m, skew: true));
        Assert.Equal((CaptureOutcome.Flagged, LocationExceptionKinds.ClockSkew), (skew.Outcome, skew.ExceptionKind));
        Assert.Equal(LocationExceptionKinds.OutsideFence, LocationCaptureRules.Decide(Policy("B"), At(400m, skew: true)).ExceptionKind);
    }

    [Trait("Requirement", "FR-HRM-ATT-49")]
    [Fact]
    public void FR_HRM_ATT_49_the_stored_verdict_is_one_of_the_defined_codes_and_never_unverified_offline()
    {
        var policies = AttendanceLocationPolicy.Modes.Select(m => Policy(m)).ToList();
        var facts = new[]
        {
            At(10m), At(400m), At(95m, accuracy: 30m), At(0m, status: LocationStatuses.Unavailable), At(0m, status: LocationStatuses.ServicesDisabled),
            At(10m, mock: true), At(0m, sites: false), At(10m, offline: true),
        };
        foreach (var d in policies.SelectMany(p => facts.Select(f => LocationCaptureRules.Decide(p, f))))
        {
            Assert.Contains(d.Result, LocationResults.All);
        }

        Assert.DoesNotContain("unverified_offline", LocationResults.All);
    }

    [Trait("Requirement", "FR-HRM-DAT-06")]
    [Fact]
    public void FR_HRM_DAT_06_the_grid_cell_is_the_position_rounded_and_the_retention_day_counts_months_from_the_punch()
    {
        Assert.Equal("24.86,67.00", LocationCaptureRules.GridCell(new GeoPoint(24.860712m, 67.001234m), 2));
        Assert.Equal("-33.9,18.4", LocationCaptureRules.GridCell(new GeoPoint(-33.851m, 18.4249m), 1));
        Assert.Equal(new DateOnly(2027, 6, 30), LocationCaptureRules.RetentionUntil(new DateOnly(2026, 12, 30), 6));
    }

    [Trait("Requirement", "FR-HRM-ATT-51")]
    [Fact]
    public void FR_HRM_ATT_51_the_order_rule_needs_an_in_before_an_out_and_an_out_between_two_ins()
    {
        Assert.True(LocationCaptureRules.SequenceAllowed("in", null));
        Assert.True(LocationCaptureRules.SequenceAllowed("in", "out"));
        Assert.False(LocationCaptureRules.SequenceAllowed("in", "in"));
        Assert.True(LocationCaptureRules.SequenceAllowed("out", "in"));
        Assert.False(LocationCaptureRules.SequenceAllowed("out", null));
        Assert.False(LocationCaptureRules.SequenceAllowed("out", "out"));
        Assert.True(LocationCaptureRules.SequenceAllowed("break_out", null));
    }

    [Trait("Requirement", "FR-HRM-ATT-40")]
    [Fact]
    public void FR_HRM_ATT_40_FR_HRM_ATT_52_a_rule_cannot_ask_for_a_photograph_and_lists_each_exception_kind_once()
    {
        var p = JsonDocument.Parse("""
            {"mode":"B","accuracyThresholdM":50,"defaultRadiusM":100,"toleranceM":0,"allowedEventTypes":["in"],"offlineAllowed":true,"photoRequired":true,"reasonMandatory":false,
             "mockLocation":"flag","remoteWork":false,"exceptionRoutes":[{"fromDistanceM":0,"severity":"low","route":"supervisor"}],
             "exceptionTypes":[{"type":"clock_skew","severity":"low","route":"none"},{"type":"clock_skew","severity":"high","route":"hr"}]}
            """).RootElement;
        var errors = AttendanceLocationPolicy.Check(p);
        Assert.Equal([AttendanceLocationPolicy.PhotoNotAvailable], errors["photoRequired"]);
        Assert.Equal([AttendanceLocationPolicy.ExceptionTypeRepeated], errors["exceptionTypes"]);
    }

    /// <summary>X1 (CR-247, R-3330): the browser is judged by the same rules, as a punch without a position.</summary>
    [Theory]
    [InlineData("A", false, null, CaptureOutcome.Rejected, LocationCaptureRules.BrowserNotAllowed, null)]
    [InlineData("A", true, "why", CaptureOutcome.Rejected, LocationCaptureRules.BrowserNotAllowed, null)]
    [InlineData("B", false, null, CaptureOutcome.Flagged, null, LocationExceptionKinds.LocationUnavailable)]
    [InlineData("B", true, null, CaptureOutcome.Rejected, LocationCaptureRules.ReasonRequired, null)]
    [InlineData("B", true, "why", CaptureOutcome.Flagged, null, LocationExceptionKinds.LocationUnavailable)]
    [InlineData("C", true, null, CaptureOutcome.Accepted, null, null)]
    [InlineData("D", false, null, CaptureOutcome.Flagged, null, LocationExceptionKinds.LocationUnavailable)]
    public void FR_HRM_ATT_35_a_browser_check_in_is_refused_kept_as_an_exception_or_taken_as_the_mode_says(string mode, bool reasonMandatory, string? reason, CaptureOutcome outcome, string? refusal, string? kind)
    {
        var decision = LocationCaptureRules.DecideBrowser(Policy(mode, reason: reasonMandatory), "in", reason);
        Assert.Equal((outcome, refusal, kind), (decision.Outcome, decision.RefusalKey, decision.ExceptionKind));
        Assert.Null(decision.DistanceM);
        Assert.Equal(LocationCaptureRules.EventTypeNotAllowed, LocationCaptureRules.DecideBrowser(Policy(mode), "break_out", null).RefusalKey); // whatever the mode
    }
}
