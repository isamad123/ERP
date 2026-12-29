using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Trails;

/// <summary>X1 (CR-247, R-3334, R-3335; completes R-1933): one person's trail assignments are counted together, and a unit that grows past the company's number asks for a second person by itself.</summary>
[Collection(TenancyGroup.Name)]
public sealed class TrailTogetherTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Assignments = TrailRig.Root + "/assignments";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await TrailRig.HarnessAsync(fx);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<List<Guid>> CoveredAsync(TrailRig r, DateOnly day) =>
        [.. (await _h.GetAsync(r.Org.Hr, $"{TrailRig.Root}/people?companyId={r.Org.Company}&date={TrailRig.Iso(day)}", Ct)).Json.GetProperty("people").EnumerateArray().Select(p => p.GetProperty("employmentId").GetGuid())];

    [Trait("Requirement", "FR-XM-32")]
    [Fact]
    public async Task CR_247_R_3334_R_3335_trail_assignments_count_together_and_a_unit_that_grows_waits_for_a_second_person()
    {
        var r = await TrailRig.BareAsync(_h);
        await r.RulesAsync(TrailRig.Rules(r.Org.Company));
        var day = await r.EarliestAsync();
        var unit = await TrailCoverTests.UnitAsync(_h, r);
        var place = (unit, r.Org.Place.Branch);
        var (one, _) = await r.Org.HireAsync(place: place);

        // The number is two: a unit of one person and one named person are made alone, a third person is not.
        var target = r.Named(day, null);
        target.Remove("employmentIds");
        (target["targetKind"], target["orgUnitId"]) = ("unit", unit);
        var made = await _h.PostAsync(r.Org.Hr, Assignments, target, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        await r.AssignAsync(r.Named(day, null, r.Location.Employment));
        var held = await _h.PostAsync(r.Org.Hr, Assignments, r.Named(day, null, r.Location.ManagerEmployment), Ct);
        Assert.Equal((HttpStatusCode.Accepted, 3), (held.Status, held.Json.GetProperty("inAll").GetInt32()));

        // Somebody joins the unit: with them the maker would have assigned three, so they wait and a second person is asked, once.
        var (two, _) = await r.Org.HireAsync(place: place);
        r.Location.ClockTo(day.DayNumber - r.Location.FirstDay.DayNumber, "10:00");
        Assert.Equal([one, r.Location.Employment], (await CoveredAsync(r, day)).OrderBy(e => e == one ? 0 : 1));
        var row = (await _h.GetAsync(r.Org.Hr, $"{Assignments}?companyId={r.Org.Company}", Ct)).Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("targetKind").GetString() == "unit");
        Assert.Equal((1, 0), (row.GetProperty("waitingPeople").GetInt32(), row.GetProperty("employmentIds").GetArrayLength()));
        for (var run = 0; run < 2; run++) // counted for this company: another test of the customer may leave assignments of its own
        {
            await r.RunJobAsync(fx, "hrm.trail_sessions_close");
            Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from iam.maker_checker_requests where action_type = 'hrm.trail.assign' and payload ->> 'companyId' = $1::uuid::text and payload ->> 'maker' is not null", Ct, r.Org.Company));
        }

        var request = (await _h.GetAsync(r.Second, "/api/iam/maker-checker-requests/pending", Ct)).Json.GetProperty("toDecide").EnumerateArray()
            .Single(p => p.GetProperty("details").EnumerateArray().Any(d => d.GetProperty("label").GetString() == "hrm.trail.detail.grown")).GetProperty("id").GetGuid();
        var own = await r.ApproveAsync(r.Org.Hr, request);
        Assert.Equal(HttpStatusCode.Forbidden, own.Status);
        Assert.Contains("errors.hrm.trail.own_approval", own.Body, StringComparison.Ordinal);
        var rejected = await _h.PostAsync(r.Org.Hr, $"/api/iam/maker-checker-requests/{request}/reject", new { reason = "not needed" }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, rejected.Status);
        Assert.Contains("errors.hrm.trail.own_approval", rejected.Body, StringComparison.Ordinal);
        var approved = await r.ApproveAsync(r.Second, request);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);

        // The new version starts on the next working day and covers whoever is in the unit then.
        var next = await _h.ScalarAsync<DateOnly>("select valid_from from hrm.trail_assignments where series_id = $1 and version_no = 2 and created_by = $2 and approved_by = $3", Ct, row.GetProperty("seriesId").GetGuid(), r.Org.Hr, r.Second);
        Assert.Contains(two, await CoveredAsync(r, next));
        Assert.DoesNotContain(two, await CoveredAsync(r, day));
    }
}
