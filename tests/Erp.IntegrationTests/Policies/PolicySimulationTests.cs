#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Tenancy;
using static Erp.IntegrationTests.Policies.PolicyTestSupport;

namespace Erp.IntegrationTests.Policies;

/// <summary>
/// Simulation of a policy change before activation (slice S1.73a, R-954): FR-HRM-POL-07 (a candidate set or a draft version is tried against
/// current employees and nothing is written), FR-HRM-POL-01 (a declared type is listed, valid and assignable: the mechanism, R-952).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PolicySimulationTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Simulate = "/api/hrm/policies/simulate";
    private AccessHarness _h = null!;
    private Guid _hr;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private DateOnly Today => _h.Today;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        _hr = await _h.UserAsync(Ct, null, "hr_admin");
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Guid> GradeAsync(Guid company, string code, int rank) =>
        (Guid)(await _h.RowAsync("hrm.grades", company, new Dictionary<string, object?> { ["code"] = code + Guid.NewGuid().ToString("N")[..6], ["rank"] = rank, ["defaults"] = "{}" }, Ct))["id"]!;

    private async Task<Guid> HireAsync(Guid company, (Guid OrgUnit, Guid Branch) place, Guid grade)
    {
        var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        var answer = await _h.PostAsync(_hr, "/api/hrm/employments", new
        {
            personId = person, companyId = company, employeeType = "permanent", joiningDate = Iso(Today.AddDays(-300)),
            assignment = new { orgUnitId = place.OrgUnit, branchId = place.Branch, title = "Officer", gradeId = grade },
        }, Ct);
        Assert.True(answer.Status == HttpStatusCode.Created, answer.Body);
        return answer.Json.GetProperty("id").GetGuid();
    }

    private async Task<(Guid Company, Guid Everyone, Guid Senior, Guid Draft, Guid G5, Guid G6, Guid Junior, Guid SeniorEmployee)> RigAsync()
    {
        var company = await _h.CompanyAsync(Ct);
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var second = await _h.UserAsync(Ct, null, "tenant_admin");
        var held = await _h.PutAsync(admin, "/api/cfg/settings/hrm.employment_events.approval_kinds", new { layer = "company", scopeId = company, value = Array.Empty<string>(), reason = "test" }, Ct);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(second, $"/api/iam/maker-checker-requests/{held.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct)).Status);
        var place = await _h.PlaceAsync(company, Ct);
        var g5 = await GradeAsync(company, "G5", 5);
        var g6 = await GradeAsync(company, "G6", 6);
        var from = Today.AddYears(-2);
        var (everyone, _) = await _h.ActivePolicyAsync(_hr, company, "test_leave", new { days = 20 }, from, Ct);
        var (senior, _) = await _h.ActivePolicyAsync(_hr, company, "test_leave", new { days = 30 }, from, Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.ActivateSetAsync(_hr, company, "test_leave", from, Ct, (everyone, 1, []))).Status);
        var junior = await HireAsync(company, place, g5);
        var seniorEmployee = await HireAsync(company, place, g6);
        var draft = await _h.PostAsync(_hr, $"{PolicyTestSupport.Policies}/{everyone}/versions", new { parameters = new { days = 25 } }, Ct);
        Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
        return (company, everyone, senior, draft.Json.GetProperty("id").GetGuid(), g5, g6, junior, seniorEmployee);
    }

    private static JsonElement Item(JsonElement body, Guid employment) =>
        body.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("employmentId").GetGuid() == employment);

    [Fact]
    public async Task FR_HRM_POL_07_a_candidate_set_shows_who_would_change_and_writes_nothing()
    {
        var r = await RigAsync();
        var assignmentsBefore = await _h.ScalarAsync<long>("select count(*) from hrm.policy_assignments where company_id = $1", Ct, r.Company);
        var answer = await _h.PostAsync(_hr, Simulate, new
        {
            companyId = r.Company, policyType = "test_leave", effectiveFrom = Iso(Today),
            assignments = new object[]
            {
                new { policyId = r.Senior, precedence = 1, rule = new { conditions = new[] { new { attribute = "grade", @operator = "in", values = new[] { r.G6 } } } } },
                new { policyId = r.Everyone, precedence = 2, rule = new { conditions = Array.Empty<object>() } },
            },
        }, Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        Assert.Equal(2, answer.Json.GetProperty("total").GetInt32());
        Assert.Equal(1, answer.Json.GetProperty("changed").GetInt32());

        var senior = Item(answer.Json, r.SeniorEmployee);
        Assert.True(senior.GetProperty("changed").GetBoolean());
        Assert.Equal(r.Everyone, senior.GetProperty("before").GetProperty("policies")[0].GetProperty("policyId").GetGuid());
        Assert.Equal(r.Senior, senior.GetProperty("after").GetProperty("policies")[0].GetProperty("policyId").GetGuid());
        Assert.Equal("policy_removed", senior.GetProperty("differences")[0].GetProperty("kind").GetString());
        Assert.False(Item(answer.Json, r.Junior).GetProperty("changed").GetBoolean());

        // Read only: no assignment row was written and the resolution view still shows the set in force.
        Assert.Equal(assignmentsBefore, await _h.ScalarAsync<long>("select count(*) from hrm.policy_assignments where company_id = $1", Ct, r.Company));
        var view = await _h.GetAsync(_hr, $"/api/hrm/policy-resolution?employmentId={r.SeniorEmployee}&policyType=test_leave&date={Iso(Today)}", Ct);
        Assert.Equal(r.Everyone, view.Json.GetProperty("matches")[0].GetProperty("policyId").GetGuid());
    }

    [Fact]
    public async Task FR_HRM_POL_07_a_draft_version_shows_the_changed_parameters_for_named_employees()
    {
        var r = await RigAsync();
        var answer = await _h.PostAsync(_hr, Simulate, new
        {
            companyId = r.Company, policyType = "test_leave", draftVersionId = r.Draft, assignments = (object?)null,
            employmentIds = new[] { r.Junior }, assignmentsFrom = (object?)null,
        }, Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        Assert.Equal(1, answer.Json.GetProperty("total").GetInt32());
        var item = Item(answer.Json, r.Junior);
        Assert.True(item.GetProperty("changed").GetBoolean());
        var difference = item.GetProperty("differences")[0];
        Assert.Equal("version", difference.GetProperty("kind").GetString());
        Assert.Equal("days", difference.GetProperty("parameters")[0].GetString());
    }

    [Fact]
    public async Task FR_HRM_POL_07_needs_a_change_to_simulate_is_refused_for_a_plain_user_and_a_foreign_draft()
    {
        var r = await RigAsync();
        var empty = await _h.PostAsync(_hr, Simulate, new { companyId = r.Company, policyType = "test_leave" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, empty.Status);
        var plain = await _h.UserAsync(Ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(plain, Simulate, new { companyId = r.Company, policyType = "test_leave", draftVersionId = r.Draft }, Ct)).Status);
        var other = await _h.PostAsync(_hr, Simulate, new { companyId = r.Company, policyType = "test_leave", draftVersionId = Guid.NewGuid() }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, other.Status);
    }

    [Fact]
    public async Task FR_HRM_POL_01_a_declared_policy_type_is_listed_checked_against_its_schema_and_assignable()
    {
        var r = await RigAsync();
        var types = await _h.GetAsync(_hr, "/api/hrm/policy-types", Ct);
        var codes = types.Json.GetProperty("items").EnumerateArray().Select(t => t.GetProperty("code").GetString()).ToList();
        Assert.Contains("test_leave", codes);
        Assert.Contains("test_benefit", codes);
        Assert.Contains("leave", codes);
        Assert.Contains("attendance", codes); // carries overtime (S1.29b)
        Assert.Contains("shift", codes);
        Assert.Contains("expense", codes);
        Assert.Contains("loan", codes);
        // Invalid parameters are refused by the declared schema; valid ones activate and assign (the mechanism, with no framework code).
        var bad = await _h.PostAsync(_hr, PolicyTestSupport.Policies, new { companyId = r.Company, policyType = "test_leave", code = "BAD" + Guid.NewGuid().ToString("N")[..6], name = new { en = "Bad", ur = "خراب" }, parameters = new { days = 9999 } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.ActivateSetAsync(_hr, r.Company, "test_leave", Today.AddDays(1), Ct, (r.Everyone, 1, []))).Status);
    }
}
