#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Numerics;
using System.Text;
using Erp.CodeGen;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.PayRuns;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Npgsql;

namespace Erp.IntegrationTests.Load;

/// <summary>
/// The size and seed of a synthetic customer (slice S1.52 Build item 1). Read from the environment so the manual workflow <c>load-test.yml</c> and a person at a
/// terminal choose the size: <c>ERP_LOAD_EMPLOYEES</c> (default 2,000), <c>ERP_LOAD_SEED</c> (default <c>s152</c>), <c>ERP_LOAD_HISTORY_MONTHS</c> (months of
/// attendance days and payroll results at rest, the payroll month included; default 24, ruling Q5).
/// </summary>
internal sealed record LoadOptions(int Employees, string Seed, int HistoryMonths)
{
    /// <summary>The attendance target's 500 employees on three shifts (GHR-01), or a tenth of a smaller customer.</summary>
    public int Sample => Math.Min(500, Math.Max(3, Employees / 10));

    /// <summary>Copies made by SQL: everyone but the three template employees the API hires.</summary>
    public int Clones => Employees - 3;

    /// <summary>Push devices of the punch peak and how many people are their users (10,000 for the peak target, NFR-02).</summary>
    public const int Devices = 20;

    public int Mapped => Math.Min(10_000, Clones);

    /// <summary>Line-managed by one manager: the 1,000 open tasks of the approvals inbox scenario, or a tenth of a smaller customer.</summary>
    public (int From, int To) Inbox => (Sample + 1, Sample + Math.Min(1_000, Math.Max(3, Employees / 10)));

    public static LoadOptions FromEnvironment(int defaultEmployees = 2_000) => new(
        Number("ERP_LOAD_EMPLOYEES", defaultEmployees, 30),
        Environment.GetEnvironmentVariable("ERP_LOAD_SEED") is { Length: > 0 } seed && seed.All(char.IsAsciiLetterOrDigit) ? seed : "s152",
        Number("ERP_LOAD_HISTORY_MONTHS", 24, 2));

    private static int Number(string name, int fallback, int least) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= least ? n : fallback;
}

/// <summary>What the generator made: the keys the scenarios need.</summary>
internal sealed record LoadWorld(
    LoadOptions Options,
    PayRunRig Pay,
    Guid Hr,
    Guid Approver,
    Guid ManagerUser,
    Guid Manager,
    Guid[] Templates,
    Guid[] Units,
    Guid[] Shifts,
    Guid[] Devices,
    string DeviceSecret,
    Guid Pusher,
    Guid HistoryRun,
    DateOnly Anchor,
    DateOnly Today,
    string DataHash,
    IReadOnlyList<(string Step, TimeSpan Time)> Steps)
{
    public Guid Company => Pay.Company;

    public Guid SampleUnit => Units[0];
}

/// <summary>
/// The deterministic synthetic customer of the load test (slice S1.52 Build item 1, ruling Q5). The API makes what a customer's people would make: a company with
/// twenty units, three shifts (one across midnight), the attendance, leave, loan and TEST ONLY tax policies, a structure of ten components and income tax, three
/// template employees (one per shift) hired, paid, rostered, punched, given a leave balance, a payout account, a loan (one of them) and a device user number, and
/// the month before the payroll month calculated, approved and locked for them. Bulk SQL (<c>tests/Load/sql</c>) then copies the templates to the customer's size:
/// every key and every varied value is a function of the seed, so the same seed gives the same data and the same data hash (<c>90-hash.sql</c>) on the same day.
/// The SQL runs as the server's administrator with triggers off for speed: the rows are copies of rows the application wrote, so the rules they would check already
/// held for the template; the counts are checked after.
/// </summary>
internal static class LoadGenerator
{
    public static readonly TimeZoneInfo Karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");
    private const decimal TemplateBasic = 85_000m;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static string SqlFolder => Path.Combine(RepositoryRoot.Find(AppContext.BaseDirectory), "tests", "Load", "sql");

