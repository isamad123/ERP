using System.Net;
using System.Text.Json;
using Erp.Hrm.Application.Payroll;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// Slice G6 step 1 (CR-233, R-3280 to R-3284) through the real API, access engine, calculation job and PostgreSQL: the validation of a run says when a pay set-up cannot be right. FR-HRM-PAY-07 (hours nothing in the salary
/// reads; people in no pay group), FR-HRM-PAY-02 (income tax missing or a pay part nobody said anything about), FR-HRM-PAY-01 (a monthly contribution amount in a weekly pay group stops the run). Every warning leaves the
/// amounts as they are and is silent for a set-up that is right. Every rate, amount and word is a TEST value.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PaySetupFlagTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Runs = PayRunRig.Runs;
    private static readonly string[] Taxable = ["taxable"];
    private static readonly string[] Permanent = ["permanent"];
    private static readonly string[] NoPunch = ["no_punch"];
    private static readonly string[] SetupFlags =
    [
        PayFlags.OvertimeNotPaid, PayFlags.LatenessNotDeducted, PayFlags.UnpaidLeaveNotDeducted, PayFlags.AbsenceNotDeducted, PayFlags.LeavePayoutNotPaid, PayFlags.TaxComponentMissing, PayFlags.TaxWordMissing,
        PayFlags.MonthlyAmountUndivided, PayFlags.DaysWithoutSalary, PayFlags.DaysWithoutPayGroup, PayFlags.StructureNotForPerson, PayFlags.LeaveTakenTwice,
    ];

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

    // ------------------------------------------------------------------ A7 overtime nothing pays

    [Fact]
    public async Task G6_FR_HRM_PAY_07_FR_HRM_PAY_11_approved_overtime_that_no_part_of_the_salary_reads_is_named_accepted_with_a_reason_and_changes_no_amount()
    {
        var rig = await RigAsync();
        var from = rig.Period.Start.AddDays(-400);
        var basic = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed"));
        var overtime = await rig.ComponentAsync("earning", 2, PayRunRig.Version(from, "formula", formula: "$overtime_hours * 100"));
        var without = await rig.StructureAsync(from, (basic.Id, 1, null, null));
        var with = await rig.StructureAsync(from, (basic.Id, 1, null, null), (overtime.Id, 2, null, null));
        var forgotten = await EmployeeAsync(rig, without, basic.Id, 30_000m);
        var paid = await EmployeeAsync(rig, with, basic.Id, 30_000m);
        var none = await EmployeeAsync(rig, without, basic.Id, 30_000m);
        await OvertimeAsync(rig, forgotten);
        await OvertimeAsync(rig, paid);

        var run = await CalculatedAsync(rig);
        var before = await rig.HashesAsync(run);
        Assert.True((await ValidateAsync(rig, run)).GetProperty("passed").GetBoolean()); // a warning stops nothing
        var flags = await FlagsAsync(rig, run);
        Assert.Equal([PayFlags.OvertimeNotPaid], Setup(flags, forgotten));
        Assert.Empty(Setup(flags, paid));
        Assert.Empty(Setup(flags, none));
        Assert.Equal(30_000m, await NetAsync(run, forgotten));
        Assert.Equal(30_200m, await NetAsync(run, paid)); // two hours at the TEST rate

        var manager = await _h.UserAsync(Ct, null, "payroll_manager");
        Assert.Equal(HttpStatusCode.Forbidden, (await AcceptAsync(rig.Manager, run, PayFlags.OvertimeNotPaid, "TEST", forgotten)).Status); // the right to accept warnings, as for every other
        Assert.Equal(HttpStatusCode.OK, (await AcceptAsync(manager, run, PayFlags.OvertimeNotPaid, "TEST paid by hand", forgotten)).Status);
        await ValidateAsync(rig, run);
        Assert.Contains(PayFlags.OvertimeNotPaid, (await ItemAsync(rig, run, forgotten)).GetProperty("accepted").EnumerateArray().Select(f => f.GetString()));
        Assert.Equal(before, await rig.HashesAsync(run)); // no result changed
    }

    // ------------------------------------------------------------------ A9 income tax

    [Fact]
    public async Task G6_FR_HRM_PAY_02_FR_HRM_PAY_17_a_salary_without_income_tax_and_a_pay_part_the_tax_rule_has_no_word_for_are_named_with_the_part()
    {
        var rig = await RigAsync();
        var from = rig.Period.Start.AddDays(-400);
        var basic = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed"));
        var misspelt = await rig.ComponentAsync("earning", 2, Marked(from, ("taxabel", true)));
        var onPurpose = await rig.ComponentAsync("earning", 3, Marked(from, ("taxable", false)));
        var tax = await rig.ComponentAsync("deduction", 9, new { validFrom = PayRunRig.Iso(from), method = "manual", proRataRule = "none", statutoryFlags = new { statutory = true, income_tax = true } });
        var whole = await rig.StructureAsync(from, (basic.Id, 1, null, null), (onPurpose.Id, 3, 1_000m, null), (tax.Id, 9, null, null));
        var wrongWord = await rig.StructureAsync(from, (basic.Id, 1, null, null), (misspelt.Id, 2, 5_000m, null), (tax.Id, 9, null, null));
        var noTax = await rig.StructureAsync(from, (basic.Id, 1, null, null));
        var good = await EmployeeAsync(rig, whole, basic.Id, 90_000m);
        var hidden = await EmployeeAsync(rig, wrongWord, basic.Id, 90_000m);
        var untaxed = await EmployeeAsync(rig, noTax, basic.Id, 90_000m);
        var outsideRule = await EmployeeAsync(rig, noTax, basic.Id, 90_000m, type: "contract");
        await TaxTestSupport.RuleAsync(_h, rig, (await TaxTestSupport.SlabAsync(_h, rig.Company, from)).Code); // for permanent employees only

        var run = await CalculatedAsync(rig);
        Assert.True((await ValidateAsync(rig, run)).GetProperty("passed").GetBoolean());
        var flags = await FlagsAsync(rig, run);
        Assert.Empty(Setup(flags, good));
        Assert.Equal([PayFlags.TaxWordMissing], Setup(flags, hidden));
        Assert.Equal([misspelt.Code], Parts(await ItemAsync(rig, run, hidden)));
        Assert.Equal([PayFlags.TaxComponentMissing], Setup(flags, untaxed));
        Assert.Empty(Setup(flags, outsideRule)); // no tax rule applies to them: deliberately without tax

        // The headcount report shows the flag, not what is kept beside it.
        var report = await _h.GetAsync(await _h.UserAsync(Ct, null, "payroll_manager"), $"/api/hrm/payroll-reports/headcount_reconciliation?runId={run}", Ct);
        Assert.Contains(PayFlags.TaxWordMissing, report.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("tax_word:", report.Body, StringComparison.Ordinal);

        // The page of the part offers the words of the rule, and a new version that says it plainly ends the warning.
        var page = await _h.GetAsync(rig.Manager, $"/api/hrm/pay-components/{misspelt.Id}/detail", Ct);
        Assert.Equal("taxable", page.Json.GetProperty("words").GetProperty("tax").EnumerateArray().Single().GetProperty("word").GetString());
    }

    [Fact]
    public async Task G6_FR_HRM_PAY_02_a_company_that_has_a_tax_rule_and_no_income_tax_part_at_all_is_told_and_one_without_a_rule_is_not()
    {
        foreach (var withRule in new[] { false, true })
        {
            var rig = await RigAsync();
            var from = rig.Period.Start.AddDays(-400);
            if (withRule)
            {
                await TaxTestSupport.RuleAsync(_h, rig, (await TaxTestSupport.SlabAsync(_h, rig.Company, from)).Code); // for permanent employees only
            }

            var basic = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed"));
            var structure = await rig.StructureAsync(from, (basic.Id, 1, null, null));
            var permanent = await EmployeeAsync(rig, structure, basic.Id, 90_000m);
            var contract = await EmployeeAsync(rig, structure, basic.Id, 90_000m, type: "contract");
            var run = await CalculatedAsync(rig);
            await ValidateAsync(rig, run);
            var flags = await FlagsAsync(rig, run);
            Assert.Equal(withRule ? [PayFlags.TaxComponentMissing] : [], Setup(flags, permanent));
            Assert.Empty(Setup(flags, contract));
        }
    }

    /// <summary>R-3490: a tax rule is asked for each person whose frozen data holds no tax, whatever the others hold.</summary>
    [Fact]
    public async Task G6_R3490_FR_HRM_PAY_02_one_person_calculated_afresh_does_not_end_the_missing_tax_warning_of_the_others()
    {
        var rig = await RigAsync();
        var from = rig.Period.Start.AddDays(-400);
        await TaxTestSupport.RuleAsync(_h, rig, (await TaxTestSupport.SlabAsync(_h, rig.Company, from)).Code);
        var basic = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed"));
        var structure = await rig.StructureAsync(from, (basic.Id, 1, null, null));
        var people = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            people.Add(await EmployeeAsync(rig, structure, basic.Id, 90_000m));
        }

        var run = await CalculatedAsync(rig);
        await ValidateAsync(rig, run);
        var flags = await FlagsAsync(rig, run);
        Assert.All(people, p => Assert.Equal([PayFlags.TaxComponentMissing], Setup(flags, p)));

        // The first step of the repair: the income tax part exists (in no salary yet), and one person is worked out again with fresh data.
        await rig.ComponentAsync("deduction", 9, new { validFrom = PayRunRig.Iso(from), method = "manual", proRataRule = "none", statutoryFlags = new { statutory = true, income_tax = true } });
        await rig.AskAsync(run, "recalculate", new { employmentIds = new[] { people[0] }, freshSnapshot = true, reason = "TEST" });
        await rig.RunJobsAsync();
        await ValidateAsync(rig, run);
        flags = await FlagsAsync(rig, run);
        Assert.All(people, p => Assert.Equal([PayFlags.TaxComponentMissing], Setup(flags, p)));
    }

    // ------------------------------------------------------------------ R-3491 unpaid absence, R-3494 waiting requests

    [Fact]
    public async Task G6_R3491_R3497_FR_HRM_PAY_07_FR_HRM_PAY_11_an_absent_day_in_a_salary_by_attendance_is_right_and_one_in_a_fixed_salary_is_named_and_neither_asks_for_an_approval()
    {
        var rig = await RigAsync();
        var from = rig.Period.Start.AddDays(-400);
        var byAttendance = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "attendance_linked"));
        var full = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed"));
        var right = await EmployeeAsync(rig, await rig.StructureAsync(from, (byAttendance.Id, 1, null, null)), byAttendance.Id, 30_000m);
        var paidInFull = await EmployeeAsync(rig, await rig.StructureAsync(from, (full.Id, 1, null, null)), full.Id, 30_000m);
        var (_, policy) = await _h.ActivePolicyAsync(rig.Hr, rig.Company, "attendance", new Dictionary<string, object>
        {
            ["lateGraceMinutes"] = 10, ["earlyGraceMinutes"] = 10, ["absentBelowMinutes"] = 240, ["breakMode"] = "fixed", ["breakMinutes"] = 60, ["roundingMode"] = "none", ["shiftWindowMinutes"] = 240,
            ["weeklyOffWork"] = "record", ["holidayWork"] = "record", ["absentDays"] = new { unpaid = true, from = PayRunRig.Iso(rig.Period.Start), divisor = 30, kinds = NoPunch },
        }, rig.Period.Start.AddDays(-60), Ct);
        var period = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into hrm.attendance_periods (id, company_id, pay_group_id, pay_period_id, period_start, period_end, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4, $5, $6, 'open', now(), $7, now(), $7)
            """, Ct, period, rig.Company, rig.Group, rig.Period.Id, rig.Period.Start, rig.Period.End, BaselineSeed.SystemUserId);
        foreach (var person in new[] { right, paidInFull })
        {
            foreach (var (day, result) in new[] { (1, "present"), (2, "absent") })
            {
                await _h.ExecAsync("""
                    insert into hrm.attendance_days (id, company_id, employment_id, work_date, day_type, result, worked_minutes, late_minutes, early_minutes, overtime_minutes, explanation, policy_version_id, period_id, processed_at,
                                                     created_at, created_by, updated_at, updated_by)
                    values ($1, $2, $3, $4, 'working', $5, $6, 0, 0, 0, '{}'::jsonb, $7, $9, now(), now(), $8, now(), $8)
                    """, Ct, Guid.CreateVersion7(), rig.Company, person, rig.Period.Start.AddDays(day), result, result == "present" ? 480 : 0, policy, BaselineSeed.SystemUserId, period);
            }
        }

        var run = await CalculatedAsync(rig);
        Assert.True((await ValidateAsync(rig, run)).GetProperty("passed").GetBoolean()); // no approval of a deduction nobody makes
        var flags = await FlagsAsync(rig, run);
        Assert.True(await NetAsync(run, right) < 2_000m); // one day of the month, as it should be
        Assert.Equal(30_000m, await NetAsync(run, paidInFull));
        Assert.Empty(Setup(flags, right));
        Assert.Equal([PayFlags.AbsenceNotDeducted], Setup(flags, paidInFull));
        Assert.DoesNotContain(PayFlags.AbsentDeduction, flags.Values.SelectMany(f => f));
    }

    /// <summary>R-3495a (the re-check of G6) with real calculations: pay entered for the month, and a month wholly on leave, do not make "the main pay is paid in full" true.</summary>
    [Fact]
    public async Task G6_R3495a_FR_HRM_PAY_07_entered_pay_and_a_month_on_unpaid_leave_do_not_decide_what_the_main_pay_is()
    {
        var rig = await RigAsync();
        var from = rig.Period.Start.AddDays(-400);
        var smaller = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed", "calendar_days"));
        var full = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed"));
        var entered = await rig.ComponentAsync("earning", 5, PayRunRig.Version(from, "manual"), oneTime: true);
        var gross = await rig.ComponentAsync("informational", 6, PayRunRig.Version(from, "fixed"));
        var share = await rig.ComponentAsync("earning", 7, PayRunRig.Version(from, "percent_of", "calendar_days", [gross.Id]));
        var phone = await rig.ComponentAsync("earning", 8, PayRunRig.Version(from, "fixed"));
        var seller = await EmployeeAsync(rig, await rig.StructureAsync(from, (smaller.Id, 1, null, null), (entered.Id, 5, null, null)), smaller.Id, 30_000m);
        var pieces = await EmployeeAsync(rig, await rig.StructureAsync(from, (entered.Id, 5, null, null)), entered.Id, 0m);
        var notReduced = await EmployeeAsync(rig, await rig.StructureAsync(from, (full.Id, 1, null, null), (entered.Id, 5, null, null)), full.Id, 30_000m);
        var away = await EmployeeAsync(rig, await rig.StructureAsync(from, (gross.Id, 6, null, null), (share.Id, 7, null, 60m), (phone.Id, 8, 3_000m, null)), gross.Id, 50_000m);
        foreach (var (person, amount) in new[] { (seller, 60_000m), (pieces, 25_000m), (notReduced, 60_000m) })
        {
            var input = await _h.PostAsync(rig.Manager, "/api/hrm/pay-inputs", new { items = new[] { new { employmentId = person, payPeriodId = rig.Period.Id, componentId = entered.Id, amount } } }, Ct);
            Assert.True(input.Status == HttpStatusCode.Created, input.Body);
            await EarlySalaryTests.UnpaidLeaveAsync(_h, rig.Hr, rig.Company, person, rig.Period.Start.AddDays(3), 5);
        }

        await EarlySalaryTests.UnpaidLeaveAsync(_h, rig.Hr, rig.Company, away, rig.Period.Start, rig.Period.End.DayNumber - rig.Period.Start.DayNumber + 1);
        var run = await CalculatedAsync(rig);
        var before = await rig.HashesAsync(run);
        await ValidateAsync(rig, run);
        var flags = await FlagsAsync(rig, run);
        Assert.True(await NetAsync(run, seller) is > 60_000m and < 90_000m); // the salary got smaller, the entered pay did not
        Assert.Equal((25_000m, 90_000m, 3_000m), (await NetAsync(run, pieces), await NetAsync(run, notReduced), await NetAsync(run, away)));
        Assert.Empty(Setup(flags, seller));
        Assert.Empty(Setup(flags, pieces));
        Assert.Empty(Setup(flags, away));
        Assert.Equal([PayFlags.UnpaidLeaveNotDeducted], Setup(flags, notReduced));
        Assert.Equal(before, await rig.HashesAsync(run));
    }

    [Fact]
    public async Task G6_R3494_FR_HRM_ATT_17_FR_XM_26_the_calculation_says_how_many_requests_wait_also_when_the_month_was_closed_before()
    {
        var rig = await RigAsync();
        var from = rig.Period.Start.AddDays(-400);
        var basic = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed"));
        var person = await EmployeeAsync(rig, await rig.StructureAsync(from, (basic.Id, 1, null, null)), basic.Id, 30_000m);
        await OvertimeAsync(rig, person, decided: false);
        var run = await rig.RunAsync();
        Assert.Equal(1, (await rig.AskAsync(run)).GetProperty("lock").GetProperty("waitingRequests").GetInt32());
        await rig.RunJobsAsync();
        var again = (await rig.AskAsync(run, "recalculate", new { reason = "TEST" })).GetProperty("lock");
        Assert.Equal(("AlreadyLocked", 1), (again.GetProperty("outcome").GetString(), again.GetProperty("waitingRequests").GetInt32()));
        await rig.RunJobsAsync();
    }

    [Theory]
    [InlineData("income_tax")]
    [InlineData("contribution")]
    public async Task G6_FR_HRM_PAY_02_a_new_version_marked_tax_or_contribution_but_not_worked_out_by_law_is_refused(string word)
    {
        var rig = await RigAsync();
        var part = await rig.ComponentAsync("deduction", 1, PayRunRig.Version(rig.Period.Start.AddDays(-400), "fixed"));
        var refused = await _h.PostAsync(rig.Manager, $"/api/hrm/pay-components/{part.Id}/versions", Marked(rig.Period.Start, (word, true)), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        Assert.Contains(ComponentRules.FlagNeedsStatutory, refused.Body, StringComparison.Ordinal);
        var good = await _h.PostAsync(rig.Manager, $"/api/hrm/pay-components/{part.Id}/versions", new
        {
            validFrom = PayRunRig.Iso(rig.Period.Start), method = "manual", proRataRule = "none", statutoryFlags = new Dictionary<string, bool> { [word] = true, ["statutory"] = true },
        }, Ct);
        Assert.True(good.Status == HttpStatusCode.Created, good.Body);
    }

    // ------------------------------------------------------------------ A8 a monthly amount in a pay group that is not monthly

    [Fact]
    public async Task G6_FR_HRM_PAY_01_FR_HRM_PAY_20_a_monthly_contribution_amount_stops_the_run_of_a_weekly_pay_group_and_not_that_of_a_monthly_one()
    {
        var rig = await RigAsync();
        var from = rig.Period.Start.AddDays(-400);
        var basic = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed"));
        object Share() => new { validFrom = PayRunRig.Iso(from), method = "manual", proRataRule = "none", statutoryFlags = new { statutory = true, contribution = true } };
        var fixedShare = await rig.ComponentAsync("deduction", 5, Share());
        var rateShare = await rig.ComponentAsync("deduction", 6, Share());
        var structure = await rig.StructureAsync(from, (basic.Id, 1, null, null), (fixedShare.Id, 5, null, null), (rateShare.Id, 6, null, null));
        var tag = Guid.NewGuid().ToString("N")[..6];
        var amount = (await TaxTestSupport.SingleAsync(_h, rig.Company, from, "ceiling", 37_000m)).Code;
        var rate = (await TaxTestSupport.SingleAsync(_h, rig.Company, from, "rate", 0.01m)).Code;
        await SchemeAsync(rig, "test_fixed_" + tag, new { method = "table", table = amount, proRata = "none" }, rate, fixedShare.Code); // one per cent of a month's amount
        await SchemeAsync(rig, "test_rate_" + tag, new { method = "components", include = Taxable }, rate, rateShare.Code);             // one per cent of what is paid

        var monthlyWage = (await TaxTestSupport.SingleAsync(_h, rig.Company, from, "ceiling", 20_000m)).Code;
        var weekly = await WeeklyGroupAsync(rig);
        var week = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and end_date < $2 order by start_date desc limit 1", Ct, weekly, rig.Period.End);
        var monthlyPerson = await EmployeeAsync(rig, structure, basic.Id, 30_000m);
        var weeklyPerson = await EmployeeAsync(rig, structure, basic.Id, 7_000m, group: weekly);
        var byRate = await EmployeeAsync(rig, structure, basic.Id, 7_000m, group: weekly);
        foreach (var (person, schemes) in new[] { (monthlyPerson, new[] { "test_fixed_", "test_rate_" }), (weeklyPerson, ["test_fixed_", "test_rate_"]), (byRate, ["test_rate_"]) })
        {
            foreach (var scheme in schemes)
            {
                var added = await _h.PostAsync(rig.Hr, $"/api/hrm/employments/{person}/statutory-registrations", new { scheme = scheme + tag, isApplicable = true, registrationNo = "TEST-" + Guid.NewGuid().ToString("N")[..8], validFrom = PayRunRig.Iso(from) }, Ct);
                Assert.True(added.Status is HttpStatusCode.Created or HttpStatusCode.OK, added.Body);
            }
        }

        // The month: one per cent of the month's amount, as it should be.
        var month = await CalculatedAsync(rig);
        Assert.True((await ValidateAsync(rig, month)).GetProperty("passed").GetBoolean());
        Assert.DoesNotContain(PayFlags.MonthlyAmountUndivided, (await FlagsAsync(rig, month)).GetValueOrDefault(monthlyPerson) ?? []);

        // The week: the calculation takes the whole month's amount again; the run says so and goes no further. Nobody can accept it.
        var run = await CalculatedAsync(rig, week, weekly);
        Assert.Equal(7_000m - 370m - 70m, await NetAsync(run, weeklyPerson));
        var validated = await ValidateAsync(rig, run);
        Assert.False(validated.GetProperty("passed").GetBoolean());
        Assert.Equal(1, validated.GetProperty("blocking").GetInt32());
        var flags = await FlagsAsync(rig, run);
        Assert.Contains(PayFlags.MonthlyAmountUndivided, flags[weeklyPerson]);
        Assert.DoesNotContain(PayFlags.MonthlyAmountUndivided, flags.GetValueOrDefault(byRate) ?? []); // a rate of the week's pay is right in every pay group
        var manager = await _h.UserAsync(Ct, null, "payroll_manager");
        Assert.Equal(HttpStatusCode.Conflict, (await AcceptAsync(manager, run, PayFlags.MonthlyAmountUndivided, "TEST", weeklyPerson)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(rig.Manager, $"{Runs}/{run}/review", new { }, Ct)).Status);

        // A minimum wage of a month is not compared with the pay of a week either: 7,000 a week is no breach of 20,000 a month.
        await rig.SettingAsync("hrm.pay.minimum_wage_check", "warn");
        await rig.SettingAsync("hrm.pay.minimum_wage_table", monthlyWage);
        await ValidateAsync(rig, run);
        flags = await FlagsAsync(rig, run);
        Assert.Contains(PayFlags.MinimumWageUnknown, flags[byRate]);
        Assert.DoesNotContain(PayFlags.BelowMinimumWage, flags[byRate]);
    }

    // ------------------------------------------------------------------ B30 days without a salary, B37 a structure meant for others

    [Fact]
    public async Task G6_FR_HRM_PAY_05_FR_HRM_PAY_04_days_without_a_salary_and_a_structure_meant_for_others_are_named_and_change_no_amount()
    {
        var rig = await RigAsync();
        var from = rig.Period.Start.AddDays(-400);
        var basic = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed", "calendar_days"));
        var everybody = await rig.StructureAsync(from, (basic.Id, 1, null, null));
        var permanent = await rig.StructureAsync(from, (basic.Id, 1, null, null));
        var version = await _h.ScalarAsync<long>("select row_version from hrm.salary_structures where id = $1", Ct, permanent);
        var ruled = await _h.PutAsync(rig.Manager, $"/api/hrm/salary-structures/{permanent}", new { rowVersion = version, reason = "TEST", assignRule = new { by = "employee_type", employeeTypes = Permanent } }, Ct);
        Assert.True(ruled.Status == HttpStatusCode.OK, ruled.Body);

        var fits = await EmployeeAsync(rig, permanent, basic.Id, 30_000m);
        var other = await EmployeeAsync(rig, permanent, basic.Id, 30_000m, type: "contract");
        var anyone = await EmployeeAsync(rig, everybody, basic.Id, 30_000m, type: "contract");
        var late = await EmployeeAsync(rig, everybody, basic.Id, 30_000m, paidFrom: rig.Period.Start.AddDays(10)); // employed all month, a salary from the eleventh day

        var run = await CalculatedAsync(rig);
        var before = await rig.HashesAsync(run);
        Assert.True((await ValidateAsync(rig, run)).GetProperty("passed").GetBoolean());
        var flags = await FlagsAsync(rig, run);
        Assert.Equal([PayFlags.DaysWithoutSalary], Setup(flags, late));
        Assert.Equal([PayFlags.StructureNotForPerson], Setup(flags, other));
        Assert.Empty(Setup(flags, fits));
        Assert.Empty(Setup(flags, anyone));
        Assert.True(await NetAsync(run, late) < 30_000m);
        Assert.Equal(before, await rig.HashesAsync(run));
    }

    // ------------------------------------------------------------------ B120 unpaid leave taken twice

    [Fact]
    public async Task G6_B120_FR_HRM_PAY_05_FR_HRM_PAY_07_unpaid_leave_taken_by_a_smaller_salary_and_by_a_deduction_is_named_and_the_right_set_up_is_not()
    {
        var rig = await RigAsync();
        var from = rig.Period.Start.AddDays(-400);
        var smaller = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed", "calendar_days"));
        var full = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed"));
        var leaveOfSmaller = await rig.ComponentAsync("deduction", 5, PayRunRig.Version(from, "formula", formula: $"{smaller.Code} / 30 * $unpaid_leave_days"));
        var leaveOfFull = await rig.ComponentAsync("deduction", 5, PayRunRig.Version(from, "formula", formula: $"{full.Code} / 30 * $unpaid_leave_days"));
        var both = await rig.StructureAsync(from, (smaller.Id, 1, null, null), (leaveOfSmaller.Id, 5, null, null));
        var right = await rig.StructureAsync(from, (full.Id, 1, null, null), (leaveOfFull.Id, 5, null, null));
        var twice = await EmployeeAsync(rig, both, smaller.Id, 30_000m);
        var present = await EmployeeAsync(rig, both, smaller.Id, 30_000m);
        var once = await EmployeeAsync(rig, right, full.Id, 30_000m);
        foreach (var person in new[] { twice, once })
        {
            await EarlySalaryTests.UnpaidLeaveAsync(_h, rig.Hr, rig.Company, person, rig.Period.Start.AddDays(3), 3);
        }

        var run = await CalculatedAsync(rig);
        var before = await rig.HashesAsync(run);
        Assert.True((await ValidateAsync(rig, run)).GetProperty("passed").GetBoolean());
        var flags = await FlagsAsync(rig, run);
        Assert.Equal([PayFlags.LeaveTakenTwice], Setup(flags, twice));
        Assert.Empty(Setup(flags, present)); // the set-up is wrong, but it cost this person nothing this month
        Assert.Empty(Setup(flags, once));
        Assert.Equal(27_000m, await NetAsync(run, once));
        Assert.True(await NetAsync(run, twice) < 25_000m); // three days gone from the salary and three more taken off
        Assert.Equal(30_000m, await NetAsync(run, present));
        Assert.Equal(before, await rig.HashesAsync(run));
    }

    // ------------------------------------------------------------------ B27 people in no pay group

    [Fact]
    public async Task G6_FR_HRM_PAY_07_FR_HRM_PAY_38_FR_HRM_PAY_29_people_in_no_pay_group_are_named_before_and_in_the_run_and_in_the_headcount_report_until_somebody_accepts_it()
    {
        var rig = await RigAsync();
        var from = rig.Period.Start.AddDays(-400);
        var basic = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed"));
        var structure = await rig.StructureAsync(from, (basic.Id, 1, null, null));
        await EmployeeAsync(rig, structure, basic.Id, 30_000m);
        Assert.Equal("passed", (await ReadinessAsync(rig)).GetProperty("status").GetString());

        // One with a salary, forgotten; one deliberately not paid here; one who joins after the month; one who left before it.
        var forgotten = await EmployeeAsync(rig, structure, basic.Id, 30_000m);
        var partner = await rig.HireAsync(from);
        var later = await rig.HireAsync(rig.Period.End.AddDays(1));
        var gone = await rig.HireAsync(from);
        await _h.ExecAsync("update hrm.employment_assignments set pay_group_id = null where employment_id = any($1)", Ct, new[] { forgotten, partner, later, gone });
        await _h.ExecAsync("update hrm.employments set separation_date = $2, status = 'separated' where id = $1", Ct, gone, rig.Period.Start.AddDays(-1));

        var item = await ReadinessAsync(rig);
        Assert.Equal("failed", item.GetProperty("status").GetString());
        Assert.Equal(2, item.GetProperty("count").GetInt32());

        var run = await CalculatedAsync(rig);
        var validated = await ValidateAsync(rig, run);
        Assert.True(validated.GetProperty("passed").GetBoolean()); // it stops nobody's pay
        Assert.Equal(2, validated.GetProperty("notInPayGroup").GetInt32());
        Assert.Equal([(forgotten, true), (partner, false)], await OutsideAsync(rig, run));

        // The report that compares the staff with payroll has them, first and as what they are.
        var manager = await _h.UserAsync(Ct, null, "payroll_manager");
        var report = await _h.GetAsync(manager, $"/api/hrm/payroll-reports/headcount_reconciliation?runId={run}", Ct);
        Assert.True(report.Status == HttpStatusCode.OK, report.Body);
        Assert.Equal(3, report.Json.GetProperty("total").GetInt32());
        Assert.Equal(1, report.Json.GetProperty("totals").GetProperty("inRun").GetInt32());
        Assert.Equal(2, report.Json.GetProperty("totals").GetProperty("notInPayGroup").GetInt32());
        Assert.Equal([PayFlags.NotInPayGroup, PayFlags.NotInPayGroup, "calculated"], report.Json.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("status").GetString()));
        var second = await _h.GetAsync(manager, $"/api/hrm/payroll-reports/headcount_reconciliation?runId={run}&offset=1&limit=2", Ct);
        Assert.Equal([PayFlags.NotInPayGroup, "calculated"], second.Json.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("status").GetString()));

        // Accepting it needs the right to accept warnings and a reason, names only people it is said about, and is an override for the exception report.
        Assert.Equal(HttpStatusCode.Forbidden, (await AcceptAsync(rig.Manager, run, PayFlags.NotInPayGroup, "TEST", partner)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await AcceptAsync(manager, run, PayFlags.NotInPayGroup, null, partner)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await AcceptAsync(manager, run, PayFlags.NotInPayGroup, "TEST", later)).Status);
        Assert.Equal(HttpStatusCode.OK, (await AcceptAsync(manager, run, PayFlags.NotInPayGroup, "TEST a partner, paid by the firm", partner)).Status);
        Assert.Equal(1L, await _h.ScalarAsync<long>("""
            select count(*) from aud.security_events where event_type = 'hrm.pay_run.flag_accepted' and details -> 'payload' ->> 'kind' = 'override'
              and details -> 'payload' ->> 'flag' = 'not_in_pay_group' and details -> 'payload' ->> 'employment_id' = $1 and actor = $2
            """, Ct, partner.ToString(), manager.ToString()));
        Assert.Equal([(forgotten, true)], await OutsideAsync(rig, run));

        // Another run of the company asks again until this one is locked; from then on the partner is known.
        var nextPeriod = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, rig.Group, rig.Period.End.AddDays(1));
        var next = await rig.RunAsync(nextPeriod);
        Assert.Contains(partner, (await OutsideAsync(rig, next)).Select(p => p.Person));
        await _h.ExecAsync("update hrm.pay_runs set status = 'locked' where id = $1", Ct, run);
        Assert.Equal([(forgotten, true), (later, false)], (await OutsideAsync(rig, next)).OrderBy(p => p.Person == later).ToList());

        // Put in a pay group and taken out again: that is a new question.
        await _h.ExecAsync("update hrm.employment_assignments set valid_to = $2 where employment_id = $1", Ct, partner, rig.Period.End.AddDays(1));
        await AssignmentAsync(partner, rig.Period.End.AddDays(1), rig.Period.End.AddDays(5), rig.Group);
        Assert.DoesNotContain(partner, (await OutsideAsync(rig, next)).Select(p => p.Person)); // in the group on some days of that month: the run holds them
        await AssignmentAsync(partner, rig.Period.End.AddDays(5), null, null);
        var after = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date > $2 order by start_date offset 1 limit 1", Ct, rig.Group, rig.Period.End);
        Assert.Contains(partner, (await OutsideAsync(rig, await rig.RunAsync(after))).Select(p => p.Person));
    }

    /// <summary>R-3493: somebody who was in the pay group on a part of the month only; a run holds them and pays that part.</summary>
    [Fact]
    public async Task G6_R3493_FR_HRM_PAY_07_FR_HRM_PAY_38_days_in_no_pay_group_are_named_before_and_in_the_run_and_accepted_with_a_reason()
    {
        var rig = await RigAsync();
        var from = rig.Period.Start.AddDays(-400);
        var basic = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed", "calendar_days"));
        var structure = await rig.StructureAsync(from, (basic.Id, 1, null, null));
        var other = await WeeklyGroupAsync(rig);
        var (late, moved, whole) = (await EmployeeAsync(rig, structure, basic.Id, 30_000m), await EmployeeAsync(rig, structure, basic.Id, 30_000m), await EmployeeAsync(rig, structure, basic.Id, 30_000m));
        var twentieth = rig.Period.Start.AddDays(19);
        foreach (var (person, before) in new[] { (late, (Guid?)null), (moved, other) })
        {
            await _h.ExecAsync("update hrm.employment_assignments set valid_to = $2, pay_group_id = $3 where employment_id = $1", Ct, person, twentieth, before);
            await AssignmentAsync(person, twentieth, null, rig.Group);
        }

        var item = await ReadinessAsync(rig);
        Assert.Equal(("failed", 1), (item.GetProperty("status").GetString(), item.GetProperty("count").GetInt32()));
        Assert.Equal(late, item.GetProperty("employees").EnumerateArray().Single().GetProperty("employmentId").GetGuid());

        var run = await CalculatedAsync(rig);
        Assert.True((await ValidateAsync(rig, run)).GetProperty("passed").GetBoolean());
        var flags = await FlagsAsync(rig, run);
        Assert.Equal([PayFlags.DaysWithoutPayGroup], Setup(flags, late));
        Assert.Empty(Setup(flags, moved)); // the other group's run pays the first days
        Assert.Empty(Setup(flags, whole));
        Assert.Empty(await OutsideAsync(rig, run)); // they are in a run, so not among the people no run holds
        Assert.True(await NetAsync(run, late) < 15_000m);
        var manager = await _h.UserAsync(Ct, null, "payroll_manager");
        Assert.Equal(HttpStatusCode.OK, (await AcceptAsync(manager, run, PayFlags.DaysWithoutPayGroup, "TEST paid by hand", late)).Status);
        await ValidateAsync(rig, run);
        Assert.Contains(PayFlags.DaysWithoutPayGroup, (await ItemAsync(rig, run, late)).GetProperty("accepted").EnumerateArray().Select(f => f.GetString()));
    }

    /// <summary>R-3496: accepted for a month, then entered back into a pay group from inside that month and taken out again later: that is a new question too.</summary>
    [Fact]
    public async Task G6_R3496_FR_HRM_PAY_29_a_pay_group_entered_back_into_the_accepted_month_asks_again_afterwards()
    {
        var rig = await RigAsync();
        var from = rig.Period.Start.AddDays(-400);
        var basic = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed"));
        await EmployeeAsync(rig, await rig.StructureAsync(from, (basic.Id, 1, null, null)), basic.Id, 30_000m);
        var partner = await rig.HireAsync(from);
        await _h.ExecAsync("update hrm.employment_assignments set pay_group_id = null where employment_id = $1", Ct, partner);
        var run = await CalculatedAsync(rig);
        Assert.Equal(HttpStatusCode.OK, (await AcceptAsync(await _h.UserAsync(Ct, null, "payroll_manager"), run, PayFlags.NotInPayGroup, "TEST", partner)).Status);
        await _h.ExecAsync("update hrm.pay_runs set status = 'locked' where id = $1", Ct, run);

        var (last, outOf) = (rig.Period.End, rig.Period.End.AddDays(6));
        await _h.ExecAsync("update hrm.employment_assignments set valid_to = $2 where employment_id = $1", Ct, partner, last);
        await AssignmentAsync(partner, last, outOf, rig.Group);
        await AssignmentAsync(partner, outOf, null, null);
        var after = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date > $2 order by start_date offset 1 limit 1", Ct, rig.Group, rig.Period.End);
        Assert.Contains(partner, (await OutsideAsync(rig, await rig.RunAsync(after))).Select(p => p.Person));
    }

    // ------------------------------------------------------------------ helpers

    private async Task<PayRunRig> RigAsync()
    {
        var rig = await PayRunRig.CreateAsync(_h, fx, lanes: 1);
        await rig.SettingAsync("hrm.bank_accounts.requires_approval", false);
        return rig;
    }

    private static object Marked(DateOnly from, params (string Word, bool On)[] words) =>
        new { validFrom = PayRunRig.Iso(from), method = "fixed", proRataRule = "none", statutoryFlags = words.ToDictionary(w => w.Word, w => w.On) };

    private async Task<Guid> EmployeeAsync(PayRunRig rig, Guid structure, Guid basic, decimal amount, string type = "permanent", Guid? group = null, DateOnly? paidFrom = null)
    {
        var from = rig.Period.Start.AddDays(-400);
        var employment = await rig.HireAsync(from, group: group);
        await _h.ExecAsync("update hrm.employments set employee_type = $2 where id = $1", Ct, employment, type);
        await rig.PayAsync(employment, structure, paidFrom ?? from, (basic, amount));
        var change = new { action = "add", paymentMode = "bank_transfer", bankId = _bank, accountTitle = "Salary account", iban = NewIban(), splitKind = "remainder", validFrom = PayRunRig.Iso(from) };
        var added = await _h.PostAsync(rig.Hr, $"/api/hrm/employments/{employment}/bank-accounts", new { changes = new[] { change }, reason = "salary account", duplicates = "review" }, Ct);
        Assert.True(added.Status is HttpStatusCode.OK or HttpStatusCode.Created, added.Body);
        return employment;
    }

    /// <summary>Two hours of overtime at the single rate, asked for and approved as the request and the approval leave the entry.</summary>
    private async Task OvertimeAsync(PayRunRig rig, Guid employment, bool decided = true)
    {
        var id = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into hrm.overtime_entries (id, company_id, employment_id, work_date, day_type, minutes, requested_minutes, rate_multiplier, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4, 'working', 120, 120, 1, 'submitted', now(), $5, now(), $5)
            """, Ct, id, rig.Company, employment, rig.Period.Start.AddDays(2), BaselineSeed.SystemUserId);
        if (!decided)
        {
            return;
        }

        await _h.ExecAsync("update hrm.overtime_entries set status = 'approved', approved_minutes = 120 where id = $1", Ct, id);
    }

    private async Task SchemeAsync(PayRunRig rig, string code, object @base, string rate, string component) =>
        await _h.ActivePolicyAsync(rig.Hr, rig.Company, "contribution_scheme", new
        {
            purpose = "statutory", provincial = false, @base, ceiling = new { method = "none" }, employee = new { method = "rate", rateTable = rate, component }, employer = new { method = "none" },
            rounding = new { unit = 1, mode = "half_up" }, registrationNumberRequired = false,
            eligibility = new { conditions = new[] { new { attribute = "employee_type", @operator = "in", values = Permanent } } },
        }, rig.Today.AddYears(-3), Ct, code);

    private async Task<Guid> WeeklyGroupAsync(PayRunRig rig)
    {
        var made = await _h.PostAsync(rig.Manager, "/api/hrm/pay-groups", new { companyId = rig.Company, code = PayRunRig.Code("PW"), nameI18n = new { en = "Weekly", ur = "ہفتہ وار" }, frequency = "weekly", taxYearStartMonth = 7 }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var id = made.Json.GetProperty("id").GetGuid();
        var taxYear = rig.Period.Start.Month >= 7 ? rig.Period.Start.Year : rig.Period.Start.Year - 1;
        var periods = await _h.PostAsync(rig.Manager, $"/api/hrm/pay-groups/{id}/periods/generate", new { taxYear, weekStartsOn = "monday" }, Ct);
        Assert.True(periods.Status == HttpStatusCode.Created, periods.Body);
        return id;
    }

    private Task AssignmentAsync(Guid employment, DateOnly from, DateOnly? to, Guid? group) => _h.ExecAsync("""
        insert into hrm.employment_assignments select (jsonb_populate_record(a, jsonb_build_object('id', $2::uuid, 'valid_from', $3::date, 'valid_to', $4::date, 'pay_group_id', $5::uuid))).*
        from hrm.employment_assignments a where a.employment_id = $1 order by a.valid_from limit 1
        """, Ct, employment, Guid.CreateVersion7(), from, to, group);

    private static async Task<Guid> CalculatedAsync(PayRunRig rig, Guid? period = null, Guid? group = null)
    {
        var run = await rig.RunAsync(period, group);
        await rig.AskAsync(run);
        await rig.RunJobsAsync();
        var summary = await rig.SummaryAsync(run);
        Assert.True(summary.GetProperty("status").GetString() == "calculated", summary.ToString());
        return run;
    }

    private async Task<JsonElement> ValidateAsync(PayRunRig rig, Guid run)
    {
        var validated = await _h.PostAsync(rig.Manager, $"{Runs}/{run}/validate", null, Ct);
        Assert.True(validated.Status == HttpStatusCode.OK, validated.Body);
        return validated.Json;
    }

    private async Task<JsonElement> AnswerAsync(PayRunRig rig, Guid run)
    {
        var answer = await _h.GetAsync(rig.Manager, $"{Runs}/{run}/flags", Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        return answer.Json;
    }

    private async Task<Dictionary<Guid, List<string>>> FlagsAsync(PayRunRig rig, Guid run) =>
        (await AnswerAsync(rig, run)).GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("employmentId").GetGuid(), i => i.GetProperty("flags").EnumerateArray().Select(f => f.GetString()!).ToList());

    private async Task<JsonElement> ItemAsync(PayRunRig rig, Guid run, Guid employment) =>
        (await AnswerAsync(rig, run)).GetProperty("items").EnumerateArray().Single(i => i.GetProperty("employmentId").GetGuid() == employment);

    private static List<string> Setup(Dictionary<Guid, List<string>> flags, Guid employment) => [.. (flags.GetValueOrDefault(employment) ?? []).Where(f => SetupFlags.Contains(f))];

    private static List<string> Parts(JsonElement item) => [.. item.GetProperty("taxWordParts").EnumerateArray().Select(p => p.GetString()!)];

    private async Task<List<(Guid Person, bool HasSalary)>> OutsideAsync(PayRunRig rig, Guid run)
    {
        var outside = (await AnswerAsync(rig, run)).GetProperty("outside");
        var items = outside.GetProperty("items").EnumerateArray().Select(i => (i.GetProperty("employmentId").GetGuid(), i.GetProperty("hasSalary").GetBoolean())).ToList();
        Assert.Equal(items.Count, outside.GetProperty("total").GetInt32());
        return items;
    }

    private async Task<JsonElement> ReadinessAsync(PayRunRig rig)
    {
        var answer = await _h.GetAsync(await _h.UserAsync(Ct, null, "payroll_officer"), $"/api/hrm/pay-periods/{rig.Period.Id}/readiness", Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        return answer.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("code").GetString() == "pay_groups_assigned");
    }

    private Task<Answer> AcceptAsync(Guid user, Guid run, string flag, string? reason, params Guid[] employments) =>
        _h.PostAsync(user, $"{Runs}/{run}/flags/resolve", new { action = "accept", employmentIds = employments, flag, reason }, Ct);

    private Task<decimal> NetAsync(Guid run, Guid employment) => _h.ScalarAsync<decimal>("select net from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, employment);

    private static string NewIban()
    {
        var bban = "MEZN" + string.Concat(Enumerable.Range(0, 16).Select(_ => (char)('0' + Random.Shared.Next(10))));
        var digits = string.Concat((bban + "PK00").Select(ch => char.IsAsciiDigit(ch) ? ch.ToString() : (ch - 'A' + 10).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var check = 98 - (int)(System.Numerics.BigInteger.Parse(digits, System.Globalization.CultureInfo.InvariantCulture) % 97);
        return $"PK{check:00}{bban}";
    }
}
