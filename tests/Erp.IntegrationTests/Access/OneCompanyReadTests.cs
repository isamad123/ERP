using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Access;

/// <summary>
/// S1.84b (R-2294; FR-KRN-IAM-12, FR-HRM-POL-04): the rows of a record belong to the company of that record. A person whose role holds for one company reads the versions, lines and
/// history of that company only; another company's are "not found" by id and absent from the list. The same role given for all companies reads both.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class OneCompanyReadTests(TenancyFixture fx)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("hrm.policies")]
    [InlineData("hrm.policy_versions")]
    [InlineData("hrm.policy_assignments")]
    [InlineData("hrm.form_versions")]
    [InlineData("hrm.pay_component_versions")]
    [InlineData("hrm.salary_structure_components")]
    [InlineData("hrm.statutory_tables")]
    [InlineData("hrm.statutory_table_rows")]
    [InlineData("cfg.numbering_voids")]
    [InlineData("doc.template_versions")]
    [InlineData("itg.import_batch_rows")]
    [InlineData("itg.import_batch_errors")]
    [InlineData("itg.report_schedules")]
    [InlineData("itg.report_schedule_runs")]
    [InlineData("wf.workflow_history")]
    [InlineData("org.fiscal_calendars")]
    [InlineData("org.fiscal_periods")]
    [InlineData("org.org_unit_links")]
    public async Task FR_KRN_IAM_12_R2294_a_role_for_one_company_reads_that_companys_rows_only(string table)
    {
        var h = await AccessHarness.ForAsync(fx);
        h.Clock.Reset();
        var (mine, other) = (await h.CompanyAsync(Ct), await h.CompanyAsync(Ct));
        var (myRow, otherRow) = (await IdAsync(h, table, mine), await IdAsync(h, table, other));
        var role = await h.RoleAsync(Ct, [table + ".read"], [("*", "all")]);
        var (limited, everywhere) = (await h.UserAsync(Ct), await h.UserAsync(Ct));
        await h.AssignAsync(limited, role, mine, h.Today.AddDays(-1), null, Ct);
        await h.AssignAsync(everywhere, role, null, h.Today.AddDays(-1), null, Ct);
        var route = "/api/" + table.Replace('.', '/').Replace('_', '-');

        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync(limited, $"{route}/{myRow}", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync(limited, $"{route}/{otherRow}", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync(everywhere, $"{route}/{otherRow}", Ct)).Status);

        var ids = await IdsAsync(h, limited, route);
        Assert.Contains(myRow, ids);
        Assert.DoesNotContain(otherRow, ids);

        // The history of the record is refused the same way, and answers for the person's own company.
        var foreign = await h.GetAsync(limited, $"/api/aud/history/{table}/{otherRow}", Ct);
        Assert.True(foreign.Status is HttpStatusCode.NotFound or HttpStatusCode.Forbidden, $"{foreign.Status} {foreign.Body}");
    }

    [Fact]
    public async Task FR_KRN_IAM_12_R2294_an_administrator_of_one_company_places_no_unit_of_another_in_a_hierarchy()
    {
        var h = await AccessHarness.ForAsync(fx);
        h.Clock.Reset();
        var (mine, other) = (await h.CompanyAsync(Ct), await h.CompanyAsync(Ct));
        var limited = await h.UserAsync(Ct);
        await h.AssignAsync(limited, await h.RoleAsync(Ct, ["org.org_unit_links.create", "org.org_unit_links.read"], [("*", "all")]), mine, h.Today.AddDays(-1), null, Ct);
        foreach (var (company, expected) in new[] { (other, HttpStatusCode.Forbidden), (mine, HttpStatusCode.Created) })
        {
            var hierarchy = (await h.RowAsync("org.org_hierarchies", company, null, Ct))["id"];
            var unit = (await h.RowAsync("org.org_units", company, null, Ct))["id"];
            var made = await h.PostAsync(limited, "/api/org/org-unit-links", new { hierarchyId = hierarchy, unitId = unit, validFrom = h.Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) }, Ct);
            Assert.True(made.Status == expected, $"{made.Status} {made.Body}");
        }
    }

    private static async Task<Guid> IdAsync(AccessHarness h, string table, Guid company)
    {
        // The tables whose company may be empty ("for all companies") are made for one company here.
        var parent = table switch { "hrm.statutory_table_rows" => ("table_id", "hrm.statutory_tables"), "doc.template_versions" => ("template_id", "doc.templates"), _ => default((string Column, string Table)?) };
        Dictionary<string, object?>? values = table == "hrm.statutory_tables" ? new() { ["company_id"] = company } : null;
        if (parent is { } p)
        {
            values = new() { [p.Column] = (await h.RowAsync(p.Table, company, new Dictionary<string, object?> { ["company_id"] = company }, Ct))["id"] };
        }

        return (Guid)(await h.RowAsync(table, company, values, Ct))["id"]!;
    }

    private static async Task<List<Guid>> IdsAsync(AccessHarness h, Guid user, string route)
    {
        var page = await h.GetAsync(user, route + "?limit=200", Ct);
        Assert.True(page.Status == HttpStatusCode.OK, page.Body);
        var items = page.Json.ValueKind == JsonValueKind.Array ? page.Json : page.Json.GetProperty("items");
        return [.. items.EnumerateArray().Select(i => i.GetProperty("id").GetGuid())];
    }
}