    public static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static async Task<LoadWorld> BuildAsync(AccessHarness h, TenancyFixture fx, LoadOptions o, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(h);
        ArgumentNullException.ThrowIfNull(o);
        var steps = new List<(string, TimeSpan)>();
        var watch = Stopwatch.StartNew();
        void Step(string name)
        {
            steps.Add((name, watch.Elapsed));
            log?.Invoke($"{name}: {watch.Elapsed.TotalSeconds:0.0} s");
            watch.Restart();
        }

        if (int.TryParse(Environment.GetEnvironmentVariable("ERP_LOAD_CLOCK_HOURS"), NumberStyles.None, CultureInfo.InvariantCulture, out var clockHours) && clockHours > 0)
        {
            h.Clock.Advance(TimeSpan.FromHours(clockHours));
        }

        ReportOrg.AvoidMidnight(h);
        var rig = await PayRunRig.CreateAsync(h, fx);
        await rig.SettingAsync("hrm.bank_accounts.requires_approval", false);
        var anchor = rig.Period.Start;
        var today = rig.Today;
        var histFrom = anchor.AddMonths(1 - o.HistoryMonths);
        var firstTaxYear = histFrom.Month >= 7 ? histFrom.Year : histFrom.Year - 1;
        var rigTaxYear = anchor.Month >= 7 ? anchor.Year : anchor.Year - 1; // PayRunRig made this tax year's periods and the next
        for (var year = firstTaxYear; year < rigTaxYear; year++)
        {
            var made = await h.PostAsync(rig.Manager, $"/api/hrm/pay-groups/{rig.Group}/periods/generate", new { taxYear = year }, Ct);
            Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        }

        // People who act: HR with every HR permission (scope all, salary editable), a payroll approver, the line manager of the inbox and the loan.
        var hr = await h.UserAsync(Ct, null, "tenant_admin");
        var everyHr = await h.ScalarAsync<string[]>("select array_agg(code order by code) from iam.permissions where code like 'hrm.%'", Ct);
        await h.AssignAsync(hr, await h.RoleAsync(Ct, everyHr, [("*", "all")], [("*", "class:salary", "editable")]), null, today.AddDays(-1), null, Ct);
        var approver = await h.UserAsync(Ct, null, "payroll_approver");
        var finance = await h.UserAsync(Ct, null, "finance_approver");
        var units = new Guid[20];
        for (var i = 0; i < units.Length; i++)
        {
            units[i] = (Guid)(await h.RowAsync("org.org_units", rig.Company, null, Ct))["id"]!;
        }

        var location = (Guid)(await h.RowAsync("org.locations", rig.Company, null, Ct))["id"]!;
        Step("company, people who act, units");

        // Policies from long before the history (attendance, leave, loans, TEST ONLY income tax).
        var policyFrom = histFrom.AddYears(-1);
        var (attendance, _) = await h.ActivePolicyAsync(hr, rig.Company, "attendance", ReportOrg.PolicyParameters, policyFrom, Ct);
        await SetAsync(h, hr, rig.Company, "attendance", policyFrom, attendance);
        var leaveType = await PostIdAsync(h, hr, "/api/hrm/leave-types", new
        {
            companyId = rig.Company, code = "ANNUAL", nameI18n = new { en = "Annual leave", ur = "سالانہ رخصت" }, isPaid = true, counting = "working_days", unit = "day",
            requiresDocument = false, isCompOff = false, isUnpaidDeduction = false,
        });
        var (leave, _) = await h.ActivePolicyAsync(hr, rig.Company, "leave", new { types = new[] { new { leaveType = "ANNUAL", entitlement = new { model = "manual" } } } }, policyFrom, Ct);
        await SetAsync(h, hr, rig.Company, "leave", policyFrom, leave);
        var shifts = new[]
        {
            await ShiftAsync(h, hr, rig.Company, "06:00", "14:00", false),
            await ShiftAsync(h, hr, rig.Company, "14:00", "22:00", false),
            await ShiftAsync(h, hr, rig.Company, "22:00", "06:00", true),
        };

        // The structure of S1.35b/S1.36b: a fixed basic, four percentages, two formulas, two fixed deductions, a one-time component and income tax (TEST ONLY table).
        var from = anchor.AddDays(-400 - 31 * o.HistoryMonths);
        var basic = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed", "calendar_days"));
        var items = new List<(Guid, int, decimal?, decimal?)> { (basic.Id, 1, null, null) };
        foreach (var (order, percent) in new[] { (2, 40m), (3, 10m), (4, 5m), (5, 2.5m) })
        {
            items.Add(((await rig.ComponentAsync("earning", order, PayRunRig.Version(from, "percent_of", "calendar_days", [basic.Id]))).Id, order, null, percent));
        }

        items.Add(((await rig.ComponentAsync("earning", 6, PayRunRig.Version(from, "formula", formula: $"round({basic.Code} * 0.08 / $period_days * $paid_days, 2)"))).Id, 6, null, null));
        items.Add(((await rig.ComponentAsync("earning", 7, PayRunRig.Version(from, "formula", formula: $"if($paid_days >= 15, min({basic.Code} * 0.05, 5000), 0)"))).Id, 7, null, null));
        items.Add(((await rig.ComponentAsync("deduction", 8, PayRunRig.Version(from, "fixed"))).Id, 8, 750m, null));
        items.Add(((await rig.ComponentAsync("deduction", 9, PayRunRig.Version(from, "fixed"))).Id, 9, 300m, null));
        items.Add(((await rig.ComponentAsync("earning", 10, PayRunRig.Version(from, "manual"), oneTime: true)).Id, 10, null, null));
        items.Add(((await rig.ComponentAsync("deduction", 11, new { validFrom = PayRunRig.Iso(from), method = "manual", proRataRule = "none", statutoryFlags = new { statutory = true, income_tax = true } })).Id, 11, null, null));
        var loanDeduction = await rig.ComponentAsync("deduction", 12, PayRunRig.Version(from, "manual"), oneTime: true);
        var (_, slab) = await TaxTestSupport.SlabAsync(h, rig.Company, from);
        await TaxTestSupport.RuleAsync(h, rig, slab);
        var structure = await rig.StructureAsync(from.AddDays(30), [.. items]);
        var (loanPolicy, _) = await h.ActivePolicyAsync(hr, rig.Company, "loan", new Dictionary<string, object?> { ["maxAmountBasis"] = "salary_multiple", ["salaryMultiple"] = 3, ["interestMethod"] = "none", ["maxInstallments"] = 12 }, policyFrom, Ct);
        var loanType = await PostIdAsync(h, hr, "/api/hrm/loan-types", new { companyId = rig.Company, code = "LOAD", nameI18n = new { en = "Load loan", ur = "قرض" }, kind = "loan", policyId = loanPolicy, deductionComponentId = loanDeduction.Id });
        Step("policies, shifts, components, structure, tax rule");

        // The line manager (not paid by this group) and the three template employees, one per shift.
        var joining = histFrom.AddMonths(-13); // before the history and before the leave year of the opening balance
        var managerUser = await h.UserAsync(Ct, null, "employee");
        var manager = await HireAsync(h, rig, hr, joining, rig.Place, null, null);
        await h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, managerUser, manager);
        var templates = new Guid[3];
        var applicant = await h.UserAsync(Ct, null, "employee");
        for (var s = 0; s < 3; s++)
        {
            templates[s] = await HireAsync(h, rig, hr, joining, rig.Place, rig.Group, manager);
            await rig.PayAsync(templates[s], structure, joining, (basic.Id, TemplateBasic));
            await AccountAsync(h, rig, templates[s], s, joining);
            var opening = await h.PostAsync(hr, $"/api/hrm/employments/{templates[s]}/leave-ledger", new { leaveTypeId = leaveType, kind = "opening", quantity = 8m, entryDate = Iso(new DateOnly(anchor.Year, 1, 1)), reason = "Opening balance" }, Ct);
            Assert.True(opening.Status == HttpStatusCode.Created, opening.Body);
        }

