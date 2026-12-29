using System.Net;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Tenancy.Isolation;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Devices;

/// <summary>
/// R-3190 (FR-HRM-MSEC-09, MOB-81, FR-ADM-SEC-05): a field the customer itself made pay is left out of the pages written by hand too, while the request comes from a phone that has not passed the check of pay;
/// such a phone neither changes nor loses the value. A browser and the same phone after the check are as before. In a customer of its own, because a class holds for the whole customer.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class HiddenPayTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string StepUp = "errors.iam.step_up.required";
    private static readonly TimeZoneInfo Karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");
    private AccessHarness _h = null!;
    private Guid _admin;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_h.Clock.UtcNow, Karachi).DateTime);

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private sealed record Phone(Guid Session, Func<string, Task<Answer>> GetAsync, Func<HttpMethod, string, object?, Task<Answer>> SendAsync);

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "hpy");
        _h.Clock.Reset();
        await Location.LocationRig.LicenseAsync(fx, _h.Code); // the add-on mobile.apps
        _admin = await _h.UserAsync(Ct, null, "tenant_admin");
    }

    public ValueTask DisposeAsync()
    {
        _h.Clock.Reset();
        return ValueTask.CompletedTask;
    }

    /// <summary>A person of HR who may see and change pay, with a phone whose password was not proven again.</summary>
    private async Task<(Guid User, Phone Phone)> PersonAsync()
    {
        var user = await _h.UserAsync(Ct, null, "hr_admin");
        await _h.AssignAsync(user, await _h.RoleAsync(Ct, ["hrm.employments.read", "hrm.employment_assignments.read", "hrm.employment_events.read", "hrm.comp.bands.read", "hrm.salary_bands.read", "hrm.salary_bands.create", "hrm.positions.read"],
            [("*", "all")], [("*", "class:salary", "editable")]), null, _h.Today.AddDays(-1), null, Ct);
        var (_, session, get, send) = await _h.PhoneAsync(user, Ct);
        return (user, new Phone(session, get, send));
    }

    private async Task ClassAsync(string resource, string field)
    {
        var given = await _h.PostAsync(_admin, "/api/cfg/field-classifications", new { resource, fieldKey = field, fieldClass = "salary", reason = "TEST" }, Ct);
        Assert.True(given.Status == HttpStatusCode.Created || given.Text("title") == "errors.field_classes.already_classed", given.Body);
    }

    private Task ProveAsync(Phone phone) => _h.ExecAsync("update iam.sessions set step_up_at = $2 where id = $1", Ct, phone.Session, _h.Clock.UtcNow);

    private Task<long> VersionAsync(Guid employment) => _h.ScalarAsync<long>("select row_version from hrm.employments where id = $1", Ct, employment);

    private Task<decimal> FteAsync(Guid employment) =>
        _h.ScalarAsync<decimal>("select fte from hrm.employment_assignments where employment_id = $1 order by valid_from desc limit 1", Ct, employment);

    private async Task<Guid> HireAsync(Guid user, Guid company, (Guid OrgUnit, Guid Branch) place, decimal fte)
    {
        var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        var hired = await _h.PostAsync(user, "/api/hrm/employments", new
        {
            personId = person, companyId = company, employeeType = "permanent", joiningDate = Iso(Today.AddDays(-100)),
            assignment = new { orgUnitId = place.OrgUnit, branchId = place.Branch, title = "Officer", fte },
        }, Ct);
        Assert.True(hired.Status == HttpStatusCode.Created, hired.Body);
        return hired.Json.GetProperty("id").GetGuid();
    }

    private static void Refused(Answer answer) =>
        Assert.True(answer.Status == HttpStatusCode.Forbidden && answer.Text("title") == StepUp && answer.Text("function") == "hrm.payslip.view", answer.Body);

    [Fact]
    public async Task R3190_FR_HRM_MSEC_09_MOB_81_FR_ADM_SEC_05_the_pages_leave_out_what_the_customer_made_pay_and_a_phone_neither_changes_nor_loses_it()
    {
        var (user, phone) = await PersonAsync();
        var (checker, checkerPhone) = await PersonAsync();
        var company = await _h.CompanyAsync(Ct);
        var place = await _h.PlaceAsync(company, Ct);
        var id = await HireAsync(user, company, place, 0.4m);
        var asOf = $"/api/hrm/employments/{id}/as-of?date={Iso(Today)}";
        var chart = $"/api/hrm/org-chart?companyId={company}";
        string Events(Guid e) => $"/api/hrm/employments/{e}/events";
        string Timeline(Guid e) => $"/api/hrm/employments/{e}/timeline";
        static bool Shows(Answer a) => a.Json.GetProperty("assignment").TryGetProperty("fte", out var v) && v.ValueKind == JsonValueKind.Number;

        // Nothing classed: the phone reads all of it, as before.
        Assert.True(Shows(await phone.GetAsync(asOf)));
        Assert.Equal(HttpStatusCode.OK, (await phone.GetAsync(chart)).Status);

        await ClassAsync("hrm.employment_assignments", "fte");

        // The page stays open and leaves the figure out; a page that asks no field rule asks for the check.
        var left = await phone.GetAsync(asOf);
        Assert.True(left.Status == HttpStatusCode.OK && !Shows(left) && left.Json.GetProperty("assignment").GetProperty("title").GetString() == "Officer", left.Body);
        Refused(await phone.GetAsync(Timeline(id))); // asks by its own design
        Refused(await phone.GetAsync(chart));
        Refused(await phone.GetAsync($"/api/hrm/strength-report/drill?companyId={company}&unitId={place.OrgUnit}"));
        Refused(await phone.SendAsync(HttpMethod.Post, "/api/hrm/org-chart/export", new { companyId = company, format = "csv" }));

        // The browser of the same person at the same moment, before and after the phone: nothing is mixed up.
        Assert.True(Shows(await _h.GetAsync(user, asOf, Ct)));
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(user, chart, Ct)).Status);
        Assert.False(Shows(await phone.GetAsync(asOf)));

        // A change of something else keeps the figure. One that names it asks for the check, and writes nothing.
        async Task<object> TransferAsync(string title, decimal? fte = null) =>
            new { kind = "transfer", reasonCode = "business_need", effectiveDate = Iso(Today), assignment = fte is null ? (object)new { title } : new { title, fte }, rowVersion = await VersionAsync(id) };
        await NoApprovalAsync(company, "promotion"); // a transfer applies at once, a promotion waits
        var moved = await phone.SendAsync(HttpMethod.Post, Events(id), await TransferAsync("Clerk"));
        Assert.True(moved.Status == HttpStatusCode.Created, moved.Body);
        Assert.Equal(0.4m, await FteAsync(id));
        var before = await VersionAsync(id);
        Refused(await phone.SendAsync(HttpMethod.Post, Events(id), await TransferAsync("Head", 0.9m)));
        Assert.Equal((0.4m, before), (await FteAsync(id), await VersionAsync(id)));

        // An approver on such a phone sees the request without the figure and can still decide it; the value comes from the request, not from the phone.
        var other = await HireAsync(user, company, place, 0.5m);
        var asked = await _h.PostAsync(user, Events(other), new { kind = "promotion", reasonCode = "merit", effectiveDate = Iso(Today), assignment = new { title = "Lead", fte = 0.8m }, rowVersion = await VersionAsync(other) }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", Ct, asked.Json.GetProperty("instanceId").GetGuid());
        var page = await checkerPhone.GetAsync($"/api/wf/tasks/{task}");
        Assert.True(page.Status == HttpStatusCode.OK && !page.Body.Contains("0.8", StringComparison.Ordinal), page.Body);
        Refused(await checkerPhone.GetAsync(Timeline(other)));
        Assert.Contains("\"fte\"", (await _h.GetAsync(checker, Timeline(other), Ct)).Body, StringComparison.Ordinal);
        var approved = await checkerPhone.SendAsync(HttpMethod.Post, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" });
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal(0.8m, await FteAsync(other));

        // The check passed: this phone reads and changes it, the other one still does not.
        await ProveAsync(phone);
        Assert.True(Shows(await phone.GetAsync(asOf)));
        Assert.Equal(HttpStatusCode.OK, (await phone.GetAsync(chart)).Status);
        var after = await phone.SendAsync(HttpMethod.Post, Events(id), await TransferAsync("Head", 0.9m));
        Assert.True(after.Status == HttpStatusCode.Created, after.Body);
        Assert.Equal(0.9m, await FteAsync(id));
        Assert.False(Shows(await checkerPhone.GetAsync(asOf)));
    }

    [Fact]
    public async Task R3190_FR_HRM_CMP_01_MOB_81_a_pay_band_leaves_out_the_classed_amount_and_cannot_be_replaced_from_a_phone_that_does_not_see_it()
    {
        var (user, phone) = await PersonAsync();
        var company = await _h.CompanyAsync(Ct);
        var grade = await _h.PostAsync(user, "/api/hrm/grades", new { companyId = company, code = "G" + Guid.NewGuid().ToString("N")[..6], nameI18n = new { en = "Grade" }, rank = 3, defaults = new { } }, Ct);
        Assert.True(grade.Status == HttpStatusCode.Created, grade.Body);
        object Band(int from) => new { companyId = company, gradeId = grade.Json.GetProperty("id").GetGuid(), minimum = 100m, midpoint = 150m, maximum = 200m, validFrom = Iso(Today.AddDays(from)) };
        var made = await _h.PostAsync(user, "/api/hrm/comp/bands", Band(-50), Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);

        await ClassAsync("hrm.salary_bands", "midpoint");
        var path = $"/api/hrm/comp/bands?companyId={company}";
        var row = (await phone.GetAsync(path)).Json.GetProperty("bands")[0];
        Assert.False(row.TryGetProperty("midpoint", out _));
        Assert.Equal(100m, row.GetProperty("minimum").GetDecimal());
        Assert.Equal(150m, (await _h.GetAsync(user, path, Ct)).Json.GetProperty("bands")[0].GetProperty("midpoint").GetDecimal());

        Refused(await phone.SendAsync(HttpMethod.Post, "/api/hrm/comp/bands", Band(-10)));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.salary_bands where company_id = $1", Ct, company));

        await ProveAsync(phone);
        Assert.Equal(150m, (await phone.GetAsync(path)).Json.GetProperty("bands")[0].GetProperty("midpoint").GetDecimal());
        Assert.Equal(HttpStatusCode.Created, (await phone.SendAsync(HttpMethod.Post, "/api/hrm/comp/bands", Band(-10))).Status);
    }

    [Fact]
    public async Task R3190_FR_ADM_SEC_05_a_service_that_asks_no_field_rule_cannot_empty_a_hidden_value_from_a_phone_either()
    {
        var (user, phone) = await PersonAsync();
        var company = await _h.CompanyAsync(Ct);
        object Body(string name, string? colour, long? rowVersion = null) => new
        {
            companyId = company, code = "HP", nameI18n = new { en = name, ur = "رخصت" }, isPaid = true, counting = "working_days", unit = "day", requiresDocument = false, isCompOff = false,
            isUnpaidDeduction = false, colorToken = colour, rowVersion,
        };
        var made = await _h.PostAsync(user, "/api/hrm/leave-types", Body("Leave", "info"), Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var id = made.Json.GetProperty("id").GetGuid();
        var path = $"/api/hrm/leave-types/{id}";
        Task<long> RowAsync() => _h.ScalarAsync<long>("select row_version from hrm.leave_types where id = $1", Ct, id);
        Task<string> ColourAsync() => _h.ScalarAsync<string>("select coalesce(color_token, 'none') from hrm.leave_types where id = $1", Ct, id);

        await ClassAsync("hrm.leave_types", "color_token");
        var emptied = await phone.SendAsync(HttpMethod.Put, path, Body("Leave", string.Empty, await RowAsync()));
        Refused(emptied);
        Assert.Equal("info", await ColourAsync());

        // What does not touch it is saved, with the same value sent again too.
        var renamed = await phone.SendAsync(HttpMethod.Put, path, Body("Holiday", "info", await RowAsync()));
        Assert.True(renamed.Status == HttpStatusCode.OK, renamed.Body);
        Assert.Equal("info", await ColourAsync());

        var browser = await _h.PutAsync(user, path, Body("Holiday", string.Empty, await RowAsync()), Ct);
        Assert.True(browser.Status == HttpStatusCode.OK, browser.Body);
        Assert.Equal("none", await ColourAsync());
    }

    [Fact]
    public void R3190_every_address_and_table_of_the_list_exists()
    {
        var addresses = EndpointInventory.All.Where(e => !e.Generated && !e.Anonymous).Select(e => e.Pattern.TrimEnd('/')).ToList();
        var tables = _h.App.Services.GetRequiredService<ResourceCatalog>();
        foreach (var (path, shown) in Erp.Hrm.Api.PlainTables.Pages.Select(p => (p.Path, p.Tables)))
        {
            Assert.True(addresses.Any(a => a == path || a.StartsWith(path + "/", StringComparison.Ordinal)), path + " leads nowhere");
            foreach (var table in shown)
            {
                var known = tables.Find(table.Table);
                Assert.True(known is not null && table.Columns.All(c => known.Fields.DesignFields.Any(f => f.Key == c)), path + ": " + table);
                var named = table.Names.Keys.Concat(table.Asked).Concat(table.WorkedOut).Where(c => !known!.Fields.DesignFields.Any(f => f.Key == c)).ToList(); // R-3202
                Assert.True(named.Count == 0, path + ": " + table.Table + " has no " + string.Join(", ", named));
            }
        }

        foreach (var copy in Erp.Hrm.Infrastructure.Access.HrmFieldResources.Copies.All)
        {
            Assert.Contains(tables.FieldsOf(copy.Resource), f => f.Key == copy.Key);
            Assert.Contains(tables.FieldsOf(copy.CopyResource), f => f.Key == copy.CopyKey);
        }
    }

    private async Task NoApprovalAsync(Guid company, params string[] kinds)
    {
        var second = await _h.UserAsync(Ct, null, "tenant_admin");
        var held = await _h.PutAsync(_admin, "/api/cfg/settings/hrm.employment_events.approval_kinds", new { layer = "company", scopeId = company, value = kinds, reason = "test" }, Ct);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        var approved = await _h.PostAsync(second, $"/api/iam/maker-checker-requests/{held.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
    }
}
