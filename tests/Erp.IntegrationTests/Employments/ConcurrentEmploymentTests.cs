#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Npgsql;

namespace Erp.IntegrationTests.Employments;

/// <summary>
/// Concurrent employments (slice S1.73a instalment 2; FR-HRM-EMP-13, R-956, FR-XM-28, FR-XM-32) through the real API pipeline, the real access engine, the held-change
/// engine and a real PostgreSQL: a second current employment of one person (another company, or the same company with another employee type) is an addition, not main, only
/// while the customer allows it; exactly one is main; choosing another main employment waits for a second person; the only other employment becomes main when the main one ends.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ConcurrentEmploymentTests(TenancyFixture fx) : IAsyncLifetime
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

    private async Task<(Guid Company, (Guid OrgUnit, Guid Branch) Place)> CompanyAsync()
    {
        var company = await _h.CompanyAsync(Ct);
        return (company, await _h.PlaceAsync(company, Ct));
    }

    /// <summary>Turns a company setting on or off: the change waits for a second tenant administrator (the setting asks for approval itself).</summary>
    private async Task SetAsync(string key, Guid company, bool value)
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var second = await _h.UserAsync(Ct, null, "tenant_admin");
        var held = await _h.PutAsync(admin, "/api/cfg/settings/" + key, new { layer = "company", scopeId = company, value, reason = "test" }, Ct);
        Assert.True(held.Status is HttpStatusCode.Accepted or HttpStatusCode.OK, held.Body);
        if (held.Status == HttpStatusCode.Accepted)
        {
            var approved = await _h.PostAsync(second, $"/api/iam/maker-checker-requests/{held.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct);
            Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        }
    }

    private async Task<Guid> PersonAsync() => (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;

    private Task<Answer> HireAsync(Guid user, Guid company, (Guid OrgUnit, Guid Branch) place, Guid person, string type = "permanent", bool? concurrent = null) =>
        _h.PostAsync(user, Employments, new
        {
            personId = person,
            companyId = company,
            employeeType = type,
            joiningDate = Iso(Today.AddDays(-100)),
            concurrent,
            assignment = new { orgUnitId = place.OrgUnit, branchId = place.Branch, title = "Officer" },
        }, Ct);

    private async Task<Guid> HiredAsync(Guid user, Guid company, (Guid OrgUnit, Guid Branch) place, Guid person, string type = "permanent", bool? concurrent = null)
    {
        var made = await HireAsync(user, company, place, person, type, concurrent);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    private Task<bool> PrimaryAsync(Guid employment) => _h.ScalarAsync<bool>("select is_primary from hrm.employments where id = $1", Ct, employment);

    [Fact]
    public async Task FR_HRM_EMP_13_a_concurrent_employment_is_refused_until_the_customer_allows_it_and_then_follows_the_company_and_type_rule()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var (first, place) = await CompanyAsync();
        var (second, there) = await CompanyAsync();
        var person = await PersonAsync();
        var main = await HiredAsync(hr, first, place, person);
        Assert.True(await PrimaryAsync(main));

        // Off (the default): a second employment is refused exactly as before, whether it says concurrent or not.
        Assert.Equal("errors.hrm.employment.already_employed", (await HireAsync(hr, second, there, person)).Text("title"));
        var off = await HireAsync(hr, second, there, person, concurrent: true);
        Assert.Equal(HttpStatusCode.Conflict, off.Status);
        Assert.Equal("errors.hrm.employment.concurrent_off", off.Text("title"));

        await SetAsync("hrm.employments.concurrent_allowed", second, true);
        await SetAsync("hrm.employments.concurrent_allowed", first, true);

        // A concurrent employment needs an existing person and is never a rehire; a person with nothing current has nothing to be concurrent with.
        var newPerson = await _h.PostAsync(hr, Employments, new { person = new { firstName = "Con", lastName = "Current", gender = "female", dateOfBirth = "1990-01-01" }, companyId = second, employeeType = "permanent", joiningDate = Iso(Today.AddDays(-5)), concurrent = true, assignment = new { orgUnitId = there.OrgUnit, branchId = there.Branch, title = "Officer" } }, Ct);
        Assert.Equal("errors.hrm.employment.concurrent_needs_person", newPerson.Json.GetProperty("errors").GetProperty("concurrent")[0].GetString());
        var alone = await HireAsync(hr, second, there, await PersonAsync(), concurrent: true);
        Assert.Equal("errors.hrm.employment.concurrent_no_current", alone.Text("title"));

        // Same company and same type is refused; another type in the same company, or the same type in another company, is allowed and not main.
        Assert.Equal("errors.hrm.employment.concurrent_same_type", (await HireAsync(hr, first, place, person, "permanent", concurrent: true)).Text("title"));
        var otherType = await HiredAsync(hr, first, place, person, "consultant", concurrent: true);
        var otherCompany = await HiredAsync(hr, second, there, person, "permanent", concurrent: true);
        Assert.False(await PrimaryAsync(otherType));
        Assert.False(await PrimaryAsync(otherCompany));
        Assert.True(await PrimaryAsync(main));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.employments where person_id = $1 and is_primary and status in ('pre_joining','active','on_notice')", Ct, person));
        Assert.Equal(3L, await _h.ScalarAsync<long>("select count(*) from hrm.employments where person_id = $1 and status in ('pre_joining','active','on_notice')", Ct, person));

        // Each employment keeps its own number (a series per company), own job details and own events: nothing is combined.
        Assert.Equal(3L, await _h.ScalarAsync<long>("select count(distinct (company_id, employee_no)) from hrm.employments where person_id = $1", Ct, person));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.employment_events where employment_id = $1 and kind = 'hire'", Ct, otherType));

        // The database itself allows one main employment per person at a time.
        var twoMain = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("update hrm.employments set is_primary = true where id = $1", Ct, otherType));
        Assert.Equal("uq_employments_person_id", twoMain.ConstraintName);
    }

    [Fact]
    public async Task FR_HRM_EMP_13_FR_XM_32_choosing_another_main_employment_waits_for_a_second_person_and_never_for_the_one_who_asked()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var employee = await _h.UserAsync(Ct, null, "employee");
        var (first, place) = await CompanyAsync();
        var (second, there) = await CompanyAsync();
        await SetAsync("hrm.employments.concurrent_allowed", first, true);
        await SetAsync("hrm.employments.concurrent_allowed", second, true);
        var person = await PersonAsync();
        var main = await HiredAsync(hr, first, place, person);
        var other = await HiredAsync(hr, second, there, person, "permanent", concurrent: true);

        // The one that is main already, and a person with one employment only, have nothing to change.
        Assert.Equal("errors.hrm.employment.primary_already", (await _h.PostAsync(hr, $"{Employments}/{main}/primary", new { }, Ct)).Text("title"));
        Assert.Equal("errors.hrm.employment.primary_nothing_to_change", (await _h.PostAsync(hr, $"{Employments}/{await HiredAsync(hr, first, place, await PersonAsync())}/primary", new { }, Ct)).Text("title"));
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(employee, $"{Employments}/{other}/primary", new { reason = "mine" }, Ct)).Status);

        // The request is held: nothing moves until another person approves; the requester cannot.
        var asked = await _h.PostAsync(hr, $"{Employments}/{other}/primary", new { reason = "The second company pays the main salary now" }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, asked.Status);
        var request = asked.Json.GetProperty("requestId").GetGuid();
        Assert.True(await PrimaryAsync(main));
        Assert.False(await PrimaryAsync(other));
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(hr, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "mine" }, Ct)).Status);
        Assert.True(await PrimaryAsync(main));

        var approved = await _h.PostAsync(approver, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.False(await PrimaryAsync(main));
        Assert.True(await PrimaryAsync(other));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.employments where person_id = $1 and is_primary and status in ('pre_joining','active','on_notice')", Ct, person));
        var payload = await _h.ScalarAsync<string>("select payload::text from hrm.outbox_messages where event_type = 'hrm.employment.primary_changed' and aggregate_id = $1", Ct, other);
        Assert.Contains(main.ToString(), payload, StringComparison.Ordinal);
        Assert.DoesNotContain("full_name", payload, StringComparison.Ordinal);

        // With approval switched off the change applies at once and moves the flag back.
        await SetAsync("hrm.employments.primary_requires_approval", second, false);
        await SetAsync("hrm.employments.primary_requires_approval", first, false);
        var direct = await _h.PostAsync(hr, $"{Employments}/{main}/primary", new { }, Ct);
        Assert.True(direct.Status == HttpStatusCode.OK, direct.Body);
        Assert.True(await PrimaryAsync(main));
        Assert.False(await PrimaryAsync(other));
    }

    [Fact]
    public async Task FR_HRM_EMP_13_when_the_main_employment_ends_the_only_other_current_one_becomes_main()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var (first, place) = await CompanyAsync();
        var (second, there) = await CompanyAsync();
        await SetAsync("hrm.employments.concurrent_allowed", first, true);
        await SetAsync("hrm.employments.concurrent_allowed", second, true);
        var person = await PersonAsync();
        var main = await HiredAsync(hr, first, place, person);
        var other = await HiredAsync(hr, second, there, person, "permanent", concurrent: true);

        // The main employment's separation takes effect (a separation event dated today, applied by the daily job).
        await _h.ExecAsync("""
            insert into hrm.employment_events
            select r.* from hrm.employment_events t,
                 lateral jsonb_populate_record(null::hrm.employment_events, to_jsonb(t) || jsonb_build_object('id', gen_random_uuid(), 'kind', 'separation', 'reason_code', 'resignation',
                    'status', 'approved', 'effective_date', $2::date, 'changes', '{}'::jsonb, 'corrects_event_id', null, 'workflow_instance_id', null)) r
            where t.employment_id = $1 and t.kind = 'hire'
            """, Ct, main, Today);
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        _h.Clock.Advance(TimeSpan.FromDays(1));
        var worker = rig.Worker();
        await rig.QueueAsync("hrm.employment_events_due", ct: Ct);
        await rig.RunUntilIdleAsync(worker, Ct);

        Assert.Equal("separated", await _h.ScalarAsync<string>("select status from hrm.employments where id = $1", Ct, main));
        Assert.True(await PrimaryAsync(other));
    }
}
