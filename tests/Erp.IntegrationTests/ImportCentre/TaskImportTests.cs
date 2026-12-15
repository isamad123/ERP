using System.Globalization;
using System.Net;
using System.Text;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.ImportCentre;

/// <summary>The task import type <c>hrm.tasks</c> (slice S1.67b; FR-HRM-TFA-12, KRN-INT-03; R-1058) in the real API and worker pipeline: the task services run inside the import transaction.</summary>
[Collection(TenancyGroup.Name)]
public sealed class TaskImportTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Header = "company,type_code,template_code,title,description,priority,start_date,due_date,due_time,employee_no,reviewer_employee_no";

    private ImportRig _rig = null!;
    private Guid _hr;
    private string _company = string.Empty;
    private Guid _companyId;
    private string _type = string.Empty;
    private string _employeeNo = string.Empty;
    private string _reviewerNo = string.Empty;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _rig = await ImportRig.StartAsync(fx, Ct, "dt"); // a customer of its own: the employee import test counts every employment of its customer
        _hr = await _rig.Docs.UserAsync(Ct, "hr_admin", "tenant_admin");
        var (_, _, company, code) = await _rig.UnitSetupAsync(Ct);
        (_companyId, _company) = (company, code);
        var unit = "TU" + Guid.NewGuid().ToString("N")[..5].ToUpperInvariant();
        var (id, batch) = await _rig.UploadAndValidateAsync("org_units", "units.csv", Encoding.UTF8.GetBytes($"company,code,name_en,name_ur,unit_type,hierarchy,parent,valid_from\r\n{_company},{unit},Field,,DEPT,REPORTING,,2026-01-01\r\n"), Ct, _hr);
        Assert.Equal(1, batch.GetProperty("okRows").GetInt32());
        await _rig.CommitAsync(id, Ct);
        var place = (OrgUnit: await _rig.ScalarAsync<Guid>("select id from org.org_units where code = $1", Ct, unit), Branch: await _rig.ScalarAsync<Guid>("select id from org.branches where company_id = $1 order by created_at, id limit 1", Ct, company));
        var joining = DateOnly.FromDateTime(_rig.Docs.Clock.UtcNow.UtcDateTime).AddDays(-30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        async Task<string> HireAsync(string first, string cnic)
        {
            var answer = await _rig.PostJsonAsync("/api/hrm/employments", new
            {
                person = new { firstName = first, lastName = "Tasker", gender = "male", dateOfBirth = "1985-05-05", identifiers = new[] { new { kind = "cnic", countryCode = "PK", value = cnic } } },
                companyId = _companyId, employeeType = "permanent", joiningDate = joining, assignment = new { orgUnitId = place.OrgUnit, branchId = place.Branch, title = "Fieldworker" },
            }, Ct, _hr);
            Assert.True(answer.Status == HttpStatusCode.Created, answer.Text);
            return await _rig.ScalarAsync<string>("select e.employee_no from hrm.employments e join hrm.persons p on p.id = e.person_id where p.first_name = $1", Ct, first);
        }

        _employeeNo = await HireAsync("Anwar", "3520100000011");
        _reviewerNo = await HireAsync("Bilal", "3520100000022");
        _type = "imp" + Guid.NewGuid().ToString("N")[..8];
        var made = await _rig.PostJsonAsync("/api/hrm/task-types", new { companyId = _companyId, code = _type, name = new { en = "Imported visit" } }, Ct, _hr);
        Assert.True(made.Status == HttpStatusCode.Created, made.Text);
    }

    public async ValueTask DisposeAsync() => await _rig.DisposeAsync();

    private string Line(string title, string due, string employee, string type = "", string time = "", string reviewer = "", string priority = "high") =>
        $"{_company},{(type.Length == 0 ? _type : type)},,{title},Notes,{priority},,{due},{time},{employee},{reviewer}";

    [Fact]
    public async Task FR_HRM_TFA_12_a_spreadsheet_makes_and_assigns_one_task_per_good_row_names_the_bad_rows_and_the_check_run_takes_no_number()
    {
        var due = DateOnly.FromDateTime(_rig.Docs.Clock.UtcNow.UtcDateTime).AddDays(10).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var lines = new[]
        {
            Line("Visit the north gate", due, _employeeNo, time: "17:30"),
            Line("Count the pallets", due, _employeeNo, reviewer: _reviewerNo),
            Line("Unknown person", due, "E-NOBODY"),
            Line("Bad time", due, _employeeNo, time: "25:99"),
            Line("Unknown type", due, _employeeNo, type: "no_such_type"),
            Line("Reviewer is the assignee", due, _employeeNo, reviewer: _employeeNo),
        };
        var numbersBefore = await _rig.ScalarAsync<long>("select count(*) from hrm.tasks", Ct);
        var (id, batch) = await _rig.UploadAndValidateAsync("hrm.tasks", "tasks.csv", Encoding.UTF8.GetBytes(Header + "\r\n" + string.Join("\r\n", lines) + "\r\n"), Ct, _hr);
        Assert.True(batch.GetProperty("status").GetString() == "validated", batch + await _rig.Jobs.DumpAsync(Ct, _rig.Code));
        Assert.True(2 == batch.GetProperty("okRows").GetInt32(), (await _rig.GetAsync($"/api/itg/imports/batches/{id}/errors?limit=100", Ct, _hr)).Text);
        Assert.Equal(4, batch.GetProperty("errorRows").GetInt32());
        Assert.Equal(numbersBefore, await _rig.ScalarAsync<long>("select count(*) from hrm.tasks", Ct)); // the check run is rolled back
        Assert.Equal(0L, await _rig.ScalarAsync<long>("select count(*) from hrm.tasks where task_no like 'DRY-%'", Ct));
        var errorText = (await _rig.GetAsync($"/api/itg/imports/batches/{id}/errors?limit=100", Ct, _hr)).Text;
        Assert.True(errorText.Contains("employee_no", StringComparison.Ordinal), errorText);
        var errors = (await _rig.GetAsync($"/api/itg/imports/batches/{id}/errors?limit=100", Ct, _hr)).Json.GetProperty("items").EnumerateArray().ToDictionary(e => e.GetProperty("rowNo").GetInt32() - 1, e => e.GetProperty("field").GetString());
        Assert.Equal("employee_no", errors[3]);
        Assert.Equal("due_time", errors[4]);

        await _rig.CommitAsync(id, Ct, skipErrors: true, user: _hr);
        Assert.Equal(numbersBefore + 2, await _rig.ScalarAsync<long>("select count(*) from hrm.tasks", Ct));
        Assert.Equal(2L, await _rig.ScalarAsync<long>("select count(*) from hrm.tasks where task_no like 'TSK-%' and status = 'assigned' and company_id = $1", Ct, _companyId));
        Assert.Equal(2L, await _rig.ScalarAsync<long>("select count(*) from hrm.task_assignees a join hrm.employments e on e.id = a.employment_id where e.employee_no = $1 and a.active", Ct, _employeeNo));
        Assert.Equal("12:30", await _rig.ScalarAsync<string>("select to_char(due_at at time zone 'UTC', 'HH24:MI') from hrm.tasks where title = 'Visit the north gate'", Ct)); // 17:30 in Karachi
        Assert.Equal(_reviewerNo, await _rig.ScalarAsync<string>("select e.employee_no from hrm.tasks t join hrm.employments e on e.id = t.reviewer_employment_id where t.title = 'Count the pallets'", Ct));
        Assert.Equal(0L, await _rig.ScalarAsync<long>("select count(*) from hrm.tasks where title in ('Unknown person', 'Bad time', 'Unknown type', 'Reviewer is the assignee')", Ct)); // a refused row leaves no draft behind
        Assert.Equal(2L, await _rig.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.task.assigned'", Ct));
    }
}
