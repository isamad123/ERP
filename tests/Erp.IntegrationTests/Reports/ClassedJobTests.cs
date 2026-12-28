#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Documents;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Reports;

/// <summary>
/// R-3197 (FR-ADM-SEC-05): once a customer classes the job title or the grade, the HR reports, their files and the staff directory show it only to whoever may read that class, and nobody finds a person through
/// it by a filter, a grouping or a search. Until then everything is as before. In a customer of its own, because a class holds for the whole customer.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ClassedJobTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "cjb");
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
    }

    public ValueTask DisposeAsync()
    {
        _h.Clock.Reset();
        return ValueTask.CompletedTask;
    }

    private async Task<string> ExportAsync(Guid user, ReportOrg o, string[] columns)
    {
        var asked = await _h.PostAsync(user, "/api/itg/exports", new
        {
            source = "hrm.rpt_hr_employee_master", query = new { companyId = o.Company }, format = "csv", companyId = o.Company, language = "en", reason = "TEST", columns = columns.Select(c => new { field = c, label = c }).ToArray(),
        }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        await using (var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            await rig.RunUntilIdleAsync(rig.Worker(extra: s => DocumentTestServices.Register(s, _h.FilesRoot)), Ct);
        }

        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var file = await client.GetAsync(new Uri($"/api/itg/exports/{asked.Json.GetProperty("id").GetGuid()}/download", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        return Encoding.UTF8.GetString(await file.Content.ReadAsByteArrayAsync(Ct));
    }

    private Task<Guid> RoleAsync(string code) => _h.RoleIdAsync(code, Ct);

    private static string? Of(JsonElement row, string name) => row.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    [Fact]
    public async Task FR_ADM_SEC_05_FR_HRM_RPT_02_R3197_reports_their_files_and_the_directory_follow_the_class_a_customer_gives_the_job_title_and_the_grade()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (own, colleague) = await o.HireAsync();
        var (subject, _) = await o.HireAsync();
        var title = "Chief" + Guid.NewGuid().ToString("N")[..8];
        var code = "G" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var made = await _h.PostAsync(o.Approver, "/api/hrm/grades", new { companyId = o.Company, code, nameI18n = new { en = "Grade" }, rank = 3, defaults = new { } }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var grade = made.Json.GetProperty("id").GetGuid();
        await _h.ExecAsync("update hrm.employment_assignments set title = $2, grade_id = $3 where employment_id = $1", Ct, subject, title, grade);
        var number = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, subject);
        var plain = await _h.UserAsync(Ct);
        await _h.AssignAsync(plain, await _h.RoleAsync(Ct, ["hrm.reports.hr.read", "hrm.employments.read", "hrm.employment_assignments.read", "hrm.employment_events.read", "hrm.persons.read", "itg.exports.run"], [("*", "all")]),
            null, _h.Today.AddDays(-1), null, Ct);
        await _h.AssignAsync(o.Hr, await _h.RoleAsync(Ct, ["itg.exports.run"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");

        async Task<List<JsonElement>> ReportAsync(Guid user, string report, string more = "")
        {
            var answer = await _h.GetAsync(user, $"/api/hrm/hr-reports/{report}?companyId={o.Company}{more}", Ct);
            Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
            return [.. answer.Json.GetProperty("items").EnumerateArray()];
        }

        async Task<List<JsonElement>> DirectoryAsync(Guid user, string more = "")
        {
            var answer = await _h.GetAsync(user, $"/api/hrm/directory?companyId={o.Company}{more}", Ct);
            Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
            return [.. answer.Json.GetProperty("people").EnumerateArray()];
        }

        async Task CheckAsync(Guid user, bool sees, bool inDirectory)
        {
            foreach (var report in new[] { "employee_master", "movements" })
            {
                var row = (await ReportAsync(user, report, report == "movements" ? "&from=" + ReportOrg.Iso(o.Today.AddDays(-120)) : string.Empty)).First(r => Of(r, "employeeNo") == number);
                Assert.Equal((sees ? title : null, sees ? code : null, sees ? grade.ToString() : null), (Of(row, "title"), Of(row, "gradeCode"), Of(row, "gradeId")));
            }

            Assert.Equal(sees ? 1 : 0, (await ReportAsync(user, "employee_master", $"&gradeId={grade}")).Count);
            Assert.Equal(sees, (await ReportAsync(user, "strength", "&groupBy=grade")).Any(r => Of(r, "code") == code));
            var file = await ExportAsync(user, o, ["employeeNo", "title", "gradeCode"]);
            Assert.True(file.Contains(number, StringComparison.Ordinal) && file.Contains(title, StringComparison.Ordinal) == sees && file.Contains(code, StringComparison.Ordinal) == sees, file);
            Assert.Equal(inDirectory, (await DirectoryAsync(user)).Any(p => Of(p, "title") == title));
            Assert.Equal(inDirectory, (await DirectoryAsync(user, "&search=" + title)).Count == 1);
        }

        await _h.AssignAsync(plain, await RoleAsync("employee"), null, _h.Today.AddDays(-1), null, Ct); // the directory's own right
        await CheckAsync(plain, sees: true, inDirectory: true);
        await CheckAsync(o.Hr, sees: true, inDirectory: true);
        Assert.Contains(await DirectoryAsync(colleague), p => Of(p, "title") == title);

        foreach (var field in new[] { "title", "grade_id" })
        {
            var given = await _h.PostAsync(admin, "/api/cfg/field-classifications", new { resource = "hrm.employment_assignments", fieldKey = field, fieldClass = "salary", reason = "TEST" }, Ct);
            Assert.True(given.Status == HttpStatusCode.Created, given.Body);
        }

        await CheckAsync(plain, sees: false, inDirectory: false);
        await CheckAsync(o.Hr, sees: true, inDirectory: true);
        var people = await DirectoryAsync(colleague);
        Assert.Contains(people, p => Of(p, "employmentId") == subject.ToString()); // a colleague still finds the people
        Assert.Equal([own.ToString()], people.Where(p => Of(p, "title") is not null).Select(p => Of(p, "employmentId"))); // and the title of nobody but themselves, as with their own pay
        Assert.Empty(await DirectoryAsync(colleague, "&search=" + title));
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'hrm.employment_assignments' and actor_user_id = $1", Ct, o.Hr) > 0); // showing it is logged
    }
}
