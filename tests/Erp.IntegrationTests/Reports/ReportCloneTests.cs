#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Reports;

/// <summary>
/// Clone a standard report into a saved view (slice S1.69d item 20; FR-HRM-RPT-03; R-1580) through the real API and PostgreSQL: the clone keeps only columns, filters and a sort the report itself offers,
/// is the caller's own, needs the report's permission, and never lists a column the report does not show.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ReportCloneTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Clone = "/api/hrm/report-catalogue/hr.employee_master/clone";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForAsync(fx);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task S169d_FR_HRM_RPT_03_a_standard_report_is_cloned_into_the_callers_own_saved_view_with_only_what_the_report_offers()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var catalogue = (await _h.GetAsync(hr, "/api/hrm/report-catalogue", Ct)).Json.GetProperty("entries").EnumerateArray().Single(e => e.GetProperty("code").GetString() == "hr.employee_master");
        var columns = catalogue.GetProperty("columns").EnumerateArray().Select(c => c.GetString()!).ToList();
        var filters = catalogue.GetProperty("filters").EnumerateArray().Select(c => c.GetString()!).ToList();
        Assert.Contains("status", filters);

        var made = await _h.PostAsync(hr, Clone, new { name = "Active people", columns = columns.Take(3), filters = new Dictionary<string, string> { ["status"] = "active" }, sort = new { column = columns[0], direction = "desc" } }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        Assert.Equal("hrm.report.employee_master", made.Json.GetProperty("listKey").GetString());
        var definition = made.Json.GetProperty("definition");
        Assert.Equal(3, definition.GetProperty("columns").GetArrayLength());
        Assert.Equal("active", definition.GetProperty("filters").GetProperty("status").GetString());
        Assert.Equal("hr.employee_master", definition.GetProperty("clonedFrom").GetString());

        // It is the caller's own view: listed for them, not for another person.
        var mine = await _h.GetAsync(hr, "/api/cfg/saved-views?list=hrm.report.employee_master", Ct);
        Assert.Contains("Active people", mine.Body, StringComparison.Ordinal);
        var other = await _h.UserAsync(Ct, null, "hr_admin");
        Assert.DoesNotContain("Active people", (await _h.GetAsync(other, "/api/cfg/saved-views?list=hrm.report.employee_master", Ct)).Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task S169d_FR_HRM_RPT_03_a_clone_refuses_what_the_report_does_not_offer_and_is_closed_without_the_reports_permission()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var columns = (await _h.GetAsync(hr, "/api/hrm/report-catalogue", Ct)).Json.GetProperty("entries").EnumerateArray().Single(e => e.GetProperty("code").GetString() == "hr.employee_master")
            .GetProperty("columns").EnumerateArray().Select(c => c.GetString()!).ToList();

        async Task<(HttpStatusCode Status, string Body)> TryAsync(object body)
        {
            var r = await _h.PostAsync(hr, Clone, body, Ct);
            return (r.Status, r.Body);
        }

        var none = await TryAsync(new { name = "x", columns = Array.Empty<string>() });
        Assert.Equal(HttpStatusCode.BadRequest, none.Status);
        Assert.Contains("errors.hrm.report.clone.columns_required", none.Body, StringComparison.Ordinal);
        var unknownColumn = await TryAsync(new { name = "x", columns = new[] { "salary" } });
        Assert.Contains("errors.hrm.report.clone.column_unknown", unknownColumn.Body, StringComparison.Ordinal);
        var twice = await TryAsync(new { name = "x", columns = new[] { columns[0], columns[0] } });
        Assert.Contains("errors.hrm.report.clone.column_unknown", twice.Body, StringComparison.Ordinal);
        var unknownFilter = await TryAsync(new { name = "x", columns = new[] { columns[0] }, filters = new Dictionary<string, string> { ["salaryOver"] = "1" } });
        Assert.Contains("errors.hrm.report.clone.filter_unknown", unknownFilter.Body, StringComparison.Ordinal);
        var badSort = await TryAsync(new { name = "x", columns = new[] { columns[0] }, sort = new { column = columns[^1], direction = "up" } });
        Assert.Contains("errors.hrm.report.clone.sort_invalid", badSort.Body, StringComparison.Ordinal);
        var group = await TryAsync(new { name = "x", columns = new[] { columns[0] }, groupBy = "unit" });
        Assert.Contains("errors.hrm.report.clone.group_unsupported", group.Body, StringComparison.Ordinal);
        var noName = await TryAsync(new { name = " ", columns = new[] { columns[0] } });
        Assert.Equal(HttpStatusCode.BadRequest, noName.Status);

        var employee = await _h.UserAsync(Ct, null, "employee");
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(employee, Clone, new { name = "x", columns = new[] { columns[0] } }, Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(hr, "/api/hrm/report-catalogue/att.muster_daily/clone", new { name = "x", columns = new[] { "a" } }, Ct)).Status);
    }
}
