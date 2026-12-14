using System.Text.Json;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Contracts.Attendance;

namespace Erp.UnitTests.Attendance;

/// <summary>
/// Pure rules of attendance sites (slice S1.64a Build items 2 to 4; FR-HRM-ATT-27 to -30, -35 to -44): lifecycle, the version in force, the start of a change, who a site
/// applies to, the <c>attendance_location</c> policy check, and the texts of every key in both languages.
/// </summary>
[Trait("Requirement", "FR-HRM-ATT-30")]
public sealed class SiteUnitTests
{
    private static readonly DateOnly D = new(2027, 3, 10);
    private static readonly string Root = FindRoot();

    private static string FindRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(dir, "Erp.sln")))
        {
            dir = Path.GetDirectoryName(dir)!;
        }

        return dir;
    }

    [Theory]
    [InlineData("draft", "pending", true)]
    [InlineData("draft", "active", true)]
    [InlineData("pending", "active", true)]
    [InlineData("active", "inactive", true)]
    [InlineData("inactive", "archived", true)]
    [InlineData("active", "draft", false)]
    [InlineData("active", "archived", false)]
    [InlineData("archived", "active", false)]
    [InlineData("inactive", "draft", false)]
    public void FR_HRM_ATT_30_the_lifecycle_moves_only_forward(string from, string to, bool allowed) =>
        Assert.Equal(allowed, SiteRules.CanMove(from, to));

    [Fact]
    public void FR_HRM_ATT_29_a_site_validates_only_inside_its_dates_and_before_it_expires()
    {
        var at = new DateTimeOffset(2027, 3, 10, 9, 0, 0, TimeSpan.Zero);
        var active = new SiteState(SiteStatuses.Active, D, null, false, null);
        Assert.True(SiteRules.InForce(active, D, at));
        Assert.False(SiteRules.InForce(active, D.AddDays(-1), at));
        Assert.False(SiteRules.InForce(active with { Status = SiteStatuses.Draft }, D, at));
        Assert.False(SiteRules.InForce(active with { Status = SiteStatuses.Pending }, D, at));
        var ending = new SiteState(SiteStatuses.Inactive, D, D.AddDays(5), false, null);
        Assert.True(SiteRules.InForce(ending, D.AddDays(4), at));
        Assert.False(SiteRules.InForce(ending, D.AddDays(5), at));
        var temporary = new SiteState(SiteStatuses.Active, D, null, true, at.AddHours(2));
        Assert.True(SiteRules.InForce(temporary, D, at.AddHours(1)));
        Assert.False(SiteRules.InForce(temporary, D, at.AddHours(2))); // expired sites validate nothing from the expiry instant
    }

    [Fact]
    public void FR_HRM_ATT_30_the_version_in_force_is_read_per_boundary_and_withdrawn_versions_never_count()
    {
        var a1 = new FenceVersionRow(Guid.NewGuid(), 1, 1, D, D.AddDays(10), false);
        var a2 = new FenceVersionRow(Guid.NewGuid(), 1, 2, D.AddDays(10), null, false);
        var a3 = new FenceVersionRow(Guid.NewGuid(), 1, 3, D.AddDays(20), null, true);
        var b1 = new FenceVersionRow(Guid.NewGuid(), 2, 1, D.AddDays(3), null, false);
        Assert.Equal([a1.Id], SiteRules.InForce([a1, a2, a3, b1], D).Select(v => v.Id));
        Assert.Equal([a1.Id, b1.Id], SiteRules.InForce([a1, a2, a3, b1], D.AddDays(9)).Select(v => v.Id));
        Assert.Equal([a2.Id, b1.Id], SiteRules.InForce([a1, a2, a3, b1], D.AddDays(25)).Select(v => v.Id));
    }

    [Fact]
    public void FR_HRM_ATT_30_a_later_version_never_changes_an_earlier_answer()
    {
        // Property: for any series of changes, each made from a day after the day it is made (R-794), the version judged in force on every earlier day stays the same.
        var random = new Random(164);
        for (var round = 0; round < 200; round++)
        {
            var versions = new List<FenceVersionRow> { new(Guid.NewGuid(), 1, 1, D, null, false) };
            var today = D;
            var answers = new Dictionary<DateOnly, Guid?>();
            for (var change = 0; change < 8; change++)
            {
                today = today.AddDays(random.Next(0, 5));
                for (var day = D; day <= today; day = day.AddDays(1))
                {
                    var now = SiteRules.InForce(versions, day).SingleOrDefault()?.Id;
                    if (answers.TryGetValue(day, out var before))
                    {
                        Assert.Equal(before, now);
                    }

                    answers[day] = now;
                }

                var from = today.AddDays(1 + random.Next(0, 4));
                Assert.Null(SiteRules.NewVersionProblem(from, today, firstVersion: false));
                var (end, withdraw) = SiteRules.Supersede(versions, from);
                versions = [.. versions.Select(v => withdraw.Contains(v.Id) ? v with { Withdrawn = true } : end.Contains(v.Id) ? v with { ValidTo = from } : v)];
                versions.Add(new FenceVersionRow(Guid.NewGuid(), 1, SiteRules.NextVersion(versions, 1), from, null, false));
            }
        }
    }

    [Fact]
    public void FR_HRM_ATT_30_a_first_boundary_may_start_today_and_a_change_only_from_tomorrow()
    {
        Assert.Null(SiteRules.NewVersionProblem(D, D, firstVersion: true));
        Assert.Equal(SiteRules.FenceFromInPast, SiteRules.NewVersionProblem(D.AddDays(-1), D, firstVersion: true));
        Assert.Equal(SiteRules.FenceChangeFromTomorrow, SiteRules.NewVersionProblem(D, D, firstVersion: false));
        Assert.Null(SiteRules.NewVersionProblem(D.AddDays(1), D, firstVersion: false));
    }

    [Fact]
    public void FR_HRM_ATT_30_a_version_number_is_never_reused()
    {
        var versions = new[] { new FenceVersionRow(Guid.NewGuid(), 1, 1, D, D.AddDays(3), false), new FenceVersionRow(Guid.NewGuid(), 1, 2, D.AddDays(3), null, true) };
        Assert.Equal(3, SiteRules.NextVersion(versions, 1));
        Assert.Equal(1, SiteRules.NextVersion(versions, 2));
    }

    [Fact]
    public void FR_HRM_ATT_27_the_primary_site_is_the_lowest_precedence_then_a_named_person_then_the_later_row()
    {
        Guid s1 = Guid.NewGuid(), s2 = Guid.NewGuid(), s3 = Guid.NewGuid(), s4 = Guid.NewGuid();
        var all = new HashSet<Guid> { s1, s2, s3, s4 };
        var matches = new[]
        {
            new ApplicabilityMatch(Guid.NewGuid(), s1, SiteRoles.Primary, 20, false, D),
            new ApplicabilityMatch(Guid.NewGuid(), s2, SiteRoles.Primary, 10, false, D),
            new ApplicabilityMatch(Guid.NewGuid(), s3, SiteRoles.Primary, 10, true, D.AddDays(-30)),
            new ApplicabilityMatch(Guid.NewGuid(), s4, SiteRoles.Secondary, 1, false, D),
        };
        var r = SiteRules.Resolve(matches, null, all);
        Assert.Equal(s3, r.PrimarySiteId); // precedence 10, and the row naming the person wins the tie
        Assert.Equal(new[] { s1, s2, s4 }.Order(), r.SecondarySiteIds.Order());
        Assert.Null(r.RosterSiteId);
    }

    [Fact]
    public void FR_HRM_ATT_28_the_roster_site_of_the_day_replaces_the_primary_and_sites_not_in_force_are_left_out()
    {
        Guid usual = Guid.NewGuid(), day = Guid.NewGuid(), closed = Guid.NewGuid();
        var matches = new[]
        {
            new ApplicabilityMatch(Guid.NewGuid(), usual, SiteRoles.Primary, 1, false, D),
            new ApplicabilityMatch(Guid.NewGuid(), closed, SiteRoles.Primary, 0, false, D),
        };
        var r = SiteRules.Resolve(matches, day, new HashSet<Guid> { usual, day });
        Assert.Equal(day, r.PrimarySiteId);
        Assert.Equal(day, r.RosterSiteId);
        Assert.Equal([usual], r.SecondarySiteIds);
        Assert.Equal(usual, SiteRules.Resolve(matches, closed, new HashSet<Guid> { usual }).PrimarySiteId);
    }

    private static JsonElement Params(string mode = "B", string mock = "flag", bool remote = false, string routes = """[{"fromDistanceM":0,"severity":"low","route":"supervisor"}]""", int tolerance = 10, string types = """["in","out"]""") =>
        JsonDocument.Parse($$"""
            {"mode":"{{mode}}","accuracyThresholdM":50,"defaultRadiusM":100,"toleranceM":{{tolerance}},"allowedEventTypes":{{types}},"offlineAllowed":false,
             "photoRequired":false,"reasonMandatory":true,"mockLocation":"{{mock}}","remoteWork":{{(remote ? "true" : "false")}},"exceptionRoutes":{{routes}},"exceptionTypes":[]}
            """).RootElement.Clone();

    [Trait("Requirement", "FR-HRM-ATT-40")]
    [Fact]
    public void FR_HRM_ATT_40_a_valid_policy_reads_back_and_routes_exceptions_by_distance()
    {
        var p = Params(routes: """[{"fromDistanceM":0,"severity":"low","route":"supervisor"},{"fromDistanceM":500,"severity":"high","route":"hr"}]""");
        Assert.Empty(AttendanceLocationPolicy.Check(p));
        var policy = AttendanceLocationPolicy.Parse(p);
        Assert.True(policy.ChecksFence);
        Assert.Equal("supervisor", policy.RouteFor(120m)!.Route);
        Assert.Equal("hr", policy.RouteFor(500m)!.Route);
        Assert.Equal(["in", "out"], policy.AllowedEventTypes);
    }

    [Trait("Requirement", "FR-HRM-ATT-44")]
    [Theory]
    [InlineData("B", "block", false, "mockLocation", AttendanceLocationPolicy.BlockOnlyStrict)]
    [InlineData("C", "block", false, "mockLocation", AttendanceLocationPolicy.BlockOnlyStrict)]
    [InlineData("A", "flag", true, "mode", AttendanceLocationPolicy.RemoteMode)]
    [InlineData("D", "flag", true, "mode", AttendanceLocationPolicy.RemoteMode)]
    public void FR_HRM_ATT_44_remote_workers_are_on_B_or_C_and_only_mode_A_blocks_a_faked_position(string mode, string mock, bool remote, string path, string key) =>
        Assert.Equal([key], AttendanceLocationPolicy.Check(Params(mode, mock, remote))[path]);

    [Fact]
    public void FR_HRM_ATT_40_routes_are_needed_for_B_and_D_rise_by_distance_and_event_types_are_listed_once()
    {
        Assert.Equal([AttendanceLocationPolicy.RoutesNeeded], AttendanceLocationPolicy.Check(Params("D", routes: "[]"))["exceptionRoutes"]);
        Assert.Empty(AttendanceLocationPolicy.Check(Params("A", "block", routes: "[]")));
        Assert.Empty(AttendanceLocationPolicy.Check(Params("C", remote: true, routes: "[]")));
        Assert.Equal([AttendanceLocationPolicy.RoutesOrder], AttendanceLocationPolicy.Check(Params(routes:
            """[{"fromDistanceM":100,"severity":"low","route":"supervisor"},{"fromDistanceM":100,"severity":"high","route":"hr"}]"""))["exceptionRoutes[1].fromDistanceM"]);
        Assert.Equal([AttendanceLocationPolicy.EventTypeRepeated], AttendanceLocationPolicy.Check(Params(types: """["in","in"]"""))["allowedEventTypes"]);
        Assert.Equal([AttendanceLocationPolicy.ToleranceAboveRadius], AttendanceLocationPolicy.Check(Params(tolerance: 101))["toleranceM"]);
    }

    [Fact]
    public void FR_HRM_ROL_01_every_site_key_and_permission_has_a_text_in_both_languages()
    {
        static Dictionary<string, string> Read(string path) => JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))!;
        var en = Read(Path.Combine(Root, "src/Modules/Hrm/Erp.Hrm.Contracts/Attendance/Localization/sites.en.json"));
        var ur = Read(Path.Combine(Root, "src/Modules/Hrm/Erp.Hrm.Contracts/Attendance/Localization/sites.ur.json"));
        Assert.Equal(en.Keys.Order(StringComparer.Ordinal), ur.Keys.Order(StringComparer.Ordinal));
        Assert.All(SitePermissions.HandWritten, c => Assert.True(en.ContainsKey("permissions." + c), c));
        var keys = typeof(SiteRules).GetFields().Where(f => f.IsLiteral && f.FieldType == typeof(string)).Select(f => (string)f.GetRawConstantValue()!).Where(k => k.StartsWith("errors.", StringComparison.Ordinal));
        Assert.All(keys, k => Assert.True(en.ContainsKey(k), k));
        var geoEn = Read(Path.Combine(Root, "src/Platform/Erp.Kernel.Contracts/Geo/Localization/geo.en.json"));
        var geoKeys = typeof(Erp.Kernel.Application.Geo.GeoRules).GetFields().Where(f => f.IsLiteral && f.FieldType == typeof(string)).Select(f => (string)f.GetRawConstantValue()!).Where(k => k.StartsWith("errors.", StringComparison.Ordinal));
        Assert.All(geoKeys, k => Assert.True(geoEn.ContainsKey(k), k));
    }
}
