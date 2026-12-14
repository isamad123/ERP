#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;

namespace Erp.IntegrationTests.Sites;

/// <summary>
/// The fixes of the S1.64a review (`docs/reviews/S1.64-review.md`) through the real API, workflow, jobs and PostgreSQL: the approval of a temporary site covers its
/// boundary (M2; FR-HRM-ATT-29, FR-XM-32), archive, expiry and deactivation never take away days already lived (M3; FR-HRM-ATT-29, -30), and a roster line names the
/// site of the day (M4; FR-HRM-ATT-28).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class SiteReviewTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Root = "/api/hrm/attendance";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static object Circle(decimal lat, decimal lon, decimal radius, string? validFrom = null) =>
        new { shape = "circle", center = new { latitude = lat, longitude = lon }, radiusM = radius, validFrom };

    private async Task<Guid> LocationAsync(ReportOrg o)
    {
        var id = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into org.locations (id, company_id, code, name_i18n, branch_id, address, region_code, time_zone, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, '{"en":"Yard"}', $4, '{}', 'SD', 'Asia/Karachi', now(), $5, now(), $5)
            """, Ct, id, o.Company, "LOC" + Guid.NewGuid().ToString("N")[..8], o.Place.Branch, BaselineSeed.SystemUserId);
        return id;
    }

    private async Task<Guid> ActiveSiteAsync(ReportOrg o)
    {
        var made = await _h.PostAsync(o.Hr, Root + "/sites", new { companyId = o.Company, locationId = await LocationAsync(o), kind = "factory" }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var site = made.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(o.Hr, $"{Root}/sites/{site}/fences", Circle(24.8607m, 67.0011m, 150m), Ct)).Status);
        var on = await _h.PostAsync(o.Hr, $"{Root}/sites/{site}/activate", new { rowVersion = 1 }, Ct);
        Assert.True(on.Status == HttpStatusCode.OK, on.Body);
        return site;
    }

    private async Task<long> VersionAsync(Guid site) => await _h.ScalarAsync<long>("select row_version from hrm.attendance_sites where id = $1", Ct, site);

    private async Task<List<JsonElement>> SitesOfAsync(ReportOrg o, Guid employment, DateOnly day)
    {
        var answer = await _h.GetAsync(o.Hr, $"/api/hrm/employments/{employment}/attendance-sites?asOf={ReportOrg.Iso(day)}", Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        return [.. answer.Json.GetProperty("sites").EnumerateArray()];
    }

    [Trait("Requirement", "FR-HRM-ATT-29")]
    [Fact]
    public async Task FR_HRM_ATT_29_FR_XM_32_review_M2_the_approval_covers_the_boundary_and_an_approved_site_s_boundary_is_HR_s()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var supervisor = await _h.UserAsync(Ct);
        await _h.AssignAsync(supervisor, await _h.RoleAsync(Ct, ["hrm.attendance_sites.temporary", "hrm.geo_fences.manage"], [("*", "all")]), null, o.Today.AddDays(-1), null, Ct);
        var made = await _h.PostAsync(supervisor, Root + "/sites", new { companyId = o.Company, locationId = await LocationAsync(o), kind = "temporary_field", temporary = true, expiresAt = _h.Clock.UtcNow.AddDays(5) }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var site = made.Json.GetProperty("id").GetGuid();

        // The supervisor draws the boundary of their own draft.
        var own = await _h.PostAsync(supervisor, $"{Root}/sites/{site}/fences", Circle(24.9m, 67.2m, 100m), Ct);
        Assert.True(own.Status == HttpStatusCode.Created, own.Body);

        // Someone else's site, permanent or temporary, is HR's.
        var hrSite = await ActiveSiteAsync(o);
        var foreign = await _h.PostAsync(supervisor, $"{Root}/sites/{hrSite}/fences", Circle(24.9m, 67.2m, 100m, ReportOrg.Iso(o.Today.AddDays(1))), Ct);
        Assert.Equal(HttpStatusCode.Conflict, foreign.Status);
        Assert.Contains("errors.hrm.fence.not_yours", foreign.Body, StringComparison.Ordinal);

        // While the approval waits, nobody changes the boundary: not the requester, not HR.
        var sent = await _h.PostAsync(supervisor, $"{Root}/sites/{site}/activate", new { rowVersion = await VersionAsync(site) }, Ct);
        Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
        foreach (var who in new[] { supervisor, o.Hr })
        {
            var waiting = await _h.PostAsync(who, $"{Root}/sites/{site}/fences", Circle(24.9m, 67.2m, 50_000m), Ct);
            Assert.Equal(HttpStatusCode.Conflict, waiting.Status);
            Assert.Contains("errors.hrm.site.not_draft", waiting.Body, StringComparison.Ordinal);
        }

        var fence = await _h.ScalarAsync<Guid>("select id from hrm.geo_fences where site_id = $1", Ct, site);
        var withdraw = await _h.PostAsync(supervisor, $"{Root}/fences/{fence}/withdraw", new { rowVersion = 1 }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, withdraw.Status);

        // An HR administrator approves exactly the one boundary asked for; afterwards only HR changes it.
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' limit 1", Ct, sent.Json.GetProperty("workflowInstanceId").GetGuid());
        var approved = await _h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "ok" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.geo_fences where site_id = $1", Ct, site));
        var after = await _h.PostAsync(supervisor, $"{Root}/sites/{site}/fences", Circle(24.9m, 67.2m, 50_000m, ReportOrg.Iso(o.Today.AddDays(1))), Ct);
        Assert.Equal(HttpStatusCode.Conflict, after.Status);
        Assert.Contains("errors.hrm.fence.not_yours", after.Body, StringComparison.Ordinal);
        var byHr = await _h.PostAsync(o.Hr, $"{Root}/sites/{site}/fences", Circle(24.9m, 67.2m, 200m, ReportOrg.Iso(o.Today.AddDays(1))), Ct);
        Assert.True(byHr.Status == HttpStatusCode.Created, byHr.Body);
    }

    [Trait("Requirement", "FR-HRM-ATT-30")]
    [Fact]
    public async Task FR_HRM_ATT_29_30_review_M3_L4_archive_expiry_and_deactivation_never_take_away_a_day_already_lived()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (employment, _) = await o.HireAsync();
        var first = o.Today;
        var site = await ActiveSiteAsync(o);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(o.Hr, $"{Root}/sites/{site}/applicability", new { kind = "primary", employmentId = employment, precedence = 1, validFrom = ReportOrg.Iso(first) }, Ct)).Status);

        // A second boundary of a site already in force starts tomorrow at the earliest (L4).
        var today2 = await _h.PostAsync(o.Hr, $"{Root}/sites/{site}/fences", Circle(24.87m, 67.01m, 100m, ReportOrg.Iso(first)), Ct);
        Assert.Contains("errors.hrm.fence.change_from_tomorrow", today2.Body, StringComparison.Ordinal);

        // A deactivation starts tomorrow at the earliest: today may already hold punches judged by the site.
        var now = await _h.PostAsync(o.Hr, $"{Root}/sites/{site}/deactivate", new { from = ReportOrg.Iso(first), reason = "Closed", rowVersion = await VersionAsync(site) }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, now.Status);
        Assert.Contains("errors.hrm.site.end_from_tomorrow", now.Body, StringComparison.Ordinal);
        var off = await _h.PostAsync(o.Hr, $"{Root}/sites/{site}/deactivate", new { reason = "Closed", rowVersion = await VersionAsync(site) }, Ct);
        Assert.True(off.Status == HttpStatusCode.OK, off.Body);
        Assert.Equal(ReportOrg.Iso(first.AddDays(1)), off.Json.GetProperty("effectiveTo").GetString());
        Assert.Equal(site, Assert.Single(await SitesOfAsync(o, employment, first)).GetProperty("siteId").GetGuid());

        // Once ended and archived, the days it was in force keep it.
        _h.Clock.Advance(TimeSpan.FromDays(2));
        var archived = await _h.PostAsync(o.Hr, $"{Root}/sites/{site}/archive", new { reason = "Gone", rowVersion = await VersionAsync(site) }, Ct);
        Assert.True(archived.Status == HttpStatusCode.OK, archived.Body);
        Assert.Equal(site, Assert.Single(await SitesOfAsync(o, employment, first)).GetProperty("siteId").GetGuid());
        Assert.Empty(await SitesOfAsync(o, employment, first.AddDays(1)));
    }

    [Trait("Requirement", "FR-HRM-ATT-29")]
    [Fact]
    public async Task FR_HRM_ATT_29_review_M3_the_expiry_job_ends_a_temporary_site_after_the_day_holding_its_expiry()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var made = await _h.PostAsync(o.Hr, Root + "/sites", new { companyId = o.Company, locationId = await LocationAsync(o), kind = "temporary_field", temporary = true, expiresAt = _h.Clock.UtcNow.AddHours(30) }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var site = made.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(o.Hr, $"{Root}/sites/{site}/fences", Circle(24.9m, 67.2m, 100m), Ct)).Status);
        var on = await _h.PostAsync(o.Hr, $"{Root}/sites/{site}/activate", new { rowVersion = await VersionAsync(site) }, Ct);
        Assert.True(on.Status is HttpStatusCode.OK or HttpStatusCode.Accepted, on.Body);
        if (on.Status == HttpStatusCode.Accepted)
        {
            // HR's own temporary site still waits for another HR administrator.
            var other = await _h.UserAsync(Ct, null, "hr_admin");
            var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' limit 1", Ct, on.Json.GetProperty("workflowInstanceId").GetGuid());
            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(other, $"/api/wf/tasks/{task}/approve", new { comment = "ok" }, Ct)).Status);
        }

        var expiryDay = await _h.ScalarAsync<DateOnly>("select (expires_at at time zone 'Asia/Karachi')::date from hrm.attendance_sites where id = $1", Ct, site);
        _h.Clock.Advance(TimeSpan.FromHours(31));
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await rig.QueueAsync("hrm.site_expiry", ct: Ct);
        await rig.RunUntilIdleAsync(rig.Worker(), Ct);
        Assert.Equal("inactive", await _h.ScalarAsync<string>("select status from hrm.attendance_sites where id = $1", Ct, site));
        Assert.Equal(expiryDay.AddDays(1), await _h.ScalarAsync<DateOnly>("select effective_to from hrm.attendance_sites where id = $1", Ct, site));
    }

    [Trait("Requirement", "FR-HRM-ATT-28")]
    [Fact]
    public async Task FR_HRM_ATT_28_review_M4_a_roster_line_names_the_site_of_the_day_which_replaces_the_primary()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (employment, _) = await o.HireAsync();
        var shift = await o.ShiftAsync("09:00", "17:00");
        var usual = await ActiveSiteAsync(o);
        var yard = await ActiveSiteAsync(o);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(o.Hr, $"{Root}/sites/{usual}/applicability", new { kind = "primary", employmentId = employment, precedence = 1, validFrom = ReportOrg.Iso(o.Today) }, Ct)).Status);
        var day = o.Today.AddDays(1);
        var created = await _h.PostAsync(o.Hr, "/api/hrm/rosters", new { companyId = o.Company, name = "Yard " + Guid.NewGuid().ToString("N")[..6], orgUnitId = o.Place.OrgUnit, periodStart = ReportOrg.Iso(day), periodEnd = ReportOrg.Iso(day) }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var roster = created.Json.GetProperty("id").GetGuid();

        // Refused: a site on a day off, a site that does not exist, a site not yet in force.
        var dayOff = await _h.PutAsync(o.Hr, $"/api/hrm/rosters/{roster}/days", new { changes = new[] { new { employmentId = employment, workDate = ReportOrg.Iso(day), dayType = "weekly_off", siteId = (Guid?)yard } } }, Ct);
        Assert.Contains("errors.hrm.roster.day_type_invalid", dayOff.Body, StringComparison.Ordinal);
        var unknown = await _h.PutAsync(o.Hr, $"/api/hrm/rosters/{roster}/days", new { changes = new[] { new { employmentId = employment, workDate = ReportOrg.Iso(day), dayType = "working", shiftId = shift, siteId = Guid.NewGuid() } } }, Ct);
        Assert.Contains("errors.hrm.roster.site_unknown", unknown.Body, StringComparison.Ordinal);
        var draft = await _h.PostAsync(o.Hr, Root + "/sites", new { companyId = o.Company, locationId = await LocationAsync(o), kind = "office" }, Ct);
        var notYet = await _h.PutAsync(o.Hr, $"/api/hrm/rosters/{roster}/days", new { changes = new[] { new { employmentId = employment, workDate = ReportOrg.Iso(day), dayType = "working", shiftId = shift, siteId = draft.Json.GetProperty("id").GetGuid() } } }, Ct);
        Assert.Contains("errors.hrm.roster.site_not_in_force", notYet.Body, StringComparison.Ordinal);

        // Published with the yard: that day the yard replaces the usual primary site; other days keep it.
        var set = await _h.PutAsync(o.Hr, $"/api/hrm/rosters/{roster}/days", new { changes = new[] { new { employmentId = employment, workDate = ReportOrg.Iso(day), dayType = "working", shiftId = shift, siteId = yard } } }, Ct);
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        Assert.Equal(yard, await _h.ScalarAsync<Guid>("select site_id from hrm.roster_lines where roster_id = $1", Ct, roster));
        var published = await _h.PostAsync(o.Hr, $"/api/hrm/rosters/{roster}/publish", new { rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.rosters where id = $1", Ct, roster) }, Ct);
        Assert.True(published.Status == HttpStatusCode.OK, published.Body);
        var that = await SitesOfAsync(o, employment, day);
        Assert.Contains(that, s => s.GetProperty("siteId").GetGuid() == yard && s.GetProperty("role").GetString() == "roster");
        Assert.DoesNotContain(that, s => s.GetProperty("siteId").GetGuid() == usual && s.GetProperty("role").GetString() == "primary");
        Assert.Equal(usual, Assert.Single(await SitesOfAsync(o, employment, o.Today)).GetProperty("siteId").GetGuid());

        // Re-check N1: once the day has begun its site never changes (punches may already have been judged by it); an amendment that leaves the site out keeps it.
        _h.Clock.Advance(TimeSpan.FromDays(1));
        var moved = await _h.PutAsync(o.Hr, $"/api/hrm/rosters/{roster}/days", new { changes = new[] { new { employmentId = employment, workDate = ReportOrg.Iso(day), dayType = "working", shiftId = shift, siteId = usual } }, reason = "Moved" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, moved.Status);
        Assert.Contains("errors.hrm.roster.site_from_tomorrow", moved.Body, StringComparison.Ordinal);
        var cleared = await _h.PutAsync(o.Hr, $"/api/hrm/rosters/{roster}/days", new { changes = new[] { new { employmentId = employment, workDate = ReportOrg.Iso(day), dayType = "working", shiftId = shift, clearSite = true } }, reason = "Cleared" }, Ct);
        Assert.Contains("errors.hrm.roster.site_from_tomorrow", cleared.Body, StringComparison.Ordinal);
        var kept = await _h.PutAsync(o.Hr, $"/api/hrm/rosters/{roster}/days", new { changes = new[] { new { employmentId = employment, workDate = ReportOrg.Iso(day), dayType = "working", shiftId = shift } }, reason = "Same shift" }, Ct);
        Assert.True(kept.Status == HttpStatusCode.OK, kept.Body);
        Assert.Equal(yard, await _h.ScalarAsync<Guid>("select site_id from hrm.roster_lines where roster_id = $1", Ct, roster));
    }
}
