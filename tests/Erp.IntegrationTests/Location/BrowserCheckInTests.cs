#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Location;

/// <summary>
/// X1 (CR-247): a check-in in the browser follows the person's location rules (R-3330; FR-HRM-ATT-01, -35 to -37), and the location notice says when it is older than what it tells (R-3333;
/// FR-HRM-PRV-06).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class BrowserCheckInTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Root = LocationRig.Root;
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "geo", services: LocationLogs.AddTo);
        await LocationRig.LicenseAsync(fx, _h.Code);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private Task<Answer> PunchAsync(LocationRig r, string direction, string? reason = null, string? key = null) =>
        _h.PostAsync(r.User, Root + "/punch", new { direction, idempotencyKey = key ?? LocationRig.Key(), reason }, Ct);

    private async Task<(string? State, bool Reason)> PageAsync(LocationRig r)
    {
        var browser = (await _h.GetAsync(r.User, Root + "/my-day", Ct)).Json.GetProperty("browser");
        return (browser.GetProperty("state").GetString(), browser.GetProperty("reasonRequired").GetBoolean());
    }

    private Task<long> CountAsync(LocationRig r) => _h.ScalarAsync<long>("select count(*) from hrm.attendance_events where employment_id = $1", Ct, r.Employment);

    private static string Title(Answer a) => a.Json.GetProperty("title").GetString()!;

    [Fact]
    public async Task FR_HRM_ATT_36_mode_A_takes_no_check_in_in_the_browser_and_the_page_says_so()
    {
        var r = await LocationRig.CreateAsync(_h, LocationRig.Policy("A", reason: false));
        Assert.Equal(("phone", false), await PageAsync(r));
        var refused = await PunchAsync(r, "in");
        Assert.Equal((HttpStatusCode.BadRequest, "errors.hrm.location.browser_not_allowed"), (refused.Status, Title(refused)));
        Assert.Equal(0L, await CountAsync(r));

        // The phone at the site checks in; and while the company takes no positions the rules ask for none, in the browser as on the phone (R-871).
        Assert.Equal(HttpStatusCode.Created, (await r.PunchAsync("in", LocationRig.North(10m))).Status);
        await r.SettingAsync("hrm.att.location_enabled", false);
        Assert.Equal(("open", false), await PageAsync(r));
        r.ClockTo(1, "10:00");
        Assert.Equal(HttpStatusCode.Created, (await PunchAsync(r, "in")).Status);
    }

    [Fact]
    public async Task FR_HRM_ATT_37_mode_B_keeps_a_check_in_in_the_browser_as_an_exception_with_the_reason_and_sends_it_to_the_reviewer()
    {
        var r = await LocationRig.CreateAsync(_h, LocationRig.Policy("B", types: [new { type = "location_unavailable", severity = "medium", route = "supervisor" }]));
        Assert.Equal(("review", true), await PageAsync(r));
        Assert.Equal("errors.hrm.location.reason_required", Title(await PunchAsync(r, "in")));
        Assert.Equal(0L, await CountAsync(r));

        var key = LocationRig.Key();
        var kept = await PunchAsync(r, "in", "The phone is being repaired", key);
        Assert.True(kept.Status == HttpStatusCode.Created, kept.Body);
        Assert.Equal((true, true), (kept.Json.GetProperty("flagged").GetBoolean(), kept.Json.GetProperty("review").GetBoolean()));
        var exception = kept.Json.GetProperty("eventId").GetGuid();
        Assert.Equal(1L, await _h.ScalarAsync<long>("""
            select count(*) from hrm.attendance_exceptions where event_id = $1 and kind = 'location_unavailable' and severity = 'medium' and route = 'supervisor' and status = 'open'
                and reason = 'The phone is being repaired' and distance_m is null and workflow_instance_id is not null
            """, Ct, exception));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.attendance_events where id = $1 and source = 'web' and is_exception and location_result = 'location_unavailable'", Ct, exception));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.location_evidence where employment_id = $1", Ct, r.Employment)); // nothing about a place is known, so nothing is kept
        var inbox = await _h.GetAsync(r.ManagerUser, "/api/wf/inbox", Ct);
        Assert.Contains("hrm.location_exception", inbox.Body, StringComparison.Ordinal);

        // A lost answer sent again is the same punch with the same exception.
        Assert.Equal("already_received", (await PunchAsync(r, "in", "The phone is being repaired", key)).Json.GetProperty("status").GetString());
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.attendance_exceptions where employment_id = $1", Ct, r.Employment));
    }

    [Fact]
    public async Task FR_HRM_ATT_01_a_company_may_switch_browser_check_in_off_and_mode_C_takes_it_as_before()
    {
        var r = await LocationRig.CreateAsync(_h, LocationRig.Policy("C"));
        Assert.Equal(("open", false), await PageAsync(r));
        var open = await PunchAsync(r, "in");
        Assert.True(open.Status == HttpStatusCode.Created, open.Body);
        Assert.False(open.Json.GetProperty("flagged").GetBoolean());
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.attendance_exceptions where employment_id = $1", Ct, r.Employment));

        await r.SettingAsync("hrm.att.web_punch_enabled", false);
        Assert.Equal(("off", false), await PageAsync(r));
        r.ClockTo(1, "10:00");
        var off = await PunchAsync(r, "in");
        Assert.Equal((HttpStatusCode.Forbidden, "errors.hrm.attendance.web_punch_off"), (off.Status, Title(off)));
        Assert.Equal(1L, await CountAsync(r));
        Assert.Equal(HttpStatusCode.Created, (await r.PunchAsync("in", LocationRig.North(10m))).Status); // the phone goes on
    }

    [Fact]
    public async Task FR_HRM_PRV_06_a_notice_older_than_the_last_change_is_named_until_a_new_one_is_published_which_everybody_reads_again()
    {
        var r = await LocationRig.CreateAsync(_h);
        async Task<JsonElement> AgeAsync() => (await _h.GetAsync(r.Org.Hr, $"{Root}/location-notices?companyId={r.Org.Company}", Ct)).Json.GetProperty("outdated");
        // Page by page: a changed purpose is the whole customer's, so the other companies of this customer wait for a new notice too.
        async Task<int> WaitingAsync()
        {
            for (var (page, found) = (1, 0); ; page++)
            {
                var items = (await _h.GetAsync(r.Org.Hr, $"/api/hrm/workspaces/hr?source=location_notice&pageSize=50&page={page}", Ct)).Json.GetProperty("items").EnumerateArray().ToList();
                found += items.Count(i => i.GetProperty("id").GetString() == r.Org.Company.ToString());
                if (items.Count < 50)
                {
                    return found;
                }
            }
        }

        Assert.Equal(JsonValueKind.Null, (await AgeAsync()).ValueKind);
        Assert.Equal(0, await WaitingAsync());

        // Another keeping time than on the day of publication; back to the old one, the notice is right again.
        _h.Clock.Advance(TimeSpan.FromMinutes(2));
        await r.SettingAsync("hrm.att.evidence_retention_months", 12);
        Assert.Equal((false, true), ((await AgeAsync()).GetProperty("purposeChanged").GetBoolean(), (await AgeAsync()).GetProperty("retentionChanged").GetBoolean()));
        Assert.Equal(1, await WaitingAsync());
        _h.Clock.Advance(TimeSpan.FromMinutes(2));
        await r.SettingAsync("hrm.att.evidence_retention_months", 6);
        Assert.Equal(JsonValueKind.Null, (await AgeAsync()).ValueKind);

        // The register: a review, a basis and a note change nothing people were told; the purpose does; the trails have a notice of their own.
        Assert.True((await _h.PostAsync(r.Org.Hr, Root + "/location-purposes/suggested", new { }, Ct)).Status is HttpStatusCode.OK or HttpStatusCode.Created);
        async Task<Answer> EditAsync(string code, string? purpose, string? basis, int? months)
        {
            var row = (await _h.GetAsync(r.Org.Hr, Root + "/location-purposes/register", Ct)).Json.GetProperty("items").EnumerateArray().Single(p => p.GetProperty("code").GetString() == code);
            return await _h.PutAsync(r.Org.Hr, $"{Root}/location-purposes/{row.GetProperty("id").GetGuid()}", new
            {
                purpose = purpose ?? row.GetProperty("purpose").GetString(), legalBasis = basis, retentionMonths = months, accessRoles = new[] { "hr_admin", "line_manager" }, status = "reviewed", rowVersion = row.GetProperty("rowVersion").GetInt64(),
            }, Ct);
        }

        Assert.Equal(HttpStatusCode.OK, (await EditAsync("punch_position", null, "TEST basis", 6)).Status);
        _h.Clock.Advance(TimeSpan.FromMinutes(2));
        await r.PublishNoticeAsync("What we keep now");
        _h.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(HttpStatusCode.OK, (await EditAsync("punch_position", null, "TEST basis, second reading", 6)).Status);
        Assert.Equal(HttpStatusCode.OK, (await EditAsync("work_trail", "TEST another purpose", "TEST basis", 1)).Status);
        Assert.Equal(JsonValueKind.Null, (await AgeAsync()).ValueKind);
        Assert.Equal(HttpStatusCode.OK, (await EditAsync("punch_position", "TEST also to plan routes " + Guid.NewGuid().ToString("N"), "TEST basis", 6)).Status);
        Assert.Equal((true, false), ((await AgeAsync()).GetProperty("purposeChanged").GetBoolean(), (await AgeAsync()).GetProperty("retentionChanged").GetBoolean()));
        Assert.Equal(1, await WaitingAsync());

        // Publishing ends the reminder, and the employee is asked again before the next position.
        _h.Clock.Advance(TimeSpan.FromMinutes(2));
        var version = await r.PublishNoticeAsync("What we do from now on");
        Assert.Equal(JsonValueKind.Null, (await AgeAsync()).ValueKind);
        Assert.Equal(0, await WaitingAsync());
        var asked = await r.PunchAsync("in", LocationRig.North(10m));
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.location.notice_not_acknowledged"), (asked.Status, Title(asked)));
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(r.User, Root + "/location-notice/acknowledge", new { versionNo = version, language = "en" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Created, (await r.PunchAsync("in", LocationRig.North(10m))).Status);
    }
}
