#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Tenancy;
using Npgsql;

namespace Erp.IntegrationTests.Positions;

/// <summary>
/// The job catalogue of slice S1.73a instalment 2 (FR-HRM-POS-07, R-960) through the real API pipeline, the real access engine and a real PostgreSQL: a job is its code, its
/// description is a version from a date, a version in force is never edited, competencies are the customer's free codes, and a position may name an active job.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class JobCatalogueTests(TenancyFixture fx) : IAsyncLifetime
{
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

    private async Task<Guid> JobAsync(Guid user, Guid company, string code, string? from = null, object? competencies = null)
    {
        var made = await _h.PostAsync(user, "/api/hrm/jobs", new
        {
            companyId = company,
            jobCode = code,
            title = "Analyst " + code,
            description = "Looks at numbers",
            responsibilities = "Reports",
            qualifications = "A degree",
            competencies = competencies ?? new[] { new { code = "excel", level = "advanced" } },
            validFrom = from ?? Iso(Today.AddDays(-300)),
        }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task FR_HRM_POS_07_a_job_has_a_code_and_a_first_version_and_the_code_is_unique_in_any_case()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var company = await _h.CompanyAsync(Ct);
        var id = await JobAsync(hr, company, "J-ANALYST");

        var again = await _h.PostAsync(hr, "/api/hrm/jobs", new { companyId = company, jobCode = "j-analyst", title = "Again" }, Ct);
        Assert.Equal("errors.hrm.job.code_taken", again.Json.GetProperty("errors").GetProperty("jobCode")[0].GetString());
        var empty = await _h.PostAsync(hr, "/api/hrm/jobs", new { companyId = company }, Ct);
        Assert.Equal("errors.hrm.field.required", empty.Json.GetProperty("errors").GetProperty("jobCode")[0].GetString());
        Assert.Equal("errors.hrm.field.required", empty.Json.GetProperty("errors").GetProperty("title")[0].GetString());

        var description = await _h.GetAsync(hr, $"/api/hrm/jobs/{id}/description", Ct);
        Assert.True(description.Status == HttpStatusCode.OK, description.Body);
        var inForce = description.Json.GetProperty("inForce");
        Assert.Equal(1, inForce.GetProperty("versionNo").GetInt32());
        Assert.Equal("Analyst J-ANALYST", inForce.GetProperty("title").GetString());
        Assert.Equal("excel", inForce.GetProperty("competencies")[0].GetProperty("code").GetString());
        Assert.Equal("advanced", inForce.GetProperty("competencies")[0].GetProperty("level").GetString());

        // The generated lists read the same rows.
        var jobs = await _h.GetAsync(hr, $"/api/hrm/jobs?companyId={company}", Ct);
        Assert.Contains(jobs.Json.GetProperty("items").EnumerateArray(), j => j.GetProperty("id").GetGuid() == id);
        var versions = await _h.GetAsync(hr, $"/api/hrm/job-versions?companyId={company}&asOf={Iso(Today)}", Ct);
        Assert.Contains(versions.Json.GetProperty("items").EnumerateArray(), v => v.GetProperty("jobId").GetGuid() == id);
    }

    [Fact]
    public async Task FR_HRM_POS_07_a_new_version_starts_from_a_later_date_never_a_past_one_ends_the_one_before_and_never_edits_it()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var company = await _h.CompanyAsync(Ct);
        var id = await JobAsync(hr, company, "J-VER", Iso(Today.AddDays(-300)));

        // A new version never starts on a day already past (review S1.73a L3, R-1156): it would end the version in force for days it already held.
        var backDated = await _h.PostAsync(hr, $"/api/hrm/jobs/{id}/versions", new { effectiveDate = Iso(Today.AddDays(-100)), expectedVersionNo = 1, title = "Senior analyst" }, Ct);
        Assert.Equal("errors.hrm.job.date_not_future", backDated.Json.GetProperty("errors").GetProperty("effectiveDate")[0].GetString());
        Assert.Equal("errors.hrm.job.date_not_future", (await _h.PostAsync(hr, $"/api/hrm/jobs/{id}/versions", new { effectiveDate = Iso(Today), expectedVersionNo = 1, title = "Senior analyst" }, Ct)).Json.GetProperty("errors").GetProperty("effectiveDate")[0].GetString());

        var date = Iso(Today.AddDays(1));
        var second = await _h.PostAsync(hr, $"/api/hrm/jobs/{id}/versions", new { effectiveDate = date, expectedVersionNo = 1, title = "Senior analyst", competencies = new[] { new { code = "excel", level = (string?)"expert" }, new { code = "sql", level = (string?)null } }, reason = "Grew" }, Ct);
        Assert.True(second.Status == HttpStatusCode.Created, second.Body);
        Assert.Equal(2, second.Json.GetProperty("version").GetProperty("versionNo").GetInt32());
        Assert.Equal(date, Iso(await _h.ScalarAsync<DateOnly>("select valid_to from hrm.job_versions where job_id = $1 and version_no = 1", Ct, id)));

        // Today still reads the earlier text; from its date the new one; fields not named carry over.
        var before = await _h.GetAsync(hr, $"/api/hrm/jobs/{id}/description?asOf={Iso(Today)}", Ct);
        Assert.Equal("Analyst J-VER", before.Json.GetProperty("inForce").GetProperty("title").GetString());
        var now = await _h.GetAsync(hr, $"/api/hrm/jobs/{id}/description?asOf={date}", Ct);
        Assert.Equal("Senior analyst", now.Json.GetProperty("inForce").GetProperty("title").GetString());
        Assert.Equal("Looks at numbers", now.Json.GetProperty("inForce").GetProperty("description").GetString());
        Assert.Equal(2, now.Json.GetProperty("inForce").GetProperty("competencies").GetArrayLength());
        Assert.Equal(2, now.Json.GetProperty("versions").GetArrayLength());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, (await _h.GetAsync(hr, $"/api/hrm/jobs/{id}/description?asOf={Iso(Today.AddDays(-400))}", Ct)).Json.GetProperty("inForce").ValueKind);

        // A stale version number, a date not after the start, and a version that changes nothing are refused.
        var later = Iso(Today.AddDays(5));
        Assert.Equal("errors.data.concurrency_conflict", (await _h.PostAsync(hr, $"/api/hrm/jobs/{id}/versions", new { effectiveDate = later, expectedVersionNo = 1, title = "x" }, Ct)).Text("title"));
        Assert.Equal("errors.hrm.job.date_after_start", (await _h.PostAsync(hr, $"/api/hrm/jobs/{id}/versions", new { effectiveDate = date, expectedVersionNo = 2, title = "x" }, Ct)).Json.GetProperty("errors").GetProperty("effectiveDate")[0].GetString());
        Assert.Equal("errors.hrm.job.nothing_changes", (await _h.PostAsync(hr, $"/api/hrm/jobs/{id}/versions", new { effectiveDate = later, expectedVersionNo = 2, title = "Senior analyst" }, Ct)).Text("title"));

        // The database refuses an edit of a version and the deletion of a job or a version (FR-XM-05).
        var edit = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("update hrm.job_versions set title = 'Edited' where job_id = $1 and version_no = 1", Ct, id));
        Assert.Equal("ck_jobs_fixed", edit.ConstraintName);
        var del = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("delete from hrm.job_versions where job_id = $1", Ct, id));
        Assert.Equal("ck_jobs_fixed", del.ConstraintName);
        var delJob = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("delete from hrm.jobs where id = $1", Ct, id));
        Assert.Equal("ck_jobs_fixed", delJob.ConstraintName);
        var recode = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("update hrm.jobs set job_code = 'OTHER' where id = $1", Ct, id));
        Assert.Equal("ck_jobs_fixed", recode.ConstraintName);
    }

    [Fact]
    public async Task FR_HRM_POS_07_competency_codes_are_the_customers_own_and_a_bad_list_is_refused()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var company = await _h.CompanyAsync(Ct);
        var bad = await _h.PostAsync(hr, "/api/hrm/jobs", new { companyId = company, jobCode = "J-BAD", title = "t", competencies = new[] { new { code = "has space", level = (string?)null } } }, Ct);
        Assert.Equal("errors.hrm.job.competency_code", bad.Json.GetProperty("errors").GetProperty("competencies")[0].GetString());
        var twice = await _h.PostAsync(hr, "/api/hrm/jobs", new { companyId = company, jobCode = "J-BAD", title = "t", competencies = new[] { new { code = "a", level = (string?)null }, new { code = "A", level = (string?)null } } }, Ct);
        Assert.Equal("errors.hrm.job.competency_duplicate", twice.Json.GetProperty("errors").GetProperty("competencies")[0].GetString());
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.jobs where company_id = $1", Ct, company)); // nothing was saved
    }

    [Fact]
    public async Task FR_HRM_POS_07_a_position_names_an_active_job_of_its_company_and_a_retired_job_takes_no_change()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var company = await _h.CompanyAsync(Ct);
        var other = await _h.CompanyAsync(Ct);
        var place = await _h.PlaceAsync(company, Ct);
        var job = await JobAsync(hr, company, "J-POS");
        var foreign = await JobAsync(hr, other, "J-FOREIGN");

        var made = await _h.PostAsync(hr, "/api/hrm/positions", new { companyId = company, positionCode = "P-JOB", title = "Pos", orgUnitId = place.OrgUnit, jobId = job, validFrom = Iso(Today.AddDays(-50)) }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        Assert.Equal(job, made.Json.GetProperty("jobId").GetGuid());
        var positionId = made.Json.GetProperty("id").GetGuid();
        var listed = await _h.GetAsync(hr, $"/api/hrm/jobs/{job}/positions", Ct);
        Assert.Equal(["P-JOB"], listed.Json.GetProperty("positions").EnumerateArray().Select(p => p.GetProperty("positionCode").GetString()));

        // A job of another company is refused, so is one that is retired.
        var wrong = await _h.PostAsync(hr, "/api/hrm/positions", new { companyId = company, positionCode = "P-OTHER", title = "Pos", orgUnitId = place.OrgUnit, jobId = foreign }, Ct);
        Assert.Equal("errors.hrm.job.not_in_company", wrong.Json.GetProperty("errors").GetProperty("jobId")[0].GetString());

        var jobVersion = await _h.ScalarAsync<long>("select row_version from hrm.jobs where id = $1", Ct, job);
        var retired = await _h.PostAsync(hr, $"/api/hrm/jobs/{job}/status", new { status = "retired", rowVersion = jobVersion }, Ct);
        Assert.True(retired.Status == HttpStatusCode.OK, retired.Body);
        Assert.Equal("errors.hrm.job.retired", (await _h.PostAsync(hr, $"/api/hrm/jobs/{job}/versions", new { effectiveDate = Iso(Today), expectedVersionNo = 1, title = "x" }, Ct)).Text("title"));
        var positionVersion = await _h.ScalarAsync<long>("select row_version from hrm.positions where id = $1", Ct, positionId);
        var another = await JobAsync(hr, company, "J-POS2");
        Assert.Equal("errors.hrm.job.retired", (await _h.PostAsync(hr, "/api/hrm/positions", new { companyId = company, positionCode = "P-RET", title = "Pos", orgUnitId = place.OrgUnit, jobId = job }, Ct)).Json.GetProperty("errors").GetProperty("jobId")[0].GetString());

        // A change of the position can move it to another job and clear it again; the old row keeps its job.
        var moved = await _h.PostAsync(hr, $"/api/hrm/positions/{positionId}/changes", new { effectiveDate = Iso(Today.AddDays(-10)), jobId = another, rowVersion = positionVersion }, Ct);
        Assert.True(moved.Status == HttpStatusCode.Created, moved.Body);
        Assert.Equal(another, moved.Json.GetProperty("jobId").GetGuid());
        var movedId = moved.Json.GetProperty("id").GetGuid();
        var cleared = await _h.PostAsync(hr, $"/api/hrm/positions/{movedId}/changes", new { effectiveDate = Iso(Today.AddDays(-5)), clear = new[] { "jobId" }, rowVersion = 1 }, Ct);
        Assert.True(cleared.Status == HttpStatusCode.Created, cleared.Body);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, cleared.Json.GetProperty("jobId").ValueKind);
        Assert.Equal(job, await _h.ScalarAsync<Guid>("select job_id from hrm.positions where id = $1", Ct, positionId));

        // Bring the job back and it can be named again.
        var back = await _h.PostAsync(hr, $"/api/hrm/jobs/{job}/status", new { status = "active", rowVersion = jobVersion + 1 }, Ct);
        Assert.True(back.Status == HttpStatusCode.OK, back.Body);
    }

    [Fact]
    public async Task FR_HRM_POS_07_only_a_holder_of_the_job_permissions_writes_and_an_employee_reads_nothing()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var employee = await _h.UserAsync(Ct, null, "employee");
        var company = await _h.CompanyAsync(Ct);
        var id = await JobAsync(hr, company, "J-ACCESS");
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(employee, "/api/hrm/jobs", new { companyId = company, jobCode = "J-X", title = "x" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(employee, $"/api/hrm/jobs/{id}/versions", new { effectiveDate = Iso(Today), expectedVersionNo = 1, title = "x" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(employee, $"/api/hrm/jobs/{id}/description", Ct)).Status);
    }
}
