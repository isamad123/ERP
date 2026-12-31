#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Employments;

/// <summary>
/// The employee record (gap part G3, docs/slices/G3-employee-record.md) through the real API pipeline and a real PostgreSQL: a hire with place of work, grade, cost split and expected end (FR-HRM-EMP-02,
/// lines A2, B141), and a contract's end reaching the employment through an ordinary change (FR-HRM-EMP-09, line B7, R-3837).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class EmploymentRecordTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Employments = "/api/hrm/employments";
    private static readonly TimeZoneInfo Karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_h.Clock.UtcNow, Karachi).DateTime);

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync()
    {
        _h.Clock.Reset();
        return ValueTask.CompletedTask;
    }

    private async Task<(Guid User, Guid Company, (Guid OrgUnit, Guid Branch) Place)> SetUpAsync()
    {
        var company = await _h.CompanyAsync(Ct);
        return (await _h.UserAsync(Ct, null, "hr_admin"), company, await _h.PlaceAsync(company, Ct));
    }

    private async Task<Guid> HireAsync(Guid user, Guid company, (Guid OrgUnit, Guid Branch) place, object? assignment = null, string? expectedEnd = null)
    {
        var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        var answer = await _h.PostAsync(user, Employments, new
        {
            personId = person,
            companyId = company,
            employeeType = "permanent",
            joiningDate = Iso(Today.AddDays(-60)),
            expectedEndDate = expectedEnd,
            assignment = assignment ?? new { orgUnitId = place.OrgUnit, branchId = place.Branch, title = "Officer" },
        }, Ct);
        Assert.True(answer.Status == HttpStatusCode.Created, answer.Body);
        return answer.Json.GetProperty("id").GetGuid();
    }

    private async Task<string?> EndOfAsync(Guid employment) => await _h.ScalarAsync<string>("select coalesce(to_char(expected_end_date, 'YYYY-MM-DD'), '') from hrm.employments where id = $1", Ct, employment);

    private async Task<Answer> ContractAsync(Guid user, Guid employment, DateOnly start, DateOnly? end) =>
        await _h.PostAsync(user, $"{Employments}/{employment}/contracts", new { startDate = Iso(start), endDate = end is { } e ? Iso(e) : null }, Ct);

    [Fact]
    public async Task G3_A2_B141_G1_the_shipped_HR_administrator_alone_reads_the_lists_behind_the_pickers_of_the_employee_pages()
    {
        var (user, company, place) = await SetUpAsync();
        var location = (Guid)(await _h.RowAsync("org.locations", company, null, Ct))["id"]!;
        var grade = (Guid)(await _h.RowAsync("hrm.grades", company, null, Ct))["id"]!;
        foreach (var (address, id) in new[] { ("/api/org/org-units", place.OrgUnit), ("/api/org/branches", place.Branch), ("/api/org/locations", location), ("/api/hrm/grades", grade) })
        {
            var answer = await _h.GetAsync(user, $"{address}?companyId={company}&limit=200", Ct);
            Assert.True(answer.Status == HttpStatusCode.OK, address + " " + answer.Body);
            Assert.Contains(answer.Json.GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetGuid() == id);
        }

        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(user, $"/api/hrm/positions?companyId={company}", Ct)).Status);
    }

    [Fact]
    public async Task G3_A2_B141_FR_HRM_EMP_02_a_hire_keeps_place_of_work_grade_cost_split_and_expected_end()
    {
        var (user, company, place) = await SetUpAsync();
        var location = (Guid)(await _h.RowAsync("org.locations", company, null, Ct))["id"]!;
        var grade = (Guid)(await _h.RowAsync("hrm.grades", company, null, Ct))["id"]!;
        var end = Iso(Today.AddDays(300));
        var id = await HireAsync(user, company, place, new
        {
            orgUnitId = place.OrgUnit, branchId = place.Branch, title = "Officer", locationId = location, gradeId = grade,
            costAllocation = new object[] { new { department = place.OrgUnit, percent = "60" }, new { costCenterRef = "CC-7", percent = "40" } },
        }, end);

        var asOf = await _h.GetAsync(user, $"{Employments}/{id}/as-of", Ct);
        Assert.True(asOf.Status == HttpStatusCode.OK, asOf.Body);
        Web.WebAnswers.Same("employment-as-of-job", asOf.Json, "status", "employeeType", "kind"); // never the day (it is today's); the Employment tab is tested with this answer (R-3441)
        var job = asOf.Json.GetProperty("assignment");
        Assert.Equal(location, job.GetProperty("locationId").GetGuid());
        Assert.Equal(grade, job.GetProperty("gradeId").GetGuid());
        Assert.Equal(end, asOf.Text("expectedEndDate"));
        var shares = job.GetProperty("costAllocation").EnumerateArray().ToList();
        Assert.Equal(2, shares.Count);
        Assert.Contains(shares, s => s.TryGetProperty("cost_center_ref", out var c) && c.GetString() == "CC-7" && s.GetProperty("pct").GetDecimal() == 0.4m);
    }

    [Fact]
    public async Task G3_B7_FR_HRM_EMP_09_the_newest_contract_end_reaches_the_employment_as_a_change_with_its_event()
    {
        var (user, company, place) = await SetUpAsync();
        var id = await HireAsync(user, company, place);
        var first = Today.AddDays(30);

        var saved = await ContractAsync(user, id, Today.AddDays(-60), first);
        Assert.True(saved.Status == HttpStatusCode.Created, saved.Body);
        Assert.Equal("recorded", saved.Text("expectedEnd"));
        Assert.Equal(Iso(first), await EndOfAsync(id));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.employment_events where employment_id = $1 and kind = 'data_correction' and reason_code = 'contract' and status = 'effective'", Ct, id));

        // A renewal moves it on.
        var second = first.AddDays(365);
        var renewal = await _h.PostAsync(user, $"/api/hrm/contracts/{saved.Json.GetProperty("id").GetGuid()}/renew", new { endDate = Iso(second), rowVersion = saved.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(renewal.Status == HttpStatusCode.Created, renewal.Body);
        Assert.Equal(Iso(second), await EndOfAsync(id));

        // A contract without an end after those empties a date that came from a contract.
        var open = await ContractAsync(user, id, second.AddDays(1), null);
        Assert.True(open.Status == HttpStatusCode.Created, open.Body);
        Assert.Equal("recorded", open.Text("expectedEnd"));
        Assert.Equal(string.Empty, await EndOfAsync(id));
    }

    [Fact]
    public async Task G3_B7_a_date_HR_typed_stays_when_an_open_contract_is_entered_and_an_older_contract_changes_nothing()
    {
        var (user, company, place) = await SetUpAsync();
        var typed = Today.AddDays(100);
        var id = await HireAsync(user, company, place, expectedEnd: Iso(typed));

        var open = await ContractAsync(user, id, Today.AddDays(-30), null);
        Assert.True(open.Status == HttpStatusCode.Created, open.Body);
        Assert.Equal(JsonValueKind.Null, open.Json.GetProperty("expectedEnd").ValueKind);
        Assert.Equal(Iso(typed), await EndOfAsync(id));

        var older = await ContractAsync(user, id, Today.AddDays(-60), Today.AddDays(-31));
        Assert.True(older.Status == HttpStatusCode.Created, older.Body);
        Assert.Equal(Iso(typed), await EndOfAsync(id));
    }

    [Fact]
    public async Task G3_B7_FR_XM_32_a_company_that_approves_data_corrections_has_the_contract_end_waiting()
    {
        var (user, company, place) = await SetUpAsync();
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var secondAdmin = await _h.UserAsync(Ct, null, "tenant_admin");
        var held = await _h.PutAsync(admin, "/api/cfg/settings/hrm.employment_events.approval_kinds", new { layer = "company", scopeId = company, value = new[] { "data_correction" }, reason = "test" }, Ct);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        var approved = await _h.PostAsync(secondAdmin, $"/api/iam/maker-checker-requests/{held.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        var id = await HireAsync(user, company, place);

        var saved = await ContractAsync(user, id, Today.AddDays(-60), Today.AddDays(30));
        Assert.True(saved.Status == HttpStatusCode.Created, saved.Body);
        Assert.Equal("waiting", saved.Text("expectedEnd"));
        Assert.Equal(string.Empty, await EndOfAsync(id));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.employment_events where employment_id = $1 and reason_code = 'contract' and status = 'pending_approval'", Ct, id));
    }

    [Fact]
    public async Task G3_B17_FR_HRM_EMP_02_a_customer_adds_a_kind_of_employee_and_a_reason_and_the_shipped_ones_stay()
    {
        var (user, company, place) = await SetUpAsync();
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        async Task<Guid> ListAsync(string code) => await _h.ScalarAsync<Guid>("select id from cfg.option_lists where code = $1", Ct, code);
        var trainee = "trainee_" + Guid.NewGuid().ToString("N")[..6];
        var added = await _h.PostAsync(admin, $"/api/cfg/option-lists/{await ListAsync("hrm.employee_types")}/items", new { code = trainee, label = new { en = "Trainee", ur = "زیر تربیت" } }, Ct);
        Assert.True(added.Status == HttpStatusCode.Created, added.Body);
        var reason = "trainee_intake_" + Guid.NewGuid().ToString("N")[..6];
        var hireReason = await _h.PostAsync(admin, $"/api/cfg/option-lists/{await ListAsync("hrm.reasons_hire")}/items", new { code = reason, label = new { en = "Trainee intake" } }, Ct);
        Assert.True(hireReason.Status == HttpStatusCode.Created, hireReason.Body);

        var catalogue = await _h.GetAsync(user, "/api/hrm/employment-catalogue", Ct);
        Assert.True(catalogue.Status == HttpStatusCode.OK, catalogue.Body);
        var types = catalogue.Json.GetProperty("employeeTypes").EnumerateArray().Select(t => t.GetProperty("code").GetString()).ToList();
        Assert.Contains("permanent", types);
        Assert.Contains(trainee, types);

        var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        object Body(string type, string why) => new { personId = person, companyId = company, employeeType = type, reasonCode = why, joiningDate = Iso(Today.AddDays(-10)), assignment = new { orgUnitId = place.OrgUnit, branchId = place.Branch, title = "Officer" } };
        var unknown = await _h.PostAsync(user, Employments, Body("contractor_nobody_added", "new_hire"), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, unknown.Status);
        var hired = await _h.PostAsync(user, Employments, Body(trainee, reason), Ct);
        Assert.True(hired.Status == HttpStatusCode.Created, hired.Body);
        Assert.Equal(trainee, await _h.ScalarAsync<string>("select employee_type from hrm.employments where id = $1", Ct, hired.Json.GetProperty("id").GetGuid()));
    }

    [Fact]
    public async Task R_3951_FR_XM_30_a_transfer_passes_over_a_contract_end_and_stops_at_any_other_correction_of_that_day()
    {
        var (user, company, place) = await SetUpAsync();
        var there = await _h.CompanyAsync(Ct);
        var therePlace = await _h.PlaceAsync(there, Ct);
        async Task<Answer> TransferAsync(Guid id) => await _h.PostAsync(user, $"{Employments}/{id}/transfer", new
        {
            toCompanyId = there, effectiveDate = Iso(Today), rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.employments where id = $1", Ct, id),
            assignment = new { orgUnitId = therePlace.OrgUnit, branchId = therePlace.Branch, title = "Analyst" },
        }, Ct);

        var contracted = await HireAsync(user, company, place);
        Assert.Equal("recorded", (await ContractAsync(user, contracted, Today, Today.AddDays(90))).Text("expectedEnd"));
        var passed = await TransferAsync(contracted);
        Assert.True(passed.Status == HttpStatusCode.Accepted, passed.Body);

        var corrected = await HireAsync(user, company, place);
        var change = await _h.PostAsync(user, $"{Employments}/{corrected}/events", new
        {
            kind = "data_correction", reasonCode = "contract", effectiveDate = Iso(Today), employment = new { employeeType = "contract" },
            rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.employments where id = $1", Ct, corrected),
        }, Ct);
        Assert.True(change.Status == HttpStatusCode.Created, change.Body);
        var stopped = await TransferAsync(corrected);
        Assert.True(stopped.Status == HttpStatusCode.Conflict, stopped.Body);
        Assert.Contains("transfer", stopped.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task G3_A2_FR_XM_30_a_transfer_takes_an_expected_end_in_the_receiving_company()
    {
        var (user, company, place) = await SetUpAsync();
        var there = await _h.CompanyAsync(Ct);
        var therePlace = await _h.PlaceAsync(there, Ct);
        var id = await HireAsync(user, company, place);
        var version = await _h.ScalarAsync<long>("select row_version from hrm.employments where id = $1", Ct, id);
        object Body(DateOnly end) => new { toCompanyId = there, effectiveDate = Iso(Today), expectedEndDate = Iso(end), rowVersion = version, assignment = new { orgUnitId = therePlace.OrgUnit, branchId = therePlace.Branch, title = "Analyst" } };

        var early = await _h.PostAsync(user, $"{Employments}/{id}/transfer", Body(Today.AddDays(-1)), Ct);
        Assert.True(early.Status == HttpStatusCode.BadRequest, early.Body);
        var moved = await _h.PostAsync(user, $"{Employments}/{id}/transfer", Body(Today.AddDays(200)), Ct);
        Assert.True(moved.Status == HttpStatusCode.Accepted, moved.Body); // a transfer waits for approval by default; the linked employment already holds the date
        Assert.Equal(Iso(Today.AddDays(200)), await EndOfAsync(moved.Json.GetProperty("id").GetGuid()));
    }
}