        await h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, applicant, templates[0]);
        Step("manager and template employees");

        // Rosters: each template works its shift Monday to Saturday from the payroll month's start to today, Sunday off, published.
        var days = Enumerable.Range(0, today.DayNumber - anchor.DayNumber + 1).Select(anchor.AddDays).ToArray();
        for (var s = 0; s < 3; s++)
        {
            var roster = await PostIdAsync(h, hr, "/api/hrm/rosters", new { companyId = rig.Company, name = "Load roster " + s, orgUnitId = rig.Place.OrgUnit, periodStart = Iso(days[0]), periodEnd = Iso(days[^1]) });
            var changed = await h.PutAsync(hr, $"/api/hrm/rosters/{roster}/days", new
            {
                changes = days.Select(d => d.DayOfWeek == DayOfWeek.Sunday
                    ? new { employmentId = templates[s], workDate = Iso(d), dayType = "weekly_off", shiftId = (Guid?)null, reason = (string?)null }
                    : new { employmentId = templates[s], workDate = Iso(d), dayType = "working", shiftId = (Guid?)shifts[s], reason = (string?)null }).ToArray(),
            }, Ct);
            Assert.True(changed.Status == HttpStatusCode.OK, changed.Body);
            var published = await h.PostAsync(hr, $"/api/hrm/rosters/{roster}/publish", new { rowVersion = await h.ScalarAsync<long>("select row_version from hrm.rosters where id = $1", Ct, roster) }, Ct);
            Assert.True(published.Status == HttpStatusCode.OK, published.Body);

            // The template's punches over the same days (HR entry), then template 0's first working week worked out by the engine (the day row copies come from it).
            var starts = new[] { "06:00", "14:00", "22:00" };
            var events = days.Where(d => d < today && d.DayOfWeek != DayOfWeek.Sunday).SelectMany(d => new[]
            {
                new { employmentId = templates[s], eventAt = At(d, starts[s]).AddMinutes(2), direction = "in", source = "hr_entry", idempotencyKey = $"tpl:{s}:{Iso(d)}:in" },
                new { employmentId = templates[s], eventAt = At(d, starts[s]).AddHours(8).AddMinutes(3), direction = "out", source = "hr_entry", idempotencyKey = $"tpl:{s}:{Iso(d)}:out" },
            }).ToArray();
            var punched = await h.PostAsync(hr, "/api/hrm/attendance/events", new { events }, Ct);
            Assert.True(punched.Status == HttpStatusCode.OK, punched.Body);
        }

        var processed = await h.PostAsync(hr, $"/api/hrm/employments/{templates[0]}/attendance-days/process", new { from = Iso(anchor), to = Iso(anchor.AddDays(6)) }, Ct);
        Assert.True(processed.Status == HttpStatusCode.OK, processed.Body);
        var dayTemplate = await h.ScalarAsync<Guid>("select id from hrm.attendance_days where employment_id = $1 and result = 'present' and superseded_at is null order by work_date limit 1", Ct, templates[0]);
        Step("rosters, template punches, engine day");

        // Template 0's loan: applied for by the employee, approved by the line manager and finance, paid out; repaid from the payroll month.
        var asked = await h.PostAsync(applicant, "/api/hrm/loans", new { loanTypeId = loanType, principal = 120_000m, installments = 12, startPeriodId = rig.Period.Id, reason = "Family need" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var loan = asked.Json.GetProperty("id").GetGuid();
        foreach (var who in new[] { managerUser, finance })
        {
            var task = await h.ScalarAsync<Guid>("""
                select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id
                where i.document_type = 'hrm.loan_application' and i.document_id = $1 and t.status = 'pending' order by t.created_at desc limit 1
                """, Ct, loan);
            var approved = await h.PostAsync(who, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct);
            Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        }

        var disbursed = await h.PostAsync(rig.Manager, $"/api/hrm/loans/{loan}/disburse", new { date = Iso(anchor.AddDays(-20)), reference = "LOAD-1" }, Ct);
        if (disbursed.Status != HttpStatusCode.OK)
        {
            disbursed = await h.PostAsync(hr, $"/api/hrm/loans/{loan}/disburse", new { date = Iso(anchor.AddDays(-20)), reference = "LOAD-1" }, Ct);
        }

        Assert.True(disbursed.Status == HttpStatusCode.OK, disbursed.Body);

        // Push devices (biometric switch on, consent recorded): twenty at one location, a pusher allowed to push, template 0 mapped on the first.
        var held = await h.PutAsync(rig.Admin, "/api/cfg/settings/hrm.att.biometric_enabled", new { layer = "company", scopeId = rig.Company, value = true, reason = "devices" }, Ct);
        if (held.Status == HttpStatusCode.Accepted)
        {
            Assert.Equal(HttpStatusCode.OK, (await h.PostAsync(rig.Second, $"/api/iam/maker-checker-requests/{held.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct)).Status);
        }
        else
        {
            Assert.True(held.Status == HttpStatusCode.OK, held.Body);
        }

        var secret = "load-" + Guid.NewGuid().ToString("N"); // TEST ONLY: the push devices' shared secret in the test customer, made at run time (review S1.52 finding 8)
        var devices = new Guid[LoadOptions.Devices];
        for (var i = 0; i < devices.Length; i++)
        {
            devices[i] = await PostIdAsync(h, hr, "/api/hrm/attendance/devices", new { companyId = rig.Company, locationId = location, serialNo = $"LOAD-{o.Seed}-{i:00}", provider = "generic_push", credentials = secret });
        }

        var map = await h.PostAsync(hr, "/api/hrm/attendance/device-maps", new
        {
            companyId = rig.Company, deviceId = devices[0], deviceUserNo = "T0", employeeNo = await h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, templates[0]),
            validFrom = Iso(anchor.AddDays(-30)), consentDate = Iso(anchor.AddDays(-30)),
        }, Ct);
        Assert.True(map.Status == HttpStatusCode.Created, map.Body);
        var pusher = await h.UserAsync(Ct);
        await h.AssignAsync(pusher, await h.RoleAsync(Ct, ["hrm.attendance_devices.push"]), rig.Company, today.AddDays(-1), null, Ct);
        Step("loan, devices, device user");

        // The month before the payroll month, for the templates: calculated, validated, reviewed, approved and locked through the API (the copies' history copies it).
        Assert.Equal(HttpStatusCode.OK, (await h.PostAsync(rig.Admin, "/api/cfg/readiness/hrm/go-live", new { companyId = rig.Company, overrideReason = "test company, not fully set up" }, Ct)).Status);
        var historyPeriod = await h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, rig.Group, anchor.AddMonths(-1));
        var historyRun = await rig.RunAsync(historyPeriod);
        await LockRunAsync(h, rig, historyRun, approver);
        var historyAttendancePeriod = await h.ScalarAsync<Guid>("select id from hrm.attendance_periods where pay_period_id = $1", Ct, historyPeriod);
        Step("history month for the templates (API, every stage)");

        // Bulk copies to the customer's size.
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["seed"] = o.Seed, ["clones"] = Num(o.Clones), ["sample"] = Num(o.Sample), ["unit_count"] = Num(units.Length), ["templates"] = Array(templates),
            ["units"] = Array(units), ["shifts"] = Array(shifts), ["devices"] = Array(devices), ["device_count"] = Num(devices.Length), ["mapped"] = Num(o.Mapped),
            ["inbox_from"] = Num(o.Inbox.From), ["inbox_to"] = Num(o.Inbox.To), ["manager"] = manager.ToString(), ["basic"] = basic.Id.ToString(),
            ["anchor"] = Iso(anchor), ["p_start"] = Iso(anchor), ["p_end"] = Iso(rig.Period.End), ["hist_from"] = Iso(histFrom), ["nightly_from"] = Iso(today.AddDays(-2)),
            ["nightly_to"] = Iso(today.AddDays(-1)), ["loan_template"] = templates[0].ToString(), ["map_template"] = templates[0].ToString(), ["group"] = rig.Group.ToString(),
            ["history_run"] = historyRun.ToString(), ["history_attendance_period"] = historyAttendancePeriod.ToString(), ["day_template"] = dayTemplate.ToString(),
        };
        await using var c = await AdministratorAsync(fx, h.Code);
        await ExecAsync(c, "set session_replication_role = replica");
        await PartitionsAsync(c, histFrom, today);
        Step("partitions of the history months");
        foreach (var file in new[] { "00-people.sql", "10-employees.sql", "20-loans-devices.sql", "30-attendance.sql", "35-attendance-totals.sql", "40-pay-history.sql" })
        {
            await ExecAsync(c, Fill(await File.ReadAllTextAsync(Path.Combine(SqlFolder, file), Ct), values));
            Step("SQL " + file);
        }

        await ExecAsync(c, "set session_replication_role = origin");
        await ExecAsync(c, "analyze");
        Step("analyze");
        var hash = await HashAsync(c, values);
        Step("data hash");

        // The copies are what they should be (triggers were off: counted here instead).
        Assert.Equal((long)o.Employees, await h.ScalarAsync<long>("select count(*) from hrm.pay_run_employees where pay_run_id = $1", Ct, historyRun));
        Assert.Equal((long)o.Clones, await h.ScalarAsync<long>("select count(*) from hrm.employments where company_id = $1 and employee_no like 'L%'", Ct, rig.Company));
        Assert.Equal((long)(o.Inbox.To - o.Inbox.From + 1) + 3, await h.ScalarAsync<long>("select count(*) from hrm.employment_assignments where manager_employment_id = $1", Ct, manager));
        return new LoadWorld(o, rig, hr, approver, managerUser, manager, templates, units, shifts, devices, secret, pusher, historyRun, anchor, today, hash, steps);
    }

    /// <summary>Calculate, validate, review, approve (another person) and lock a run through the API and the real worker.</summary>
    public static async Task LockRunAsync(AccessHarness h, PayRunRig rig, Guid run, Guid approver)
    {
        ArgumentNullException.ThrowIfNull(h);
        ArgumentNullException.ThrowIfNull(rig);
        await rig.AskAsync(run);
        await rig.RunJobsAsync();
        var validated = await h.PostAsync(rig.Manager, $"{PayRunRig.Runs}/{run}/validate", null, Ct);
        Assert.True(validated.Status == HttpStatusCode.OK && validated.Json.GetProperty("passed").GetBoolean(), validated.Body);
        var reviewed = await h.PostAsync(rig.Manager, $"{PayRunRig.Runs}/{run}/review", new { }, Ct);
        Assert.True(reviewed.Status == HttpStatusCode.Accepted, reviewed.Body);
        var task = await h.ScalarAsync<Guid>("""
            select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id
            where i.document_type = 'hrm.pay_run' and i.document_id = $1 and t.status = 'pending' order by t.created_at desc limit 1
            """, Ct, run);
        var approved = await h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        var locked = await h.PostAsync(rig.Manager, $"{PayRunRig.Runs}/{run}/lock", null, Ct);
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
    }

    /// <summary>The data hash of the copies (<c>tests/Load/sql/90-hash.sql</c>) on a connection that holds <c>load_people</c>.</summary>
    private static async Task<string> HashAsync(NpgsqlConnection c, IReadOnlyDictionary<string, string> values)
    {
        await using var command = new NpgsqlCommand(Fill(await File.ReadAllTextAsync(Path.Combine(SqlFolder, "90-hash.sql"), Ct), values), c) { CommandTimeout = 3600 };
        return (string)(await command.ExecuteScalarAsync(Ct))!;
    }

    /// <summary>A connection to the customer's database as the server's administrator (bulk copies only; the application never connects so).</summary>
    public static async Task<NpgsqlConnection> AdministratorAsync(TenancyFixture fx, string code)
    {
        ArgumentNullException.ThrowIfNull(fx);
        var tenant = await fx.TenantAsync(code, Ct);
        var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(fx.AdminConnectionString) { Database = tenant.DatabaseName, CommandTimeout = 3600 }.ConnectionString);
        await c.OpenAsync(Ct);
        return c;
    }

    /// <summary>Monthly partitions of the punch and day tables for history months before the first the migrations made, owned like their parent and readable by the backup login (R-594).</summary>
    private static async Task PartitionsAsync(NpgsqlConnection c, DateOnly from, DateOnly to)
    {
        foreach (var table in new[] { "attendance_days", "attendance_events" })
        {
            for (var month = new DateOnly(from.Year, from.Month, 1); month <= to; month = month.AddMonths(1))
            {
                var name = $"{table}_p{month:yyyy_MM}";
                var exists = await new NpgsqlCommand($"select exists (select 1 from pg_inherits i join pg_class p on p.oid = i.inhparent join pg_class k on k.oid = i.inhrelid where p.oid = 'hrm.{table}'::regclass and pg_get_expr(k.relpartbound, k.oid) like 'FOR VALUES FROM (''{month:yyyy-MM-dd}'')%')", c).ExecuteScalarAsync(Ct);
                if (exists is true)
                {
                    continue;
                }

                await ExecAsync(c, $"create table hrm.{name} partition of hrm.{table} for values from ('{month:yyyy-MM-dd}') to ('{month.AddMonths(1):yyyy-MM-dd}')");
                await ExecAsync(c, $"alter table hrm.{name} owner to {await new NpgsqlCommand($"select pg_get_userbyid(relowner) from pg_class where oid = 'hrm.{table}'::regclass", c).ExecuteScalarAsync(Ct)}");

                // pg_dump locks every partition itself, so the backup login reads each one, as for the partitions the monthly job makes (R-594).
                await ExecAsync(c, $"grant select on hrm.{name} to backup");
            }
        }
    }

    public static async Task ExecAsync(NpgsqlConnection c, string sql)
    {
        ArgumentNullException.ThrowIfNull(c);
        await using var command = new NpgsqlCommand(sql, c) { CommandTimeout = 3600 };
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>Fills the <c>{{name}}</c> places of a step with the generator's own values (keys, dates and numbers it made; never outside input).</summary>
    public static string Fill(string sql, IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentNullException.ThrowIfNull(values);
        foreach (var (name, value) in values)
        {
            sql = sql.Replace("{{" + name + "}}", value, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("{{", sql, StringComparison.Ordinal);
        return sql;
    }

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);

    private static string Array(IEnumerable<Guid> ids) => "{" + string.Join(",", ids) + "}";

    public static DateTimeOffset At(DateOnly d, string hhmm) => ReportOrg.At(d, hhmm);

    private static async Task SetAsync(AccessHarness h, Guid user, Guid company, string type, DateOnly from, Guid policy)
    {
        var set = await h.ActivateSetAsync(user, company, type, from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = new[] { "permanent" } }]));
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
    }

    private static async Task<Guid> PostIdAsync(AccessHarness h, Guid user, string path, object body)
    {
        var answer = await h.PostAsync(user, path, body, Ct);
        Assert.True(answer.Status == HttpStatusCode.Created, answer.Body);
        return answer.Json.GetProperty("id").GetGuid();
    }

    private static Task<Guid> ShiftAsync(AccessHarness h, Guid hr, Guid company, string start, string end, bool crosses)
    {
        var code = "S" + start[..2] + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        return PostIdAsync(h, hr, "/api/hrm/shifts", new
        {
            companyId = company, code, nameI18n = new { en = "Shift " + start, ur = "شفٹ " + start }, shiftType = "fixed", startTime = start, endTime = end, crossesMidnight = crosses, minFullDayMinutes = 1,
        });
    }

    private static async Task<Guid> HireAsync(AccessHarness h, PayRunRig rig, Guid hr, DateOnly joining, (Guid OrgUnit, Guid Branch) place, Guid? group, Guid? manager)
    {
        var person = (Guid)(await h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        var answer = await h.PostAsync(hr, "/api/hrm/employments", new
        {
            personId = person, companyId = rig.Company, employeeType = "permanent", joiningDate = Iso(joining),
            assignment = new { orgUnitId = place.OrgUnit, branchId = place.Branch, title = "Officer", payGroupId = group, managerEmploymentId = manager },
        }, Ct);
        Assert.True(answer.Status == HttpStatusCode.Created, answer.Body);
        return answer.Json.GetProperty("id").GetGuid();
    }

    /// <summary>A payout account of its own for a template (a TEST bank; the IBAN's check digits worked out, so each template's account is a different valid one).</summary>
    private static async Task AccountAsync(AccessHarness h, PayRunRig rig, Guid employment, int n, DateOnly from)
    {
        await using (var owner = await h.OwnerAsync(null, Ct))
        {
            await AccessHarness.ExecAsync(owner, """
                insert into ref.banks (id, code, name_i18n, country_code, created_at, created_by, updated_at, updated_by)
                values ($1, 'LOADBANK', '{"en":"Load Bank"}', 'PK', now(), $2, now(), $2) on conflict do nothing
                """, Ct, Guid.CreateVersion7(), BaselineSeed.SystemUserId);
        }

        var bank = await h.ScalarAsync<Guid>("select id from ref.banks where code = 'LOADBANK'", Ct);
        var change = new
        {
            action = "add", paymentMode = "bank_transfer", bankId = bank, accountTitle = "Salary account", iban = Iban("SCBL", $"{9_000_000_000_000_000L + n}"), splitKind = "remainder",
            validFrom = Iso(from),
        };
        var added = await h.PostAsync(rig.Hr, $"/api/hrm/employments/{employment}/bank-accounts", new { changes = new[] { change }, reason = "salary account", duplicates = "review" }, Ct);
        Assert.True(added.Status is HttpStatusCode.OK or HttpStatusCode.Created, added.Body);
    }

    /// <summary>A Pakistani IBAN (PK, two check digits, four letters of the bank, sixteen digits) with its ISO 13616 check digits.</summary>
    public static string Iban(string bank, string account)
    {
        ArgumentNullException.ThrowIfNull(bank);
        ArgumentNullException.ThrowIfNull(account);
        var bban = bank + account.PadLeft(16, '0');
        var digits = new StringBuilder();
        foreach (var ch in bban + "PK00")
        {
            digits.Append(char.IsLetter(ch) ? (ch - 'A' + 10).ToString(CultureInfo.InvariantCulture) : ch.ToString());
        }

        var check = 98 - (int)(BigInteger.Parse(digits.ToString(), CultureInfo.InvariantCulture) % 97);
        return $"PK{check:00}{bban}";
    }
}
