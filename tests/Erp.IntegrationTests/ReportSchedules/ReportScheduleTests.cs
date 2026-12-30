using System.Net;
using System.Net.Http.Json;
using Erp.IntegrationTests.ImportCentre;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;

namespace Erp.IntegrationTests.ReportSchedules;

/// <summary>
/// Scheduled report delivery (slice S1.74b2, FR-ADM-OPS-10, R-1523, R-1595 to R-1599) through the real API, worker, export engine and event dispatcher: each recipient gets an export made as that
/// recipient (so a file is only ever downloadable by its own person), a notice with a link, failures are listed and pause a schedule after three in a row, and a definition that needs a reason or a
/// second person's approval cannot be scheduled.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ReportScheduleTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Base = "/api/itg/scheduled-reports";
    private ImportRig _rig = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private int _due;

    private Guid Company => _rig.Docs.Company;

    public async ValueTask InitializeAsync() => _rig = await ImportRig.StartAsync(fx, Ct, "rs");

    public async ValueTask DisposeAsync() => await _rig.DisposeAsync();

    private async Task<Guid> PersonAsync(params string[] permissions)
    {
        var user = await _rig.Docs.UserAsync(Ct);
        var role = Guid.CreateVersion7();
        await _rig.ExecAsync("insert into iam.roles (id, code, name_i18n, source, created_at, created_by, updated_at, updated_by) values ($1, $2, '{\"en\":\"Reader\"}', 'tenant', now(), $3, now(), $3)", Ct, role, "rs" + Guid.NewGuid().ToString("N")[..10], BaselineSeed.SystemUserId);
        await _rig.ExecAsync("insert into iam.role_permissions (role_id, permission_id) select $1, id from iam.permissions where code = any($2)", Ct, role, permissions);
        await _rig.ExecAsync("insert into iam.role_data_scopes (role_id, resource_type, data_scope_id) select $1, '*', id from iam.data_scopes where code = 'all'", Ct, role);
        await _rig.ExecAsync("insert into iam.user_roles (id, user_id, role_id, company_id, reason, valid_from, created_at, created_by, updated_at, updated_by) values ($1, $2, $3, null, 'test', current_date - 1, now(), $4, now(), $4)",
            Ct, Guid.CreateVersion7(), user, role, BaselineSeed.SystemUserId);
        return user;
    }

    private Task<Guid> ReaderAsync() => PersonAsync("itg.exports.run", "org.branches.read");

    private object Body(string? name = null, Guid[]? recipients = null, string source = "org.branches", string[]? columns = null, string frequency = "daily") => new
    {
        name = name ?? "Branches " + Guid.NewGuid().ToString("N")[..8],
        source,
        format = "csv",
        companyId = Company,
        recipients = recipients ?? [],
        frequency,
        runTime = "08:00",
        timeZone = "Asia/Karachi",
        columns = columns ?? ["code", "nameI18n"],
        language = "en",
    };

    private static readonly string[] CodeOnly = ["code"];

    private async Task<Guid> CreateAsync(object body, Guid? by = null)
    {
        var answer = await _rig.PostJsonAsync(Base, body, Ct, by);
        Assert.True(answer.Status == HttpStatusCode.Created, answer.Text);
        return answer.Json.GetProperty("id").GetGuid();
    }

    /// <summary>Makes the schedule due now, runs the delivery job and every job it queues.</summary>
    private async Task RunDueAsync(Guid schedule)
    {
        await _rig.ExecAsync("update itg.report_schedules set next_run_at = $2 where id = $1", Ct, schedule, _rig.Docs.Clock.UtcNow.AddHours(-1).AddMinutes(-_due++));
        await _rig.Jobs.QueueAsync("kernel.report_delivery", ct: Ct);
        await _rig.RunJobsAsync(Ct);
    }

    private async Task CloseRunsAsync()
    {
        await _rig.Jobs.QueueAsync("kernel.report_delivery", ct: Ct);
        await _rig.RunJobsAsync(Ct);
    }

    [Fact]
    public async Task FR_ADM_OPS_10_each_recipient_gets_an_export_made_as_that_person_and_a_notice_and_nobody_else_can_download_it()
    {
        var one = await ReaderAsync();
        var two = await ReaderAsync();
        var schedule = await CreateAsync(Body(recipients: [one, two]));
        await RunDueAsync(schedule);
        await CloseRunsAsync();

        var runs = await _rig.ScalarAsync<long>("select count(*) from itg.report_schedule_runs where schedule_id = $1 and status = 'delivered' and export_id is not null", Ct, schedule);
        Assert.Equal(2, runs);
        foreach (var person in new[] { one, two })
        {
            var export = await _rig.ScalarAsync<Guid>("select e.id from itg.report_schedule_runs r join itg.export_jobs e on e.id = r.export_id where r.schedule_id = $1 and r.recipient_user_id = $2 and e.created_by = $2 and e.status = 'done'", Ct, schedule, person);
            var own = await _rig.GetAsync($"/api/itg/exports/{export}/download", Ct, person);
            Assert.True(own.Status == HttpStatusCode.OK, own.Text);
            Assert.Contains("code", own.Text, StringComparison.OrdinalIgnoreCase);
            Assert.True(own.Text.Length > 10, own.Text);
            var other = await _rig.GetAsync($"/api/itg/exports/{export}/download", Ct, person == one ? two : one);
            Assert.NotEqual(HttpStatusCode.OK, other.Status);
        }

        await _rig.DispatchEventsAsync(Ct);
        foreach (var person in new[] { one, two })
        {
            Assert.Equal(1, await _rig.ScalarAsync<long>("select count(*) from ntf.in_app_items where user_id = $1 and event_code = 'itg.report_ready'", Ct, person));
        }

        var after = await _rig.ScalarAsync<DateTime>("select next_run_at from itg.report_schedules where id = $1", Ct, schedule);
        Assert.True(new DateTimeOffset(DateTime.SpecifyKind(after, DateTimeKind.Utc)) > _rig.Docs.Clock.UtcNow);
    }

    [Fact]
    public async Task FR_ADM_OPS_10_a_recipient_without_the_right_to_read_the_list_fails_and_three_failed_runs_in_a_row_pause_the_schedule()
    {
        var blind = await PersonAsync("itg.exports.run");
        var schedule = await CreateAsync(Body(recipients: [blind]));
        for (var i = 0; i < 3; i++)
        {
            await RunDueAsync(schedule);
            await CloseRunsAsync();
        }

        Assert.Equal(3, await _rig.ScalarAsync<long>("select count(*) from itg.report_schedule_runs where schedule_id = $1 and status = 'failed'", Ct, schedule));
        Assert.Equal("paused", await _rig.ScalarAsync<string>("select status from itg.report_schedules where id = $1", Ct, schedule));
        Assert.Equal("errors.report_schedule.too_many_failures", await _rig.ScalarAsync<string>("select paused_reason from itg.report_schedules where id = $1", Ct, schedule));
        var failures = await _rig.GetAsync($"{Base}/failures", Ct);
        Assert.Equal(HttpStatusCode.OK, failures.Status);
        Assert.Equal(3, failures.Json.GetArrayLength());
        var listed = (await _rig.GetAsync(Base, Ct)).Json.EnumerateArray().Single(s => s.GetProperty("id").GetGuid() == schedule);
        Assert.Equal(3, listed.GetProperty("failedRunsLast30Days").GetInt32());
        Assert.Equal(_rig.Admin, listed.GetProperty("ownerId").GetGuid());

        // A paused schedule is not run again until a person resumes it.
        await RunDueAsync(schedule);
        Assert.Equal(3, await _rig.ScalarAsync<long>("select count(*) from itg.report_schedule_runs where schedule_id = $1", Ct, schedule));
        var resumed = await _rig.PostJsonAsync($"{Base}/{schedule}/resume", null, Ct);
        Assert.Equal("active", resumed.Json.GetProperty("status").GetString());
        Assert.Equal(0, resumed.Json.GetProperty("consecutiveFailures").GetInt32());
    }

    [Fact]
    public async Task FR_ADM_OPS_10_a_definition_with_a_sensitive_field_or_one_that_needs_approval_is_refused_and_so_are_bad_times_and_recipients()
    {
        var reader = await ReaderAsync();
        var salary = await _rig.PostJsonAsync(Base, Body(recipients: [reader], source: "hrm.pay_groups", columns: ["code", "approvalThreshold"]), Ct);
        // The administrator of the rig holds no HR right: the creator's own export check refuses the source before anything is saved.
        Assert.True(salary.Status is HttpStatusCode.Forbidden or HttpStatusCode.BadRequest, salary.Text);
        Assert.Equal(0, await _rig.ScalarAsync<long>("select count(*) from itg.report_schedules where source = 'hrm.pay_groups'", Ct));

        await _rig.ExecAsync("insert into cfg.setting_values (id, setting_key, layer, scope_id, value, created_at, created_by, updated_at, updated_by) values (gen_random_uuid(), 'itg.export.approval_types', 'tenant', null, '[\"org.branches\"]'::jsonb, now(), $1, now(), $1)", Ct, BaselineSeed.SystemUserId);
        try
        {
            var held = await _rig.PostJsonAsync(Base, Body(recipients: [reader]), Ct);
            Assert.Equal(HttpStatusCode.BadRequest, held.Status);
            Assert.Equal("errors.report_schedule.needs_approval", held.Json.GetProperty("title").GetString());
        }
        finally
        {
            await _rig.ExecAsync("delete from cfg.setting_values where setting_key = 'itg.export.approval_types'", Ct);
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await _rig.PostJsonAsync(Base, Body(recipients: []), Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _rig.PostJsonAsync(Base, Body(recipients: [Guid.NewGuid()]), Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _rig.PostJsonAsync(Base, Body(recipients: [reader], frequency: "weekly"), Ct)).Status);
    }

    [Fact]
    public async Task FR_ADM_OPS_10_only_a_manager_may_use_the_administration_and_a_name_cannot_repeat()
    {
        var reader = await ReaderAsync();
        var plain = await PersonAsync("itg.exports.run");
        Assert.Equal(HttpStatusCode.Forbidden, (await _rig.GetAsync(Base, Ct, plain)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _rig.PostJsonAsync(Base, Body(recipients: [reader]), Ct, plain)).Status);
        var name = "Weekly branches " + Guid.NewGuid().ToString("N")[..6];
        var id = await CreateAsync(Body(name, [reader]));
        Assert.Equal(HttpStatusCode.Conflict, (await _rig.PostJsonAsync(Base, Body(name, [reader]), Ct)).Status);
        var paused = await _rig.PostJsonAsync($"{Base}/{id}/pause", null, Ct);
        Assert.Equal("paused", paused.Json.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await _rig.Docs.SendAsync(HttpMethod.Delete, _rig.Admin, $"{Base}/{id}", null, Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _rig.GetAsync($"{Base}/{id}", Ct)).Status);
        Assert.True(await _rig.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = 'itg.report_schedules' and entity_id = $1", Ct, id) >= 3);
    }

    /// <summary>S1.99 (R-3041): the page changes a schedule, so it must know what the schedule is made from; nothing a person does not touch may be lost, nor somebody else's change.</summary>
    [Fact]
    public async Task S199_FR_ADM_OPS_10_a_change_sees_the_whole_definition_never_overwrites_a_newer_one_and_the_file_has_the_headings_the_person_saw()
    {
        var reader = await ReaderAsync();
        object Full(string name, string time, long? rowVersion) => new
        {
            name, source = "org.branches", format = "csv", companyId = Company, recipients = new[] { reader }, frequency = "monthly", runTime = time, timeZone = "Asia/Karachi", monthDay = 3, language = "ur", search = "main", sort = "code",
            query = new { companyId = Company }, columns = new[] { "code", "nameI18n" }, labels = new Dictionary<string, string> { ["code"] = "Branch code", ["nameI18n"] = "Branch name", ["unknown"] = "Left out" }, rowVersion,
        };
        var name = "Headed " + Guid.NewGuid().ToString("N")[..8];
        var id = await CreateAsync(Full(name, "08:00", null));
        var read = (await _rig.GetAsync($"{Base}/{id}", Ct)).Json;
        var definition = read.GetProperty("definition");
        Assert.Equal("main", definition.GetProperty("search").GetString());
        Assert.Equal("code", definition.GetProperty("sort").GetString());
        Assert.Equal("ur", definition.GetProperty("language").GetString());
        Assert.Equal(Company, definition.GetProperty("query").GetProperty("companyId").GetGuid());
        Assert.Equal(["code", "nameI18n"], definition.GetProperty("columns").EnumerateArray().Select(c => c.GetString()!));
        Assert.Equal(["code", "nameI18n"], definition.GetProperty("labels").EnumerateObject().Select(l => l.Name).Order(StringComparer.Ordinal));
        var version = read.GetProperty("rowVersion").GetInt64();

        var changed = await _rig.Docs.SendAsync(HttpMethod.Put, _rig.Admin, $"{Base}/{id}", JsonContent.Create(Full(name, "09:15", version)), Ct);
        Assert.True(changed.Status == HttpStatusCode.OK, changed.Text);
        Assert.Equal("09:15", changed.Json.GetProperty("runTime").GetString());
        var late = await _rig.Docs.SendAsync(HttpMethod.Put, _rig.Admin, $"{Base}/{id}", JsonContent.Create(Full(name, "10:00", version)), Ct);
        Assert.Equal(HttpStatusCode.Conflict, late.Status);
        Assert.Equal("errors.data.concurrency_conflict", late.Json.GetProperty("title").GetString());
        Assert.Equal("09:15", (await _rig.GetAsync($"{Base}/{id}", Ct)).Json.GetProperty("runTime").GetString());

        // Every row this time: the file carries the headings, not the names of the fields.
        var all = await CreateAsync(new
        {
            name = name + " all", source = "org.branches", format = "csv", companyId = Company, recipients = new[] { reader }, frequency = "daily", runTime = "08:00", timeZone = "Asia/Karachi", language = "en",
            columns = CodeOnly, labels = new Dictionary<string, string> { ["code"] = "Branch code" },
        });
        await RunDueAsync(all);
        await CloseRunsAsync();
        var export = await _rig.ScalarAsync<Guid>("select export_id from itg.report_schedule_runs where schedule_id = $1 and status = 'delivered'", Ct, all);
        var file = await _rig.GetAsync($"/api/itg/exports/{export}/download", Ct, reader);
        Assert.Contains("Branch code", file.Text, StringComparison.Ordinal);
    }

    /// <summary>S1.99 (R-3126): a schedule that names somebody who has left is refused at every change, so the page must be able to say who that is.</summary>
    [Fact]
    public async Task S199_FR_ADM_OPS_10_a_recipient_whose_account_ended_is_marked_until_somebody_takes_them_out()
    {
        var (stays, leaves) = (await ReaderAsync(), await ReaderAsync());
        object Full(params Guid[] recipients) => new
        {
            name = "Left " + leaves.ToString("N")[..8], source = "org.branches", format = "csv", companyId = Company, recipients, frequency = "daily", runTime = "08:00", timeZone = "Asia/Karachi", language = "en", columns = CodeOnly,
        };
        var id = await CreateAsync(Full(stays, leaves));
        async Task<Dictionary<Guid, bool>> ActiveAsync() =>
            (await _rig.GetAsync($"{Base}/{id}", Ct)).Json.GetProperty("recipients").EnumerateArray().ToDictionary(r => r.GetProperty("userId").GetGuid(), r => r.GetProperty("active").GetBoolean());
        Assert.All(await ActiveAsync(), r => Assert.True(r.Value));
        await _rig.ExecAsync("update iam.users set status = 'disabled' where id = $1", Ct, leaves);
        var now = await ActiveAsync();
        Assert.True(now[stays]);
        Assert.False(now[leaves]);
        Assert.Equal(HttpStatusCode.BadRequest, (await _rig.Docs.SendAsync(HttpMethod.Put, _rig.Admin, $"{Base}/{id}", JsonContent.Create(Full(stays, leaves)), Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _rig.Docs.SendAsync(HttpMethod.Put, _rig.Admin, $"{Base}/{id}", JsonContent.Create(Full(stays)), Ct)).Status);
    }

    [Fact]
    public async Task X3_R_3902_FR_ADM_OPS_10_the_files_of_a_schedule_leave_the_names_of_people_out_also_of_one_made_before()
    {
        const string source = "hrm.rpt_att_muster_daily";
        var reader = await PersonAsync("itg.report_schedules.manage", "itg.exports.run", "hrm.attendance_reports.read", "hrm.attendance_days.read", "hrm.employments.read", "hrm.persons.read");
        var body = Body(recipients: [reader], source: source, columns: ["employeeNo", "firstName", "lastName"]);
        var schedule = await CreateAsync(body, reader);
        Task<string> ColumnsAsync() => _rig.ScalarAsync<string>("select definition->>'columns' from itg.report_schedules where id = $1", Ct, schedule);
        Assert.Equal("""["employeeNo"]""", await ColumnsAsync());

        // One that holds them from an earlier release goes on without them: it is delivered, and its file has the number alone.
        await _rig.ExecAsync("update itg.report_schedules set definition = jsonb_set(definition, '{columns}', '[\"firstName\", \"employeeNo\", \"lastName\"]') where id = $1", Ct, schedule);
        await RunDueAsync(schedule);
        await CloseRunsAsync();
        var run = await _rig.ScalarAsync<string>("select status || coalesce(error_key, '') from itg.report_schedule_runs where schedule_id = $1", Ct, schedule);
        Assert.Equal("delivered", run);
        var export = await _rig.ScalarAsync<Guid>("select export_id from itg.report_schedule_runs where schedule_id = $1", Ct, schedule);
        var file = await _rig.GetAsync($"/api/itg/exports/{export}/download", Ct, reader);
        Assert.True(file.Status == HttpStatusCode.OK && file.Text.Contains("employeeNo", StringComparison.Ordinal) && !file.Text.Contains("firstName", StringComparison.Ordinal) && !file.Text.Contains("lastName", StringComparison.Ordinal), file.Text);

        // Nothing but names is no report; the page that offers the columns is told which name people.
        var names = await _rig.PostJsonAsync(Base, Body(recipients: [reader], source: source, columns: ["firstName"]), Ct, reader);
        Assert.True(names.Status == HttpStatusCode.BadRequest && names.Text.Contains("errors.export.no_columns", StringComparison.Ordinal), names.Text);
        var offered = (await _rig.GetAsync($"/api/itg/exports/sources/{source}/columns?companyId={Company}", Ct, reader)).Json.EnumerateArray().Where(c => c.GetProperty("personName").GetBoolean()).Select(c => c.GetProperty("field").GetString());
        Assert.Equal(["firstName", "lastName"], offered.Order(StringComparer.Ordinal));
    }
}
