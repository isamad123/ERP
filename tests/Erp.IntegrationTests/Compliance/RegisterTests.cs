using System.Net;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Documents;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.PayRuns;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Compliance;

/// <summary>
/// The generic registers and their templates (slice S1.46a Build item 2, Q3; FR-HRM-CPL-02): a neutral muster roll over the attendance days and a neutral wage register over a finalized pay run, with the
/// columns a template chooses, exported through the export engine as the person who asked; amounts only with the salary field class (GHR-06). Real API, real worker, real PostgreSQL.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class RegisterTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Root = "/api/hrm/compliance";
    private const string Exports = "/api/itg/exports";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string Code() => "REG" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    private static object Column(string field, string label, string? ur = null) => ur is null ? new { field, label = new { en = label } } : new { field, label = new { en = label, ur } };

    private static object Template(Guid company, string kind, object[] columns, string? code = null, string fileType = "csv", long? rowVersion = null, string? registerKind = null) => new
    {
        companyId = company, code, name = new { en = "Register " + code, ur = "رجسٹر" }, registerKind = registerKind ?? kind, fileType, layout = new { columns }, rowVersion,
    };

    private async Task<JsonElement> MakeAsync(Guid user, Guid company, string kind, object[] columns, string fileType = "csv")
    {
        var made = await _h.PostAsync(user, Root + "/templates", Template(company, kind, columns, Code(), fileType), Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json;
    }

    [Fact]
    public async Task S146a_FR_HRM_CPL_02_a_register_template_chooses_columns_from_the_catalogue_and_each_change_makes_a_new_version()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var catalogue = (await _h.GetAsync(o.Hr, Root + "/registers/catalogue?companyId=" + o.Company, Ct)).Json.GetProperty("registers");
        Assert.Contains("presentDays", catalogue.EnumerateArray().Single(r => r.GetProperty("kind").GetString() == "muster_roll").GetProperty("columns").EnumerateArray().Select(c => c.GetString()));
        Assert.Contains("net", catalogue.EnumerateArray().Single(r => r.GetProperty("kind").GetString() == "wage_register").GetProperty("columns").EnumerateArray().Select(c => c.GetString()));

        var made = await MakeAsync(o.Hr, o.Company, "muster_roll", [Column("employeeNo", "Employee no", "نمبر"), Column("presentDays", "Present")]);
        Assert.Equal(1, made.GetProperty("versionNo").GetInt32());
        Assert.Equal("tenant", made.GetProperty("source").GetString());
        Assert.Equal("register", made.GetProperty("kind").GetString());
        var id = made.GetProperty("id").GetGuid();
        var changed = await _h.PutAsync(o.Hr, $"{Root}/templates/{id}", Template(o.Company, "muster_roll", [Column("employeeNo", "No"), Column("absentDays", "Absent"), Column("leaveDays", "Leave")], null, "xlsx", made.GetProperty("rowVersion").GetInt64()), Ct);
        Assert.True(changed.Status == HttpStatusCode.OK, changed.Body);
        Assert.Equal(2, changed.Json.GetProperty("versionNo").GetInt32());
        Assert.Equal("xlsx", changed.Json.GetProperty("fileType").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PutAsync(o.Hr, $"{Root}/templates/{id}", Template(o.Company, "muster_roll", [Column("employeeNo", "No")], null, "csv", made.GetProperty("rowVersion").GetInt64()), Ct)).Status);

        async Task<string> RefusedAsync(object body, string field)
        {
            var refused = await _h.PostAsync(o.Hr, Root + "/templates", body, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
            return refused.Json.GetProperty("errors").GetProperty(field)[0].GetString()!;
        }

        Assert.Equal("errors.hrm.compliance.column_unknown", await RefusedAsync(Template(o.Company, "muster_roll", [Column("gross", "Gross pay")], Code()), "layout")); // no pay column on the muster roll
        Assert.Equal("errors.hrm.compliance.columns_invalid", await RefusedAsync(Template(o.Company, "muster_roll", [Column("employeeNo", "A"), Column("employeeNo", "B")], Code()), "layout"));
        Assert.Equal("errors.hrm.compliance.columns_invalid", await RefusedAsync(Template(o.Company, "muster_roll", [], Code()), "layout"));
        Assert.Equal("errors.hrm.compliance.register_unknown", await RefusedAsync(Template(o.Company, "muster_roll", [Column("employeeNo", "A")], Code(), registerKind: "nothing"), "registerKind"));
        Assert.Equal("errors.hrm.compliance.file_type_invalid", await RefusedAsync(Template(o.Company, "muster_roll", [Column("employeeNo", "A")], Code(), "pdf"), "fileType"));
        Assert.Equal("errors.hrm.compliance.code_taken", await RefusedAsync(Template(o.Company, "muster_roll", [Column("employeeNo", "A")], made.GetProperty("code").GetString()!.ToLowerInvariant()), "code"));
        var returnKind = await _h.PostAsync(o.Hr, Root + "/templates", new { companyId = o.Company, code = Code(), kind = "return", name = new { en = "Return" }, registerKind = "muster_roll", fileType = "csv", layout = new { columns = new[] { Column("employeeNo", "A") } } }, Ct);
        Assert.Equal("errors.hrm.compliance.kind_invalid", returnKind.Json.GetProperty("errors").GetProperty("kind")[0].GetString()); // returns and certificates are the pack's

        // A wage register offers one column per pay component; retiring a template takes it off the lists.
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(o.Hr, Root + "/templates", Template(o.Company, "wage_register", [Column("employeeNo", "No"), Column("component:BASIC", "Basic"), Column("net", "Net")], Code()), Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.DeleteAsync(o.Hr, $"{Root}/templates/{id}", Ct)).Status);
        Assert.DoesNotContain(id, (await _h.GetAsync(o.Hr, Root + "/templates", Ct)).Json.GetProperty("items").EnumerateArray().Select(t => t.GetProperty("id").GetGuid()));
        Assert.Contains(id, (await _h.GetAsync(o.Hr, Root + "/templates?includeInactive=true", Ct)).Json.GetProperty("items").EnumerateArray().Select(t => t.GetProperty("id").GetGuid()));
        var employee = await _h.UserAsync(Ct, null, "employee");
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(employee, Root + "/templates", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(employee, Root + "/templates", Template(o.Company, "muster_roll", [Column("employeeNo", "A")], Code()), Ct)).Status);
    }

    private sealed record Day(ReportOrg Org, DateOnly Date, Guid Manager, Guid ManagerUser, Guid OnTime, Guid Outsider);

    private async Task<Day> AttendanceAsync()
    {
        var o = await ReportOrg.CreateAsync(_h);
        var shift = await o.ShiftAsync("09:00", "18:00");
        var day = o.Today.AddDays(-4);
        var (manager, managerUser) = await o.HireAsync("line_manager");
        var (onTime, _) = await o.HireAsync(manager: manager);
        var (outsider, _) = await o.HireAsync();
        foreach (var e in new[] { onTime, outsider })
        {
            await o.RosterAsync(e, shift, day);
            await o.PunchAsync(e, (ReportOrg.At(day, "09:02"), "in"), (ReportOrg.At(day, "18:00"), "out"));
            await o.ProcessAsync(e, day, day);
        }

        return new Day(o, day, manager, managerUser, onTime, outsider);
    }

    [Fact]
    public async Task S146a_FR_HRM_CPL_02_the_muster_roll_runs_over_the_attendance_days_with_only_the_chosen_columns_and_the_data_scope_of_the_reader()
    {
        var d = await AttendanceAsync();
        var o = d.Org;
        var template = await MakeAsync(o.Hr, o.Company, "muster_roll", [Column("employeeNo", "Employee no", "نمبر"), Column("employeeName", "Name"), Column("presentDays", "Present")]);
        var id = template.GetProperty("id").GetGuid();
        var month = ReportOrg.Iso(new DateOnly(d.Date.Year, d.Date.Month, 1));
        var run = await _h.GetAsync(o.Hr, $"{Root}/registers/{id}/run?from={month}", Ct);
        Assert.True(run.Status == HttpStatusCode.OK, run.Body);
        Assert.Equal(["employeeNo", "employeeName", "presentDays"], run.Json.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("field").GetString()));
        Assert.Equal("نمبر", run.Json.GetProperty("columns")[0].GetProperty("label").GetProperty("ur").GetString());
        var rows = run.Json.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Equal(["employeeName", "employeeNo", "presentDays"], r.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal))); // nothing else leaves
        var number = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, d.OnTime);
        var row = rows.Single(r => r.GetProperty("employeeNo").GetString() == number);
        Assert.Equal("1", row.GetProperty("presentDays").GetString());
        Assert.False(string.IsNullOrWhiteSpace(row.GetProperty("employeeName").GetString()));
        Assert.Equal(2, run.Json.GetProperty("template").GetProperty("versionNo").GetInt32() + 1);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.persons' and action = 'view' and fields @> array['first_name', 'last_name']", Ct, o.Hr)); // it named people (X3, R-3350)

        // A manager (a role with the register and the attendance report rights, limited to the team) sees the team only; one without the report right sees nothing of it.
        var viewer = await _h.UserAsync(Ct, null, "line_manager");
        await _h.AssignAsync(viewer, await _h.RoleAsync(Ct, ["hrm.compliance_registers.run", "hrm.statutory_return_templates.read", "hrm.attendance_reports.read", "hrm.attendance_days.read"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(2, (await _h.GetAsync(viewer, $"{Root}/registers/{id}/run?from={month}", Ct)).Json.GetProperty("items").GetArrayLength());
        var noReport = await _h.UserAsync(Ct);
        await _h.AssignAsync(noReport, await _h.RoleAsync(Ct, ["hrm.compliance_registers.run", "hrm.statutory_return_templates.read"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(noReport, $"{Root}/registers/{id}/run?from={month}", Ct)).Status);
        var employee = await _h.UserAsync(Ct, null, "employee");
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(employee, $"{Root}/registers/{id}/run?from={month}", Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(o.Hr, $"{Root}/registers/{id}/run", Ct)).Status); // the month is needed
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(o.Hr, $"{Root}/registers/{id}/run?from={month}&to={ReportOrg.Iso(d.Date.AddDays(500))}", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(o.Hr, $"{Root}/registers/{Guid.NewGuid()}/run?from={month}", Ct)).Status);
    }

    [Fact]
    public async Task S146a_FR_HRM_CPL_02_a_register_is_exported_with_the_templates_columns_and_labels_as_the_person_who_asked()
    {
        var d = await AttendanceAsync();
        var o = d.Org;
        var month = ReportOrg.Iso(new DateOnly(d.Date.Year, d.Date.Month, 1));
        await _h.AssignAsync(o.Hr, await _h.RoleAsync(Ct, ["itg.exports.run"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        var asked = await _h.PostAsync(o.Hr, Exports, new
        {
            source = "hrm.cpl_register.muster_roll", query = new { companyId = o.Company, from = month }, format = "csv", companyId = o.Company, language = "en",
            columns = new[] { new { field = "employeeNo", label = "Staff number" }, new { field = "presentDays", label = "Days present" } },
        }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var exportId = asked.Json.GetProperty("id").GetGuid();
        await using (var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            await rig.RunUntilIdleAsync(rig.Worker(extra: s => DocumentTestServices.Register(s, _h.FilesRoot)), Ct);
        }

        Assert.Equal("done", (await _h.GetAsync(o.Hr, $"{Exports}/{exportId}", Ct)).Json.GetProperty("status").GetString());
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(o.Hr));
        using var file = await client.GetAsync(new Uri($"{Exports}/{exportId}/download", UriKind.Relative), Ct);
        var text = Encoding.UTF8.GetString(await file.Content.ReadAsByteArrayAsync(Ct));
        Assert.Contains("Staff number", text, StringComparison.Ordinal);
        Assert.Contains("Days present", text, StringComparison.Ordinal);
        Assert.Contains(await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, d.OnTime), text, StringComparison.Ordinal);
        Assert.DoesNotContain("firstName", text, StringComparison.Ordinal);

        // With the name column it holds personal details: a reason is asked, and the file is in the access log with the column (X3, R-3350).
        Task<long> LoggedAsync() => _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and action = 'export' and entity_type = 'hrm.cpl_register.muster_roll' and fields @> array['employeeName']", Ct, o.Hr);
        var before = await LoggedAsync();
        object[] named = [new { field = "employeeNo", label = "Staff number" }, new { field = "employeeName", label = "Name" }];
        var query = new { companyId = o.Company, from = month };
        var unexplained = await _h.PostAsync(o.Hr, Exports, new { source = "hrm.cpl_register.muster_roll", query, format = "csv", companyId = o.Company, language = "en", columns = named }, Ct);
        Assert.Equal((HttpStatusCode.BadRequest, "errors.export.reason_required"), (unexplained.Status, unexplained.Text("title")));
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(o.Hr, Exports, new { source = "hrm.cpl_register.muster_roll", query, format = "csv", companyId = o.Company, language = "en", reason = "monthly roll", columns = named }, Ct)).Status);
        await using (var again = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            await again.RunUntilIdleAsync(again.Worker(extra: s => DocumentTestServices.Register(s, _h.FilesRoot)), Ct);
        }

        Assert.Equal(before + 1, await LoggedAsync());

        // A column the register does not offer is refused at the request.
        var bad = await _h.PostAsync(o.Hr, Exports, new { source = "hrm.cpl_register.muster_roll", query = new { companyId = o.Company, from = month }, format = "csv", companyId = o.Company, language = "en", columns = new[] { new { field = "gross", label = "Gross" } } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.Status);
    }

    [Fact]
    public async Task S146a_FR_HRM_CPL_02_FR_HRM_GHR_06_the_wage_register_needs_a_finalized_run_shows_the_results_amounts_and_hides_them_without_the_salary_class()
    {
        var rig = await PayRunRig.CreateAsync(_h, fx);
        var from = rig.Period.Start.AddDays(-400);
        var basic = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed", "calendar_days"));
        var structure = await rig.StructureAsync(rig.Period.Start.AddDays(-60), (basic.Id, 1, null, null));
        var employment = await rig.HireAsync(rig.Today.AddDays(-400));
        await rig.PayAsync(employment, structure, rig.Period.Start.AddDays(-40), (basic.Id, 70_000m));
        var run = await rig.RunAsync();
        await rig.AskAsync(run);
        await rig.RunJobsAsync();
        var results = (await _h.GetAsync(rig.Manager, $"{PayRunRig.Runs}/{run}/results", Ct)).Json.GetProperty("items");
        var expectedGross = results[0].GetProperty("gross").GetDecimal();
        Assert.True(expectedGross > 0);

        string[] role = ["hrm.compliance_registers.run", "hrm.statutory_return_templates.read", "hrm.pay.results.read", "hrm.pay_runs.read", "hrm.pay_results.read", "hrm.pay_result_lines.read", "hrm.employments.read"];
        var officer = await _h.UserAsync(Ct);
        await _h.AssignAsync(officer, await _h.RoleAsync(Ct, role, [("*", "all")], [("*", "class:salary", "editable")]), null, rig.Today.AddDays(-1), null, Ct);
        var blind = await _h.UserAsync(Ct);
        await _h.AssignAsync(blind, await _h.RoleAsync(Ct, role, [("*", "all")], [("*", "class:salary", "hidden")]), null, rig.Today.AddDays(-1), null, Ct);
        var template = await MakeAsync(rig.Hr, rig.Company, "wage_register", [Column("employeeNo", "No"), Column("employeeName", "Name"), Column("gross", "Gross"), Column($"component:{basic.Code}", "Basic"), Column("net", "Net")]);
        var path = $"{Root}/registers/{template.GetProperty("id").GetGuid()}/run?payRunId={run}";

        // A run that is only calculated is not a register's source.
        var early = await _h.GetAsync(officer, path, Ct);
        Assert.Equal(HttpStatusCode.Conflict, early.Status);
        Assert.Equal("errors.hrm.compliance.run_not_final", early.Json.GetProperty("title").GetString());
        await _h.ExecAsync("update hrm.pay_runs set status = 'locked' where id = $1", Ct, run);
        await _h.ExecAsync("update hrm.pay_run_employees set run_status = 'locked' where pay_run_id = $1", Ct, run);

        var shown = await _h.GetAsync(officer, path, Ct);
        Assert.True(shown.Status == HttpStatusCode.OK, shown.Body);
        var row = Assert.Single(shown.Json.GetProperty("items").EnumerateArray());
        Assert.Equal(expectedGross.ToString(System.Globalization.CultureInfo.InvariantCulture), row.GetProperty("gross").GetString()); // an exact decimal text, the results' own amount
        Assert.Equal(results[0].GetProperty("net").GetDecimal().ToString(System.Globalization.CultureInfo.InvariantCulture), row.GetProperty("net").GetString());
        Assert.Equal(await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, employment), row.GetProperty("employeeNo").GetString());
        Assert.False(string.IsNullOrWhiteSpace(row.GetProperty("employeeName").GetString()));
        Assert.Equal(expectedGross, decimal.Parse(row.GetProperty($"component:{basic.Code}").GetString()!, System.Globalization.CultureInfo.InvariantCulture)); // the one earning is the whole gross

        // Without the salary field class the amounts are blank, not shown; the run itself is still the reader's.
        var hidden = Assert.Single((await _h.GetAsync(blind, path, Ct)).Json.GetProperty("items").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, hidden.GetProperty("gross").ValueKind);
        Assert.Equal(JsonValueKind.Null, hidden.GetProperty("net").ValueKind);
        Assert.Equal(row.GetProperty("employeeNo").GetString(), hidden.GetProperty("employeeNo").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(officer, $"{Root}/registers/{template.GetProperty("id").GetGuid()}/run", Ct)).Status); // the run is needed
        var employee = await _h.UserAsync(Ct, null, "employee");
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(employee, path, Ct)).Status);
        var withoutResults = await _h.UserAsync(Ct);
        await _h.AssignAsync(withoutResults, await _h.RoleAsync(Ct, ["hrm.compliance_registers.run", "hrm.statutory_return_templates.read"], [("*", "all")]), null, rig.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(withoutResults, path, Ct)).Status);
    }
}
