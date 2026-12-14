#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.SelfService;

/// <summary>
/// The HR workspace of slice S1.69b (FR-HRM-WSP-15 to -21, -23) through the real API: the new queue sources with their age and verification state, the workforce tiles whose
/// counts equal their lists, and the data scope of a business partner who sees only their own people. No source reads an amount.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class WorkforceTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Hr = "/api/hrm/workspaces/hr";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed record Rig(ReportOrg Org, Guid HrUser, Guid Partner, Guid PartnerEmployment, Guid Report, Guid ReportUser, Guid Stranger);

    private async Task<Rig> SetUpAsync()
    {
        var o = await ReportOrg.CreateAsync(_h);
        var hrUser = await _h.UserAsync(Ct, null, "hr_admin");
        var scopes = new[] { "hrm.employments", "hrm.attendance_days", "hrm.leave_requests", "hrm.attendance_exceptions", "hrm.service_requests", "hrm.change_requests" }.Select(r => (r, (object)"direct_team")).ToArray();
        var role = await _h.RoleAsync(Ct, ["hrm.workspace.hr", "hrm.employments.read", "hrm.attendance_dashboard.read", "hrm.attendance_days.read", "hrm.leave_requests.read", "hrm.attendance_exceptions.read"], scopes);
        var (partnerEmployment, partner) = await o.HireAsync();
        await _h.AssignAsync(partner, role, null, DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1), null, Ct);
        var (report, reportUser) = await o.HireAsync(manager: partnerEmployment);
        var (stranger, _) = await o.HireAsync();
        return new Rig(o, hrUser, partner, partnerEmployment, report, reportUser, stranger);
    }

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task S169b_FR_HRM_WSP_15_to_17_the_new_hr_queues_list_leave_exceptions_and_changes_with_their_age_and_the_proof_state_and_read_no_amount()
    {
        var r = await SetUpAsync();
        var leave = await _h.RowAsync("hrm.leave_requests", r.Org.Company, new Dictionary<string, object?> { ["employment_id"] = r.Report, ["status"] = "submitted", ["start_date"] = r.Org.Today.AddDays(3).ToDateTime(TimeOnly.MinValue) }, Ct);
        var day = await _h.RowAsync("hrm.attendance_days", r.Org.Company, new Dictionary<string, object?> { ["employment_id"] = r.Report, ["work_date"] = r.Org.Today.AddDays(-2).ToDateTime(TimeOnly.MinValue) }, Ct);
        var exception = await _h.RowAsync("hrm.attendance_exceptions", r.Org.Company, new Dictionary<string, object?> { ["employment_id"] = r.Report, ["attendance_day_id"] = day["id"], ["status"] = "open", ["work_date"] = r.Org.Today.AddDays(-2).ToDateTime(TimeOnly.MinValue) }, Ct);
        var address = await _h.RowAsync("hrm.change_requests", r.Org.Company, new Dictionary<string, object?> { ["employment_id"] = r.Report, ["status"] = "submitted", ["entity_type"] = "address", ["file_ids"] = Array.Empty<Guid>() }, Ct);
        var contact = await _h.RowAsync("hrm.change_requests", r.Org.Company, new Dictionary<string, object?> { ["employment_id"] = r.Report, ["status"] = "submitted", ["entity_type"] = "contact", ["file_ids"] = Array.Empty<Guid>() }, Ct);
        var asked = await _h.PostAsync(r.ReportUser, "/api/hrm/me/service-requests", new { kind = "address_proof", note = "Landlord" }, Ct);
        Assert.Equal(HttpStatusCode.Created, asked.Status);

        JsonElement Item(string source, object id) => _h.GetAsync(r.HrUser, $"{Hr}?source={source}&pageSize=50", Ct).GetAwaiter().GetResult().Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == id.ToString());

        var l = Item("leave_requests", leave["id"]!);
        Assert.Equal("leave", l.GetProperty("kind").GetString());
        Assert.Equal(Iso(r.Org.Today.AddDays(3)), l.GetProperty("due").GetString());
        Assert.Equal(Iso(r.Org.Today.AddDays(-2)), Item("attendance_exceptions", exception["id"]!).GetProperty("since").GetString());
        Assert.Equal("proof_missing", Item("change_requests", address["id"]!).GetProperty("detail").GetString());
        Assert.Equal("not_required", Item("change_requests", contact["id"]!).GetProperty("detail").GetString());
        Assert.Equal(Iso(r.Org.Today), Item("service_requests", asked.Json.GetProperty("id").GetGuid()).GetProperty("since").GetString()); // ageing starts on the company's day

        foreach (var amount in new[] { "gross", "\"amount", "totalNet", "netPay" })
        {
            Assert.DoesNotContain(amount, (await _h.GetAsync(r.HrUser, Hr, Ct)).Body, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task S169b_FR_HRM_WSP_18_the_workforce_tiles_equal_their_lists_and_a_business_partner_sees_only_their_own_people()
    {
        var r = await SetUpAsync();
        await _h.RowAsync("hrm.leave_requests", r.Org.Company, new Dictionary<string, object?> { ["employment_id"] = r.Report, ["status"] = "submitted" }, Ct);
        await _h.RowAsync("hrm.leave_requests", r.Org.Company, new Dictionary<string, object?> { ["employment_id"] = r.Stranger, ["status"] = "submitted" }, Ct);

        var all = await _h.GetAsync(r.HrUser, $"{Hr}/workforce", Ct);
        Assert.True(all.Status == HttpStatusCode.OK, all.Body);
        var sources = (await _h.GetAsync(r.HrUser, Hr, Ct)).Json.GetProperty("sources").EnumerateArray().ToDictionary(s => s.GetProperty("code").GetString()!, s => s.GetProperty("total").GetInt32());
        Assert.Equal(sources["leave_requests"], all.Json.GetProperty("leave").GetProperty("waiting").GetInt32()); // a count equals its list
        Assert.Equal(sources["attendance_exceptions"], all.Json.GetProperty("exceptions").GetProperty("open").GetInt32());
        var dashboard = (await _h.GetAsync(r.HrUser, "/api/hrm/attendance/dashboard", Ct)).Json.GetProperty("totals");
        Assert.Equal(dashboard.GetProperty("present").GetInt32(), all.Json.GetProperty("attendance").GetProperty("present").GetInt32());
        Assert.Equal(dashboard.GetProperty("headcount").GetInt32(), all.Json.GetProperty("attendance").GetProperty("headcount").GetInt32());

        // The business partner's data scope is their own people (themselves and one report), one waiting leave request, not the stranger's.
        var mine = await _h.GetAsync(r.Partner, $"{Hr}/workforce", Ct);
        Assert.True(mine.Status == HttpStatusCode.OK, mine.Body);
        Assert.Equal(2, mine.Json.GetProperty("headcount").GetProperty("total").GetInt32());
        Assert.Equal(1, mine.Json.GetProperty("leave").GetProperty("waiting").GetInt32());
        Assert.True(mine.Json.GetProperty("headcount").GetProperty("total").GetInt32() < all.Json.GetProperty("headcount").GetProperty("total").GetInt32());

        // A tile the caller has no permission for is absent, and the page is closed to people without the workspace.
        var onlyRole = await _h.UserAsync(Ct, null);
        await _h.AssignAsync(onlyRole, await _h.RoleAsync(Ct, ["hrm.workspace.hr", "hrm.employments.read", "hrm.leave_requests.read"], [("*", "all")]), null, DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1), null, Ct);
        var narrow = (await _h.GetAsync(onlyRole, $"{Hr}/workforce", Ct)).Json;
        Assert.Equal(JsonValueKind.Null, narrow.GetProperty("requests").ValueKind);
        Assert.Equal(JsonValueKind.Null, narrow.GetProperty("attendance").ValueKind);
        Assert.Equal(JsonValueKind.Null, narrow.GetProperty("exceptions").ValueKind);
        Assert.Equal(JsonValueKind.Object, narrow.GetProperty("leave").ValueKind);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(r.ReportUser, $"{Hr}/workforce", Ct)).Status);
    }
}
