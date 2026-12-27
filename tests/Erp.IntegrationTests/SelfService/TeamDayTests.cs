using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.SelfService;

/// <summary>
/// The manager's day view of slice S1.69a (FR-HRM-WSP-01, -02, -09, -10, -11) through the real API: the team's status today from the attendance dashboard's one classification
/// (a count equals its list and agrees with the dashboard), never the manager's own record or other teams, contacts only where field security shows them, and the usual refusals.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class TeamDayTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Today = "/api/hrm/team/today";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed record Rig(ReportOrg Org, Guid Manager, Guid ManagerEmployment, Guid Present, Guid PresentUser, Guid OnLeave, Guid Stranger, Guid Hr);

    private async Task<Rig> SetUpAsync()
    {
        var o = await ReportOrg.CreateAsync(_h);
        var started = await o.ShiftAsync("00:00", "23:59");
        var (managerEmployment, manager) = await o.HireAsync("line_manager");
        var (present, presentUser) = await o.HireAsync(manager: managerEmployment);
        var (onLeave, _) = await o.HireAsync(manager: managerEmployment);
        var (stranger, _) = await o.HireAsync();
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        foreach (var e in new[] { managerEmployment, present, onLeave, stranger })
        {
            await o.RosterAsync(e, started, o.Today);
        }

        await o.PunchAsync(present, (ReportOrg.At(o.Today, "00:02"), "in"));
        await o.PunchAsync(stranger, (ReportOrg.At(o.Today, "00:02"), "in"));
        await o.PunchAsync(managerEmployment, (ReportOrg.At(o.Today, "00:02"), "in"));
        await _h.RowAsync("hrm.leave_request_days", o.Company, new Dictionary<string, object?> { ["employment_id"] = onLeave, ["leave_date"] = o.Today.ToDateTime(TimeOnly.MinValue), ["request_status"] = "approved", ["company_id"] = o.Company }, Ct);
        return new Rig(o, manager, managerEmployment, present, presentUser, onLeave, stranger, hr);
    }

    private async Task<Dictionary<Guid, string>> DashboardStatusAsync(Rig r)
    {
        var all = await _h.GetAsync(r.Hr, $"/api/hrm/attendance/dashboard/people?companyId={r.Org.Company}&limit=500", Ct);
        return all.Json.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("employmentId").GetGuid(), i => i.GetProperty("status").GetString()!);
    }

    [Fact]
    public async Task R2600_FR_HRM_WSP_01_FR_KRN_IAM_12_the_team_pages_name_only_people_whose_record_the_viewer_may_read()
    {
        var r = await SetUpAsync();
        var user = await _h.UserAsync(Ct);
        await _h.GiveAsync(user, r.Org.Company, Ct, "hrm.team.read", "hrm.employments.read");
        async Task<List<System.Text.Json.JsonValueKind>> NamesAsync(string path)
        {
            var answer = await _h.GetAsync(user, path, Ct);
            Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
            var items = answer.Json.GetProperty("items").EnumerateArray().ToList();
            Assert.True(items.Count >= 4, answer.Body);
            return [.. items.Select(i => i.GetProperty("name").ValueKind).Distinct()];
        }

        await _h.GiveElsewhereAsync(user, "hr_admin", Ct);
        foreach (var path in new[] { Today, "/api/hrm/team/members" })
        {
            Assert.Equal([System.Text.Json.JsonValueKind.Null], await NamesAsync(path));
        }

        await _h.GiveAsync(user, r.Org.Company, Ct, "hrm.persons.read");
        foreach (var path in new[] { Today, "/api/hrm/team/members" })
        {
            Assert.Equal([System.Text.Json.JsonValueKind.String], await NamesAsync(path));
        }
    }

    [Fact]
    public async Task S169a_FR_HRM_WSP_09_the_team_day_counts_equal_the_lists_agree_with_the_dashboard_and_leave_out_the_manager_and_other_teams()
    {
        var r = await SetUpAsync();
        var answer = await _h.GetAsync(r.Manager, Today, Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        var totals = answer.Json.GetProperty("totals");
        var items = answer.Json.GetProperty("items").EnumerateArray().ToList();
        var ids = items.Select(i => i.GetProperty("employmentId").GetGuid()).ToList();
        Assert.Equal([r.Present, r.OnLeave], ids.OrderBy(i => i == r.Present ? 0 : 1)); // the two reports only: not the manager, not the stranger
        Assert.Equal(2, totals.GetProperty("headcount").GetInt32());
        Assert.Equal(1, totals.GetProperty("present").GetInt32());
        Assert.Equal(1, totals.GetProperty("onLeave").GetInt32());

        // A count equals its list, status by status, and the status is the dashboard's for the same person.
        foreach (var (status, count) in new[] { ("present", 1), ("on_leave", 1), ("absent", 0) })
        {
            var list = await _h.GetAsync(r.Manager, $"{Today}?status={status}", Ct);
            Assert.Equal(count, list.Json.GetProperty("total").GetInt32());
            Assert.Equal(count, list.Json.GetProperty("items").GetArrayLength());
        }

        var dashboard = await DashboardStatusAsync(r);
        foreach (var i in items)
        {
            Assert.Equal(dashboard[i.GetProperty("employmentId").GetGuid()], i.GetProperty("status").GetString());
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(r.Manager, $"{Today}?status=nonsense", Ct)).Status);
    }

    [Fact]
    public async Task S169a_FR_HRM_WSP_09_a_wider_scope_sees_the_wider_team_an_employee_sees_none_and_the_page_size_is_capped()
    {
        var r = await SetUpAsync();
        // HR's scope is the whole company (the shared test database holds many other people), so its count is larger than the manager's two.
        var hr = await _h.GetAsync(r.Hr, $"{Today}?pageSize=100", Ct);
        Assert.True(hr.Status == HttpStatusCode.OK, hr.Body);
        Assert.True(hr.Json.GetProperty("totals").GetProperty("headcount").GetInt32() > 2);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(r.PresentUser, Today, Ct)).Status);
        Assert.Equal(100, (await _h.GetAsync(r.Manager, $"{Today}?pageSize=5000", Ct)).Json.GetProperty("pageSize").GetInt32());
    }

    [Fact]
    public async Task S169a_FR_HRM_WSP_10_a_contact_is_offered_as_a_phone_and_a_work_address_only_when_the_caller_may_read_it_and_the_value_has_the_shape_of_one()
    {
        var r = await SetUpAsync();
        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, r.Present);
        await _h.RowAsync("hrm.person_contacts", Guid.Empty, new Dictionary<string, object?> { ["person_id"] = person, ["kind"] = "mobile", ["value"] = "+92 300 1234567", ["is_primary"] = true }, Ct);
        await _h.RowAsync("hrm.person_contacts", Guid.Empty, new Dictionary<string, object?> { ["person_id"] = person, ["kind"] = "email_work", ["value"] = "someone@example.test", ["is_primary"] = true }, Ct);
        await _h.RowAsync("hrm.person_contacts", Guid.Empty, new Dictionary<string, object?> { ["person_id"] = person, ["kind"] = "email_personal", ["value"] = "private@example.test", ["is_primary"] = false }, Ct);

        var shown = await _h.GetAsync(r.Manager, $"{Today}?status=present", Ct);
        Assert.True(shown.Status == HttpStatusCode.OK, shown.Body);
        var item = Assert.Single(shown.Json.GetProperty("items").EnumerateArray());
        var contact = item.GetProperty("contact");
        Assert.Equal("+92 300 1234567", contact.GetProperty("phone").GetString());
        Assert.Equal("someone@example.test", contact.GetProperty("email").GetString());

        Assert.DoesNotContain("private@example.test", shown.Body, StringComparison.Ordinal); // a personal address is never offered
    }
}
