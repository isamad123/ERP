#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Leave;

/// <summary>
/// The phone's own-leave reads of slice S1.68b (Build items 8 and 10; FR-HRM-MOB-50, MOB-52, LVE-01 to -06, MUX-09; R-1070), through the real API pipeline, access engine and
/// PostgreSQL: the summary gives each leave type's balance, what waits for a decision, the open lots that expire, the policy in force and the holidays, only for the signed-in
/// person; the history lists the person's own requests newest first with filters, a page, a status chip and the actions still open. Another person's request never appears.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class MyLeaveTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Summary = "/api/hrm/me/leave/summary";
    private const string History = "/api/hrm/me/leave/requests";
    private const string Requests = "/api/hrm/leave-requests";
    private static readonly TimeZoneInfo Karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_h.Clock.UtcNow, Karachi).DateTime);

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.ResetClearOfYearEnd(20); // the balances are granted in one leave year and the leave is asked for up to 20 days ahead
    }

    public ValueTask DisposeAsync()
    {
        _h.Clock.Reset();
        return ValueTask.CompletedTask;
    }

    private sealed record Org(Guid Company, (Guid OrgUnit, Guid Branch) Place, Guid Admin);

    private sealed record Staff(Guid Employment, Guid User, Guid Manager, Guid ManagerUser);

    private async Task<Org> OrgAsync()
    {
        var company = await _h.CompanyAsync(Ct);
        return new Org(company, await _h.PlaceAsync(company, Ct), await _h.UserAsync(Ct, null, "hr_admin"));
    }

    private async Task<Guid> HireAsync(Org o, Guid user, Guid? manager = null)
    {
        var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        var answer = await _h.PostAsync(o.Admin, "/api/hrm/employments", EmploymentTestSupport.HireBody(o.Company, o.Place, person: person, joining: Iso(Today.AddYears(-2)), manager: manager), Ct);
        Assert.True(answer.Status == HttpStatusCode.Created, answer.Body);
        var id = answer.Json.GetProperty("id").GetGuid();
        await _h.ExecAsync("update hrm.employments set user_ref = $2 where id = $1", Ct, id, user);
        return id;
    }

    private async Task<Staff> StaffAsync(Org o)
    {
        var managerUser = await _h.UserAsync(Ct, null, "line_manager");
        var manager = await HireAsync(o, managerUser);
        var user = await _h.UserAsync(Ct, null, "employee");
        return new Staff(await HireAsync(o, user, manager), user, manager, managerUser);
    }

    private async Task<Guid> TypeAsync(Org o, string code)
    {
        var body = new Dictionary<string, object?>
        {
            ["companyId"] = o.Company, ["code"] = code, ["nameI18n"] = new { en = "Leave " + code, ur = "رخصت " + code }, ["isPaid"] = true, ["counting"] = "working_days",
            ["unit"] = "half_day", ["requiresDocument"] = false, ["isCompOff"] = false, ["isUnpaidDeduction"] = false,
        };
        var answer = await _h.PostAsync(o.Admin, "/api/hrm/leave-types", body, Ct);
        Assert.True(answer.Status == HttpStatusCode.Created, answer.Body);
        return answer.Json.GetProperty("id").GetGuid();
    }

    private async Task PolicyAsync(Org o, params string[] codes)
    {
        var from = new DateOnly(Today.Year - 4, 1, 1);
        var rules = codes.Select(c => new Dictionary<string, object?> { ["leaveType"] = c, ["entitlement"] = new { model = "manual" } }).ToArray();
        var (policy, _) = await _h.ActivePolicyAsync(o.Admin, o.Company, "leave", new { types = rules }, from, Ct);
        var set = await _h.ActivateSetAsync(o.Admin, o.Company, "leave", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = new[] { "permanent" } }]));
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
    }

    private async Task GrantAsync(Org o, Guid employment, Guid type, decimal quantity, DateOnly? expires = null)
    {
        var answer = await _h.PostAsync(o.Admin, $"/api/hrm/employments/{employment}/leave-ledger",
            new { leaveTypeId = type, kind = "grant", quantity, entryDate = Iso(Today), expiresOn = expires is { } e ? Iso(e) : null, reason = "Granted for the test" }, Ct);
        Assert.True(answer.Status == HttpStatusCode.Created, answer.Body);
    }

    private async Task<Guid> ApplyAsync(Guid user, Guid type, DateOnly start, DateOnly? end = null, bool submit = true)
    {
        var answer = await _h.PostAsync(user, Requests, new { leaveTypeId = type, startDate = Iso(start), endDate = Iso(end ?? start), submit, reason = "For the test" }, Ct);
        Assert.True((int)answer.Status is >= 200 and < 300, answer.Body);
        return answer.Json.GetProperty("id").GetGuid();
    }

    private static JsonElement TypeOf(JsonElement summary, string code) =>
        summary.GetProperty("balances").EnumerateArray().Single(b => b.GetProperty("code").GetString() == code);

    [Trait("Requirement", "FR-HRM-MOB-50")]
    [Fact]
    public async Task FR_HRM_MOB_50_the_summary_gives_balance_pending_expiring_and_policy_of_the_signed_in_person_only()
    {
        var o = await OrgAsync();
        var s = await StaffAsync(o);
        var annual = await TypeAsync(o, "MANN");
        var casual = await TypeAsync(o, "MCAS");
        await PolicyAsync(o, "MANN", "MCAS");
        await GrantAsync(o, s.Employment, annual, 10m);
        await GrantAsync(o, s.Employment, casual, 4m, expires: Today.AddDays(5));
        await ApplyAsync(s.User, annual, Today.AddDays(1)); // one day waiting for a decision

        var answer = await _h.GetAsync(s.User, Summary, Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        Assert.Equal(s.Employment, answer.Json.GetProperty("employmentId").GetGuid());
        var a = TypeOf(answer.Json, "MANN");
        Assert.Equal(10m, a.GetProperty("balance").GetDecimal());
        Assert.Equal(1m, a.GetProperty("pending").GetDecimal());
        Assert.Equal(1, a.GetProperty("pendingRequests").GetInt32());
        Assert.Equal("half_day", a.GetProperty("unit").GetString());
        Assert.Equal("manual", a.GetProperty("policy").GetProperty("model").GetString());
        Assert.Equal(JsonValueKind.Null, a.GetProperty("noPolicy").ValueKind);
        var c = TypeOf(answer.Json, "MCAS");
        Assert.Equal(4m, c.GetProperty("balance").GetDecimal());
        var lot = Assert.Single(c.GetProperty("expiring").EnumerateArray());
        Assert.Equal(4m, lot.GetProperty("quantity").GetDecimal());
        Assert.Equal(Iso(Today.AddDays(5)), lot.GetProperty("expiresOn").GetString());
        Assert.Empty(a.GetProperty("expiring").EnumerateArray());

        // A colleague is another person: their own summary has no balance of the employee's.
        var colleagueUser = await _h.UserAsync(Ct, null, "employee");
        var colleague = await HireAsync(o, colleagueUser, s.Manager);
        var other = await _h.GetAsync(colleagueUser, Summary, Ct);
        Assert.True(other.Status == HttpStatusCode.OK, other.Body);
        Assert.Equal(colleague, other.Json.GetProperty("employmentId").GetGuid());
        Assert.Equal(0m, TypeOf(other.Json, "MANN").GetProperty("balance").GetDecimal());
    }

    [Trait("Requirement", "FR-HRM-MOB-50")]
    [Fact]
    public async Task FR_HRM_MOB_50_a_user_with_no_employment_and_another_persons_employment_are_not_found()
    {
        var o = await OrgAsync();
        var s = await StaffAsync(o);
        await PolicyAsync(o, "MNOP");
        var stranger = await _h.UserAsync(Ct, null, "employee");
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(stranger, Summary, Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(stranger, History, Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(stranger, $"{Summary}?employmentId={s.Employment}", Ct)).Status);
        var colleagueUser = await _h.UserAsync(Ct, null, "employee");
        await HireAsync(o, colleagueUser, s.Manager);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(colleagueUser, $"{History}?employmentId={s.Employment}", Ct)).Status);
    }

    [Trait("Requirement", "FR-HRM-MOB-52")]
    [Fact]
    public async Task FR_HRM_MOB_52_the_history_lists_own_requests_newest_first_with_chip_actions_filters_and_a_page()
    {
        var o = await OrgAsync();
        var s = await StaffAsync(o);
        var annual = await TypeAsync(o, "HANN");
        var casual = await TypeAsync(o, "HCAS");
        await PolicyAsync(o, "HANN", "HCAS");
        await GrantAsync(o, s.Employment, annual, 10m);
        await GrantAsync(o, s.Employment, casual, 10m);
        var waiting = await ApplyAsync(s.User, annual, Today.AddDays(1));
        var draft = await ApplyAsync(s.User, casual, Today.AddDays(8), submit: false);
        var colleagueUser = await _h.UserAsync(Ct, null, "employee");
        var colleague = await HireAsync(o, colleagueUser, s.Manager);
        await GrantAsync(o, colleague, annual, 10m);
        await ApplyAsync(colleagueUser, annual, Today.AddDays(2)); // someone else's request: never in this person's list

        var all = await _h.GetAsync(s.User, History, Ct);
        Assert.True(all.Status == HttpStatusCode.OK, all.Body);
        Assert.Equal(2, all.Json.GetProperty("total").GetInt32());
        var items = all.Json.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal([draft, waiting], items.Select(i => i.GetProperty("id").GetGuid()).ToArray()); // newest start date first
        Assert.Equal("draft", items[0].GetProperty("chip").GetString());
        Assert.Equal(["submit", "edit", "cancel"], items[0].GetProperty("actions").EnumerateArray().Select(a => a.GetString()).ToArray());
        Assert.Equal("pending", items[1].GetProperty("chip").GetString());
        Assert.Equal("submitted", items[1].GetProperty("status").GetString());
        Assert.Equal(["withdraw"], items[1].GetProperty("actions").EnumerateArray().Select(a => a.GetString()).ToArray());
        Assert.Equal("Leave HANN", items[1].GetProperty("leaveTypeName").GetProperty("en").GetString());

        var byStatus = await _h.GetAsync(s.User, $"{History}?status=draft", Ct);
        Assert.Equal(draft, Assert.Single(byStatus.Json.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        var byType = await _h.GetAsync(s.User, $"{History}?leaveTypeId={annual}", Ct);
        Assert.Equal(waiting, Assert.Single(byType.Json.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        var byRange = await _h.GetAsync(s.User, $"{History}?from={Iso(Today.AddDays(7))}&to={Iso(Today.AddDays(20))}", Ct);
        Assert.Equal(draft, Assert.Single(byRange.Json.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        var page = await _h.GetAsync(s.User, $"{History}?limit=1&offset=1", Ct);
        Assert.Equal(2, page.Json.GetProperty("total").GetInt32());
        Assert.Equal(waiting, Assert.Single(page.Json.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());

        var badStatus = await _h.GetAsync(s.User, $"{History}?status=bogus", Ct);
        Assert.True(badStatus.Status == HttpStatusCode.BadRequest, badStatus.Body);
        Assert.Contains("errors.hrm.leave.my.status_invalid", badStatus.Body, StringComparison.Ordinal);
        var badRange = await _h.GetAsync(s.User, $"{History}?from={Iso(Today.AddDays(9))}&to={Iso(Today.AddDays(2))}", Ct);
        Assert.True(badRange.Status == HttpStatusCode.BadRequest, badRange.Body);
        Assert.Contains("errors.hrm.leave.my.range_invalid", badRange.Body, StringComparison.Ordinal);
    }
}
