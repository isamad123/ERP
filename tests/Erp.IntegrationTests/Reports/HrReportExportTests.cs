#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Documents;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Reports;

/// <summary>
/// The standard HR reports as exportable lists (slice S1.51a, FR-HRM-RPT-02, FR-HRM-RPT-04, FR-ADM-DAT-04) through the real export engine and a worker: the file has the report's rows, a manager's file
/// only the team's (the job asks as the person who requested it), a date of birth the role may not read is not in the file, nothing has a pay or salary column, and a person without the report permission
/// cannot ask.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class HrReportExportTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Exports = "/api/itg/exports";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        await ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<string> ExportAsync(Guid user, ReportOrg o, string code, object query, string[] columns)
    {
        var asked = await _h.PostAsync(user, Exports, new
        {
            source = "hrm.rpt_hr_" + code, query, format = "csv", companyId = o.Company, language = "en", reason = "Workforce review (a personal field is in the file)",
            columns = columns.Select(c => new { field = c, label = c }).ToArray(),
        }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var id = asked.Json.GetProperty("id").GetGuid();
        await using (var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            await rig.RunUntilIdleAsync(rig.Worker(extra: s => DocumentTestServices.Register(s, _h.FilesRoot)), Ct);
        }

        var view = await _h.GetAsync(user, $"{Exports}/{id}", Ct);
        Assert.Equal("done", view.Json.GetProperty("status").GetString());
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var file = await client.GetAsync(new Uri($"{Exports}/{id}/download", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        return Encoding.UTF8.GetString(await file.Content.ReadAsByteArrayAsync(Ct));
    }

    [Fact]
    public async Task S151a_FR_HRM_RPT_02_FR_HRM_RPT_04_the_employee_master_is_exported_as_the_person_who_asked_and_a_manager_gets_only_the_team()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (manager, managerUser) = await o.HireAsync("line_manager");
        var (member, _) = await o.HireAsync(manager: manager);
        var (outsider, _) = await o.HireAsync();
        var birth = o.Today.AddDays(-9000);
        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, member);
        await _h.ExecAsync("update hrm.persons set date_of_birth = $1 where id = $2", Ct, birth, person);

        var catalogue = (await _h.GetAsync(o.Hr, "/api/hrm/report-catalogue", Ct)).Json.GetProperty("entries");
        var entry = catalogue.EnumerateArray().Single(r => r.GetProperty("code").GetString() == "hr.employee_master");
        var columns = entry.GetProperty("columns").EnumerateArray().Select(c => c.GetString()!).ToArray();
        Assert.Equal("hrm.rpt_hr_employee_master", entry.GetProperty("exportType").GetString());
        var query = new { companyId = o.Company };

        await _h.AssignAsync(o.Hr, await _h.RoleAsync(Ct, ["itg.exports.run"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        var all = await ExportAsync(o.Hr, o, "employee_master", query, columns);
        var memberNo = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, member);
        var outsiderNo = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, outsider);
        Assert.Contains(memberNo, all, StringComparison.Ordinal);
        Assert.Contains(outsiderNo, all, StringComparison.Ordinal);
        Assert.Contains(birth.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), all, StringComparison.Ordinal);
        Assert.DoesNotContain("salary", all, StringComparison.OrdinalIgnoreCase);

        await _h.AssignAsync(managerUser, await _h.RoleAsync(Ct, ["itg.exports.run"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct); // the line manager role has no export right of its own
        var team = await ExportAsync(managerUser, o, "employee_master", query, columns);
        Assert.Contains(memberNo, team, StringComparison.Ordinal);
        Assert.DoesNotContain(outsiderNo, team, StringComparison.Ordinal);

        // A reader whose role hides the personal class gets the file without the date of birth.
        var blind = await _h.UserAsync(Ct);
        await _h.AssignAsync(blind, await _h.RoleAsync(Ct, ["hrm.reports.hr.read", "hrm.employments.read", "itg.exports.run"], [("*", "all")], [("hrm.persons", "class:personal", "hidden")]), null, _h.Today.AddDays(-1), null, Ct);
        var hidden = await ExportAsync(blind, o, "employee_master", query, columns);
        Assert.Contains(memberNo, hidden, StringComparison.Ordinal);
        Assert.DoesNotContain(birth.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), hidden, StringComparison.Ordinal);

        // A person without the report permission cannot ask for the file.
        var employee = await _h.UserAsync(Ct, null, "employee");
        var refused = await _h.PostAsync(employee, Exports, new { source = "hrm.rpt_hr_employee_master", query, format = "csv", companyId = o.Company, language = "en", columns = columns.Select(c => new { field = c, label = c }).ToArray() }, Ct);
        Assert.NotEqual(HttpStatusCode.Accepted, refused.Status);
    }
}
