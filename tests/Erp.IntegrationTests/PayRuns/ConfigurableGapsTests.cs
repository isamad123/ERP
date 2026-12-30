using System.Net;
using Erp.Hrm.Application.Payroll;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// Slice S1.54 part b (CR-126 S1.54b detail) through the real API pipeline, access engine, calculation job and a real PostgreSQL: gap G1 (absent days the attendance policy makes
/// unpaid reach the deduction formula, the payroll officer approves each month's deduction in the run's review, never automatically and never their own; a new policy version
/// changes the next calculation and none may change a locked period), gap G8 (the deduction limit as a warning or a block, per the company's settings) and gap G9 (the minimum
/// wage of the work location's region from a statutory table the company names; warn, block or unknown). Every number is a TEST value; the company date is the harness
/// clock's in Asia/Karachi.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ConfigurableGapsTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Runs = PayRunRig.Runs;
    private AccessHarness _h = null!;
    private Guid _bank;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        await using var owner = await _h.OwnerAsync(null, Ct);
        await AccessHarness.ExecAsync(owner, """
            insert into ref.banks (id, code, name_i18n, country_code, created_at, created_by, updated_at, updated_by)
            values ($1, 'PAYBANK', '{"en":"Pay Bank"}', 'PK', now(), $2, now(), $2) on conflict do nothing
            """, Ct, Guid.CreateVersion7(), BaselineSeed.SystemUserId);
        _bank = await AccessHarness.ScalarAsync<Guid>(owner, "select id from ref.banks where code = 'PAYBANK'", Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly Dictionary<string, object> Attendance = new()
    {
        ["lateGraceMinutes"] = 10, ["earlyGraceMinutes"] = 10, ["absentBelowMinutes"] = 240, ["breakMode"] = "fixed", ["breakMinutes"] = 60, ["roundingMode"] = "none",
        ["shiftWindowMinutes"] = 240, ["weeklyOffWork"] = "record", ["holidayWork"] = "record",
    };

    private static readonly string[] NoPunch = ["no_punch"];

    private static Dictionary<string, object> AttendanceWith(object absentDays) => new(Attendance) { ["absentDays"] = absentDays };

    // ------------------------------------------------------------------ G1 absent days unpaid with a monthly approval

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // X4: the sign-in stands on another employment of the same person
    public async Task FR_HRM_PAY_07_PAY_11_FR_XM_32_G1_unpaid_absent_days_are_deducted_only_after_the_payroll_officers_monthly_approval_and_an_admins_new_version_is_used_next(bool elsewhere)
    {
        var rig = await PayRunRig.CreateAsync(_h, fx, lanes: 1);
        await rig.SettingAsync("hrm.bank_accounts.requires_approval", false);
        var from = rig.Period.Start.AddDays(-400);
        var basic = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed"));
        // The deduction is the customer's formula over the two named inputs (TEST: one absent day costs the basic over the policy's divisor).
        var absent = await rig.ComponentAsync("deduction", 2, PayRunRig.Version(from, "formula", formula: $"if($unpaid_absent_days > 0, {basic.Code} / $absent_day_divisor * $unpaid_absent_days, 0)"));
        var structure = await rig.StructureAsync(rig.Period.Start.AddDays(-120), (basic.Id, 1, null, null), (absent.Id, 2, null, null));
        var e1 = await EmployeeAsync(rig, structure, basic.Id, 30_000m);
        var e2 = await EmployeeAsync(rig, structure, basic.Id, 30_000m);

        // Absent days are not unpaid by default: a policy without absentDays makes no input. The HR administrator turns it on from the period's second day, divisor 30 (TEST).
        var start = rig.Period.Start;
        var (policy, v1) = await _h.ActivePolicyAsync(rig.Hr, rig.Company, "attendance",
            AttendanceWith(new { unpaid = true, from = PayRunRig.Iso(start.AddDays(1)), divisor = 30, kinds = NoPunch }), start.AddDays(-60), Ct);
        var period = await AttendancePeriodAsync(rig, rig.Period.Id, start, rig.Period.End);
        await DayAsync(rig, e1, start, "absent", v1, period);                          // before the start date: paid
        await DayAsync(rig, e1, start.AddDays(1), "absent", v1, period);               // unpaid
        await DayAsync(rig, e1, start.AddDays(2), "absent", v1, period, punched: true); // absent for working too little: not a no-punch day
        await DayAsync(rig, e1, start.AddDays(3), "absent", v1, period);               // unpaid
        await DayAsync(rig, e1, start.AddDays(4), "present", v1, period);
        await DayAsync(rig, e2, start.AddDays(1), "absent", v1, period);               // unpaid
        // Review S1.54b finding 1: a person who did punch is never unpaid as a "no punch" day, even when the engine kept no punch on the day row (punches outside the
        // shift's window leave an exception; a punch of the date that no result counted).
        var outside = await DayAsync(rig, e1, start.AddDays(5), "absent", v1, period);
        await _h.ExecAsync("""
            insert into hrm.attendance_exceptions (id, company_id, employment_id, work_date, kind, attendance_day_id, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4, 'outside_tolerance', $5, 'open', now(), $6, now(), $6)
            """, Ct, Guid.CreateVersion7(), rig.Company, e1, start.AddDays(5), outside, BaselineSeed.SystemUserId);
        await DayAsync(rig, e1, start.AddDays(6), "absent", v1, period);
        var punch = await _h.PostAsync(rig.Hr, "/api/hrm/attendance/events", new
        {
            events = new[] { new { employmentId = e1, eventAt = new DateTimeOffset(start.AddDays(6).ToDateTime(new TimeOnly(4, 0)), TimeSpan.FromHours(5)), direction = "in", source = "hr_entry", idempotencyKey = "t:" + Guid.NewGuid().ToString("N") } },
        }, Ct);
        Assert.True(punch.Status == HttpStatusCode.OK, punch.Body);

        var run = await CalculatedAsync(rig);
        Assert.Equal(2_000m, await LineAsync(run, e1, absent.Id)); // 30,000 / 30 x 2
        Assert.Equal(1_000m, await LineAsync(run, e2, absent.Id));

        // Never automatic: validation stops at the approval the deduction needs.
        var validated = await _h.PostAsync(rig.Manager, $"{Runs}/{run}/validate", null, Ct);
        Assert.True(validated.Status == HttpStatusCode.OK, validated.Body);
        Assert.False(validated.Json.GetProperty("passed").GetBoolean());
        Assert.Equal(2, validated.Json.GetProperty("blocking").GetInt32());
        var flags = await FlagsAsync(rig, run);
        Assert.Contains(PayFlags.AbsentDeduction, flags[e1]);
        Assert.Contains(PayFlags.AbsentDeduction, flags[e2]);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(rig.Manager, $"{Runs}/{run}/review", new { }, Ct)).Status);

        // Only the approval permission approves it (the override permission does not), with a reason; nobody approves a deduction of their own pay.
        var officer = await _h.UserAsync(Ct, null, "payroll_officer");
        var ownOfficer = await _h.UserAsync(Ct, null, "payroll_officer");
        await _h.LinkAsync(e2, ownOfficer, elsewhere, Ct);
        var accepter = await _h.UserAsync(Ct);
        await _h.AssignAsync(accepter, await _h.RoleAsync(Ct, ["hrm.pay.run", "hrm.pay_runs.read", "hrm.pay_run_employees.read", "hrm.pay.flags.accept"], [("*", "all")], []), null, rig.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await ResolveAsync(accepter, run, [e1], "Checked the register")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await ResolveAsync(officer, run, [e1], null)).Status);
        var own = await ResolveAsync(ownOfficer, run, [e2], "Mine");
        Assert.Equal(HttpStatusCode.Conflict, own.Status);
        Assert.Equal("errors.hrm.pay.flags.own_pay", own.Json.GetProperty("title").GetString());
        var approved = await ResolveAsync(officer, run, [e1, e2], "Checked against the muster roll");
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal(2L, await _h.ScalarAsync<long>("""
            select count(*) from aud.security_events where event_type = 'hrm.pay_run.flag_approved' and details -> 'payload' ->> 'kind' = 'approval'
              and details -> 'payload' ->> 'permission' = 'hrm.pay.absent_deduction.approve' and details -> 'payload' ->> 'flag' = 'absent_deduction' and actor = $1
            """, Ct, officer.ToString()));
        var passed = await _h.PostAsync(rig.Manager, $"{Runs}/{run}/validate", null, Ct);
        Assert.True(passed.Json.GetProperty("passed").GetBoolean(), passed.Body);
        Assert.Contains(PayFlags.AcceptedPrefix + PayFlags.AbsentDeduction, await _h.ScalarAsync<string[]>("select validation_flags from hrm.pay_run_employees where pay_run_id = $1 and employment_id = $2", Ct, run, e1));

        // A recalculation asks for the approval again.
        await rig.AskAsync(run, "recalculate", new { employmentIds = new[] { e1 }, acceptOpenItems = true });
        await rig.RunJobsAsync();
        Assert.False((await _h.PostAsync(rig.Manager, $"{Runs}/{run}/validate", null, Ct)).Json.GetProperty("passed").GetBoolean());
        Assert.Contains(PayFlags.AbsentDeduction, (await FlagsAsync(rig, run))[e1]);

        // The HR administrator changes the divisor to 26 in a new version from the period's start (TEST): the next calculation from fresh data uses it without processing
        // the days again (a recalculation keeps its frozen snapshot unless asked for a fresh one, S1.35b).
        var v2 = await NewVersionAsync(rig, policy, AttendanceWith(new { unpaid = true, from = PayRunPlan(start.AddDays(1)), divisor = 26, kinds = NoPunch }), start);
        Assert.Equal(HttpStatusCode.OK, v2.Status);
        await rig.AskAsync(run, "recalculate", new { employmentIds = new[] { e1, e2 }, acceptOpenItems = true, freshSnapshot = true });
        await rig.RunJobsAsync();
        // 30,000 / 26 x 2 = 2,307.6923 and x 1 = 1,153.8462, rounded to the minor unit of the harness company's currency (two or four places).
        Assert.InRange(await LineAsync(run, e1, absent.Id), 2_307.69m, 2_307.6924m);
        Assert.InRange(await LineAsync(run, e2, absent.Id), 1_153.8462m, 1_153.85m);

        // A locked period is never changed: a version whose rule would start inside it is refused with the field and the period's end.
        await _h.ExecAsync("update hrm.pay_runs set status = 'locked' where id = $1", Ct, run);
        await _h.ExecAsync("update hrm.pay_run_employees set run_status = 'locked' where pay_run_id = $1 and status <> 'excluded'", Ct, run);
        var inside = await NewVersionAsync(rig, policy, AttendanceWith(new { unpaid = true, from = PayRunPlan(start.AddDays(2)), divisor = 20, kinds = NoPunch }), start.AddDays(2));
        Assert.Equal(HttpStatusCode.BadRequest, inside.Status);
        Assert.Contains("errors.hrm.policy.attendance.absent_days_from_in_closed_period", inside.Body, StringComparison.Ordinal);
        Assert.Contains(PayRunRig.Iso(rig.Period.End), inside.Body, StringComparison.Ordinal);
        // Review S1.54b finding 2: turning the rule off from a day of the locked period is refused too (the period's days would change on a correction run).
        var draft = await _h.ScalarAsync<Guid>("select id from hrm.policy_versions where policy_id = $1 and status = 'draft'", Ct, policy);
        var off = await _h.PutAsync(rig.Hr, $"/api/hrm/policy-versions/{draft}/parameters", new
        {
            parameters = AttendanceWith(new { unpaid = false }), rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.policy_versions where id = $1", Ct, draft),
        }, Ct);
        Assert.True(off.Status == HttpStatusCode.OK, off.Body);
        var turnedOff = await NewVersionAsync(rig, policy, [], start.AddDays(5), reuseDraft: true);
        Assert.Equal(HttpStatusCode.BadRequest, turnedOff.Status);
        Assert.Contains("errors.hrm.policy.attendance.absent_days_from_in_closed_period", turnedOff.Body, StringComparison.Ordinal);
        var on = await _h.PutAsync(rig.Hr, $"/api/hrm/policy-versions/{draft}/parameters", new
        {
            parameters = AttendanceWith(new { unpaid = true, from = PayRunPlan(start.AddDays(2)), divisor = 20, kinds = NoPunch }),
            rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.policy_versions where id = $1", Ct, draft),
        }, Ct);
        Assert.True(on.Status == HttpStatusCode.OK, on.Body);
        var after = await NewVersionAsync(rig, policy, [], rig.Period.End.AddDays(1), reuseDraft: true);
        Assert.True(after.Status == HttpStatusCode.OK, after.Body); // its rule starts after the locked period: allowed
    }

    // ------------------------------------------------------------------ G8 deduction limit, G9 minimum wage

    [Fact]
    public async Task FR_HRM_PAY_11_G8_G9_the_deduction_limit_and_the_minimum_wage_follow_the_companys_settings_and_table_and_an_admins_change_is_used_by_the_next_validation()
    {
        var rig = await PayRunRig.CreateAsync(_h, fx, lanes: 1);
        await rig.SettingAsync("hrm.bank_accounts.requires_approval", false);
        var from = rig.Period.Start.AddDays(-400);
        var basic = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed"));
        var advance = await rig.ComponentAsync("deduction", 2, PayRunRig.Version(from, "fixed"));
        var coop = await rig.ComponentAsync("deduction", 3, PayRunRig.Version(from, "fixed"));
        var structure = await rig.StructureAsync(rig.Period.Start.AddDays(-120), (basic.Id, 1, null, null), (advance.Id, 2, null, null), (coop.Id, 3, null, null));
        var ta = await LocationAsync(rig, "TA");
        var tb = await LocationAsync(rig, "TB");
        // TEST pay: low (20,000 in TA), heavy deductions (16,000 of 30,000 in TB), a co-operative member (16,000 incl. 1,000 co-operative in TB), no location.
        var low = await EmployeeAsync(rig, structure, basic.Id, 20_000m, location: ta);
        var heavy = await EmployeeAsync(rig, structure, basic.Id, 30_000m, location: tb, deductions: [(advance.Id, 16_000m)]);
        var member = await EmployeeAsync(rig, structure, basic.Id, 30_000m, location: tb, deductions: [(advance.Id, 15_000m), (coop.Id, 1_000m)]);
        var nowhere = await EmployeeAsync(rig, structure, basic.Id, 30_000m);

        // TEST tables in force before the run is calculated (the database keeps a calculated period's tables fixed): a minimum by region, and a lower one for everyone.
        var table = "test.min_wage_" + Guid.NewGuid().ToString("N")[..6];
        await TableAsync(rig.Company, table, rig.Period.Start.AddDays(-30), (25_000m, "TA"), (20_000m, "TB"));
        var lower = "test.min_wage_" + Guid.NewGuid().ToString("N")[..6];
        await TableAsync(rig.Company, lower, rig.Period.Start.AddDays(-30), (18_000m, null));

        // Off by default: nothing is checked.
        var run = await CalculatedAsync(rig);
        var quiet = await FlagsAsync(rig, run, validate: true);
        Assert.DoesNotContain(quiet.Values.SelectMany(f => f), f => f is PayFlags.DeductionAboveLimit or PayFlags.BelowMinimumWage or PayFlags.MinimumWageUnknown);

        // The administrator sets the limit (TEST 50%, 75% with the co-operative component) as a warning, and names the minimum wage table by region.
        var payrollManager = await _h.UserAsync(Ct, null, "payroll_manager");
        await rig.SettingAsync("hrm.pay.max_deduction_check", "warn");
        await rig.SettingAsync("hrm.pay.max_deduction_percent", 50m);
        await rig.SettingAsync("hrm.pay.max_deduction_higher_percent", 75m);
        await rig.SettingAsync("hrm.pay.max_deduction_higher_components", new[] { coop.Code });
        await rig.SettingAsync("hrm.pay.minimum_wage_check", "warn");
        await rig.SettingAsync("hrm.pay.minimum_wage_table", table);
        await rig.SettingAsync("hrm.pay.minimum_wage_proration", "none");

        var flags = await FlagsAsync(rig, run, validate: true);
        Assert.Contains(PayFlags.BelowMinimumWage, flags[low]);            // 20,000 < 25,000 (TA)
        Assert.Contains(PayFlags.DeductionAboveLimit, flags[heavy]);       // 16,000 > 50% of 30,000
        Assert.DoesNotContain(PayFlags.DeductionAboveLimit, flags.GetValueOrDefault(member) ?? []); // 16,000 within 75% when the co-operative line is in the pay
        Assert.Contains(PayFlags.MinimumWageUnknown, flags[nowhere]);      // no work location, no region
        Assert.DoesNotContain(PayFlags.BelowMinimumWage, flags[heavy]);    // 30,000 >= 20,000 (TB)
        var passed = await _h.PostAsync(rig.Manager, $"{Runs}/{run}/validate", null, Ct);
        Assert.True(passed.Json.GetProperty("passed").GetBoolean(), passed.Body); // warnings never stop validation

        // The administrator turns both checks to block and excludes the co-operative from the limit's higher share: the next validation blocks.
        await rig.SettingAsync("hrm.pay.max_deduction_check", "block");
        await rig.SettingAsync("hrm.pay.minimum_wage_check", "block");
        await rig.SettingAsync("hrm.pay.max_deduction_higher_percent", 0m);
        var blocked = await _h.PostAsync(rig.Manager, $"{Runs}/{run}/validate", null, Ct);
        Assert.False(blocked.Json.GetProperty("passed").GetBoolean());
        var now = await FlagsAsync(rig, run);
        Assert.Contains(PayFlags.BelowMinimumWageBlocking, now[low]);
        Assert.Contains(PayFlags.DeductionAboveLimitBlocking, now[heavy]);
        Assert.Contains(PayFlags.DeductionAboveLimitBlocking, now[member]); // 16,000 > 50% now that no higher share applies
        Assert.DoesNotContain(PayFlags.DeductionAboveLimit, now[heavy]);
        Assert.Equal(HttpStatusCode.Conflict, (await ResolveAsync(payrollManager, run, [low], "accept", PayFlags.BelowMinimumWageBlocking, "no")).Status); // a block is never accepted

        // Deductions the limit does not count (TEST: the advance) and a lower minimum in a second table the administrator names: the next validation passes again.
        await rig.SettingAsync("hrm.pay.max_deduction_excluded_components", new[] { advance.Code });
        await rig.SettingAsync("hrm.pay.minimum_wage_table", lower);
        var cleared = await _h.PostAsync(rig.Manager, $"{Runs}/{run}/validate", null, Ct);
        Assert.True(cleared.Json.GetProperty("passed").GetBoolean(), cleared.Body); // one unkeyed row applies to every region, the employee without a location too
    }

    // ------------------------------------------------------------------ helpers

    private static string PayRunPlan(DateOnly d) => PayRunRig.Iso(d);

    private async Task<Guid> EmployeeAsync(PayRunRig rig, Guid structure, Guid basic, decimal amount, Guid? location = null, (Guid Component, decimal Amount)[]? deductions = null)
    {
        var start = rig.Period.Start.AddDays(-400);
        var employment = await rig.HireAsync(start, location);
        await rig.PayAsync(employment, structure, rig.Period.Start.AddDays(-120), [(basic, amount), .. deductions ?? []]);
        var change = new
        {
            action = "add", paymentMode = "bank_transfer", bankId = _bank, accountTitle = "Salary account", iban = NewIban(), splitKind = "remainder", validFrom = PayRunRig.Iso(start),
        };
        var added = await _h.PostAsync(rig.Hr, $"/api/hrm/employments/{employment}/bank-accounts", new { changes = new[] { change }, reason = "salary account", duplicates = "review" }, Ct);
        Assert.True(added.Status is HttpStatusCode.OK or HttpStatusCode.Created, added.Body);
        return employment;
    }

    /// <summary>A location of the rig's branch in a TEST ONLY region.</summary>
    private async Task<Guid> LocationAsync(PayRunRig rig, string region)
    {
        var id = (Guid)(await _h.RowAsync("org.locations", rig.Company, new Dictionary<string, object?> { ["branch_id"] = rig.Place.Branch }, Ct))["id"]!;
        await _h.ExecAsync("update org.locations set region_code = $2, row_version = row_version + 1 where id = $1", Ct, id, region);
        return id;
    }

    /// <summary>A TEST ONLY lookup table version of the company in force from the date (rows: fixed amount, region key), written whole in one transaction.</summary>
    private async Task TableAsync(Guid company, string code, DateOnly from, params (decimal Fixed, string? Key)[] rows)
    {
        var id = Guid.CreateVersion7();
        await using var c = await _h.OwnerAsync(null, Ct);
        await using var tx = await c.BeginTransactionAsync(Ct);
        await AccessHarness.ExecAsync(c, """
            insert into hrm.statutory_tables (id, code, company_id, source, kind, description_i18n, valid_from, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'tenant', 'lookup', '{"en": "TEST ONLY fictional minimum wages"}'::jsonb, $4, now(), $1, now(), $1)
            """, Ct, id, code, company, from);
        var seq = 1;
        foreach (var row in rows)
        {
            await AccessHarness.ExecAsync(c, """
                insert into hrm.statutory_table_rows (id, table_id, seq, fixed_amount, key, attributes, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, $5, '{}'::jsonb, now(), $2, now(), $2)
                """, Ct, Guid.CreateVersion7(), id, seq++, row.Fixed, row.Key);
        }

        await tx.CommitAsync(Ct);
    }

    /// <summary>The attendance period of the pay period, opened as the engine opens one.</summary>
    private async Task<Guid> AttendancePeriodAsync(PayRunRig rig, Guid payPeriod, DateOnly start, DateOnly end)
    {
        var id = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into hrm.attendance_periods (id, company_id, pay_group_id, pay_period_id, period_start, period_end, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4, $5, $6, 'open', now(), $7, now(), $7)
            """, Ct, id, rig.Company, rig.Group, payPeriod, start, end, BaselineSeed.SystemUserId);
        return id;
    }

    /// <summary>A processed day result as the attendance engine writes it (S1.29a), under the policy version that processed it.</summary>
    private async Task<Guid> DayAsync(PayRunRig rig, Guid employment, DateOnly day, string result, Guid policyVersion, Guid period, bool punched = false)
    {
        var id = Guid.CreateVersion7();
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(9, 0)), TimeSpan.FromHours(5)).ToUniversalTime();
        await _h.ExecAsync("""
            insert into hrm.attendance_days (id, company_id, employment_id, work_date, day_type, result, first_in, last_out, worked_minutes, late_minutes, early_minutes, overtime_minutes,
                                             explanation, policy_version_id, period_id, processed_at, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4, 'working', $5, $6, $7, $8, 0, 0, 0, '{}'::jsonb, $9, $10, now(), now(), $11, now(), $11)
            """, Ct, id, rig.Company, employment, day, result, punched ? at : null, punched ? at.AddHours(1) : null, result == "present" ? 480 : punched ? 60 : 0,
            policyVersion, period, BaselineSeed.SystemUserId);
        return id;
    }

    private async Task<Answer> NewVersionAsync(PayRunRig rig, Guid policy, Dictionary<string, object> parameters, DateOnly from, bool reuseDraft = false)
    {
        Guid version;
        long rowVersion;
        if (reuseDraft)
        {
            version = await _h.ScalarAsync<Guid>("select id from hrm.policy_versions where policy_id = $1 and status = 'draft'", Ct, policy);
            rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.policy_versions where id = $1", Ct, version);
        }
        else
        {
            var draft = await _h.PostAsync(rig.Hr, $"{PolicyTestSupport.Policies}/{policy}/versions", new { parameters }, Ct);
            Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
            version = draft.Json.GetProperty("id").GetGuid();
            rowVersion = draft.Json.GetProperty("rowVersion").GetInt64();
        }

        return await _h.PostAsync(rig.Hr, $"/api/hrm/policy-versions/{version}/activate", new { effectiveFrom = PayRunRig.Iso(from), rowVersion }, Ct);
    }

    private static async Task<Guid> CalculatedAsync(PayRunRig rig)
    {
        var run = await rig.RunAsync();
        await rig.AskAsync(run);
        await rig.RunJobsAsync();
        Assert.Equal("calculated", (await rig.SummaryAsync(run)).GetProperty("status").GetString());
        return run;
    }

    private Task<decimal> LineAsync(Guid run, Guid employment, Guid component) => _h.ScalarAsync<decimal>("""
        select coalesce(sum(l.amount), 0) from hrm.pay_result_lines l join hrm.pay_results r on r.id = l.result_id
        where r.pay_run_id = $1 and r.employment_id = $2 and l.component_id = $3
        """, Ct, run, employment, component);

    private Task<Answer> ResolveAsync(Guid user, Guid run, Guid[] employments, string? reason) =>
        ResolveAsync(user, run, employments, "accept", PayFlags.AbsentDeduction, reason);

    private Task<Answer> ResolveAsync(Guid user, Guid run, Guid[] employments, string action, string flag, string? reason) =>
        _h.PostAsync(user, $"{Runs}/{run}/flags/resolve", new { action, employmentIds = employments, flag, reason }, Ct);

    /// <summary>The flags of the run's employees as the flags list shows them (after a validation when asked).</summary>
    private async Task<Dictionary<Guid, List<string>>> FlagsAsync(PayRunRig rig, Guid run, bool validate = false)
    {
        if (validate)
        {
            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Manager, $"{Runs}/{run}/validate", null, Ct)).Status);
        }

        var answer = await _h.GetAsync(rig.Manager, $"{Runs}/{run}/flags", Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        return answer.Json.GetProperty("items").EnumerateArray()
            .ToDictionary(i => i.GetProperty("employmentId").GetGuid(), i => i.GetProperty("flags").EnumerateArray().Select(f => f.GetString()!).ToList());
    }

    private static string NewIban()
    {
        var bban = "MEZN" + string.Concat(Enumerable.Range(0, 16).Select(_ => (char)('0' + Random.Shared.Next(10))));
        var digits = string.Concat((bban + "PK00").Select(ch => char.IsAsciiDigit(ch) ? ch.ToString() : (ch - 'A' + 10).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var check = 98 - (int)(System.Numerics.BigInteger.Parse(digits, System.Globalization.CultureInfo.InvariantCulture) % 97);
        return $"PK{check:00}{bban}";
    }
}
