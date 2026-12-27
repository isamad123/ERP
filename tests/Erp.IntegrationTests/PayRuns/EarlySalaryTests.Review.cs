using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Payments;
using Erp.IntegrationTests.Payslips;
using Erp.IntegrationTests.Settlements;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Npgsql;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>The findings of review S1.82 part a (docs/reviews/S1.82-review.md; rulings R-2170 to R-2178), each with the case that failed before its fix. Every number is FICTIONAL and for tests only (AS-4).</summary>
public sealed partial class EarlySalaryTests
{
    // ------------------------------------------------------------------ H1, L5: nothing left to pay, and the month closes

    [Fact]
    [Trait("Requirement", "FR-HRM-PAY-14")]
    public async Task R_2170_FR_XM_27_an_early_run_with_nothing_left_to_pay_after_a_reversal_is_paid_and_the_month_can_close()
    {
        var p = await PaymentRig.CreateAsync(_h, fx, thisMonth: true);
        await p.Rig.SettingAsync("hrm.pay.journal_required", false);
        var one = await p.EmployeeAsync(60_000m, p.Offline("cash"));
        var two = await p.EmployeeAsync(40_000m, p.Bank_(1, "remainder"));
        var three = await p.EmployeeAsync(30_000m, p.Bank_(1, "remainder"));
        var parts = await PartsAsync(p.Rig);
        await SwitchAsync(p.Rig.Group, on: true);
        var (period, release) = (p.Rig.Period, p.Rig.Today);

        // One person only, reversed before payment: nothing is left to pay, so the run is paid in the reversal's own transaction (it said "nothing to pay" and could never close).
        var alone = await CreatedAsync(p.Rig, period.Id, release, parts, employmentIds: [one], share: 100m);
        await CalculatedAsync(p.Rig, alone);
        await LockAsync(p.Rig, alone);

        // Decided at 01:00 in Karachi, which is still the day before in UTC: the ledger carries the company's day (review L5).
        var asked = await AskReversalAsync(alone, one);
        On(release.AddDays(1), hour: 1);
        await ApproveAsync(await _h.UserAsync(Ct, null, "payroll_manager"), asked);
        Assert.Equal("paid", await StatusAsync(alone));
        Assert.Equal(PayRunRig.Iso(release.AddDays(1)), await _h.ScalarAsync<string>("""
            select to_char(t.txn_date, 'YYYY-MM-DD') from hrm.early_salary_transactions t join hrm.early_salary_releases r on r.id = t.release_id where r.pay_run_id = $1 and t.kind = 'reversed'
            """, Ct, alone));

        // The mixed case: one is paid, the other's payment failed and is then reversed. Nothing marks a payment line any more, yet the run is paid.
        var mixed = await CreatedAsync(p.Rig, period.Id, p.Rig.Today, parts, employmentIds: [two, three], share: 50m);
        await CalculatedAsync(p.Rig, mixed);
        await LockAsync(p.Rig, mixed);
        await MarkAsync(p, mixed, new() { [two] = "paid", [three] = "failed" });
        Assert.Equal("locked", await StatusAsync(mixed));
        await ReverseAsync(mixed, three);
        Assert.Equal("paid", await StatusAsync(mixed));

        // Month end: 60,000 whole, 40,000 − 20,000, 30,000 whole; paid; both early runs close, then the regular run closes the pay period.
        AfterMonth(period);
        var regular = await p.Rig.RunAsync();
        await CalculatedAsync(p.Rig, regular);
        Assert.Equal((60_000m, 20_000m, 30_000m), (await p.NetAsync(regular, one), await p.NetAsync(regular, two), await p.NetAsync(regular, three)));
        await LockAsync(p.Rig, regular);
        await MarkAsync(p, regular, new() { [one] = "paid", [two] = "paid", [three] = "paid" });
        var officer = await _h.UserAsync(Ct, null, "payroll_officer");
        foreach (var run in new[] { alone, mixed, regular })
        {
            var closed = await _h.PostAsync(officer, $"{Runs}/{run}/close", null, Ct);
            Assert.True(closed.Status == HttpStatusCode.OK, closed.Body);
        }

        Assert.Equal("closed", await _h.ScalarAsync<string>("select status from hrm.pay_periods where id = $1", Ct, period.Id));
    }

    // ------------------------------------------------------------------ M1: a write-off for less than is owed

    [Fact]
    [Trait("Requirement", "FR-XM-29")]
    public async Task R_2174_FR_XM_32_a_write_off_asked_for_a_small_rest_is_refused_when_the_balance_grew_again_before_its_approval()
    {
        var rig = await SettlementRig.CreateAsync(_h, fx);
        await rig.SettlementPolicyAsync();
        await rig.GratuityPolicyAsync(grantsNone: true);
        var month = new DateOnly(rig.Today.Year, rig.Today.Month, 1);
        var period = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, rig.O.PayGroup, month);
        var days = DateTime.DaysInMonth(month.Year, month.Month);
        var whole = 2_000m * days;
        var (employee, _) = await rig.HireAsync(month.AddYears(-1), whole);
        var parts = await PartsAsync(rig.Company, rig.Hr);
        await SwitchAsync(rig.O.PayGroup, on: true);
        var early = await CreatedAsync(rig.Hr, rig.O.PayGroup, period, rig.Today, parts, employee, 100m);
        await rig.CalculateRunAsync(early);
        Assert.True((await rig.LockRunAsync(early)).Status == HttpStatusCode.OK);

        // Three unpaid days: the month takes 2,000 x (days − 3) off, 6,000 is left. The person leaves in the next month and cannot repay.
        await UnpaidLeaveAsync(rig.Hr, rig.Company, employee, rig.Today.AddDays(1), 3);
        On(month.AddMonths(1).AddDays(2));
        var made = await _h.PostAsync(rig.Hr, Runs, new { payGroupId = rig.O.PayGroup, payPeriodId = period }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var regular = made.Json.GetProperty("id").GetGuid();
        await rig.CalculateRunAsync(regular);
        Assert.True((await rig.LockRunAsync(regular)).Status == HttpStatusCode.OK);
        Assert.Equal(6_000m, await BalanceAsync(early));
        var separation = await rig.SeparationAsync(employee, "retirement", month.AddMonths(1), 0, month.AddMonths(1).AddDays(1), completed: true);
        var id = await rig.OpenAsync(separation);
        await rig.CalculateAsync(id);
        var item = SettlementRig.Item(await rig.DetailAsync(id), "early_salary");
        Assert.Equal(HttpStatusCode.Accepted, (await rig.ResolveAsync(id, item, "written_off", "Cannot repay", user: rig.Approver)).Status);
        Assert.Equal(6_000m, await _h.ScalarAsync<decimal>("select amount from hrm.final_settlement_items where id = $1", Ct, item));

        // The month's run is reopened before payment: what it took off is owed again. The approval of 6,000 does not forgive the whole month.
        var (maker, checker) = (await _h.UserAsync(Ct, null, "payroll_manager"), await _h.UserAsync(Ct, null, "payroll_manager"));
        var reopen = await _h.PostAsync(maker, $"{Runs}/{regular}/reopen", new { reason = "Overtime was wrong" }, Ct);
        Assert.True(reopen.Status == HttpStatusCode.Accepted, reopen.Body);
        await ApproveAsync(checker, reopen);
        Assert.Equal(whole, await BalanceAsync(early));
        var refused = await rig.DecideAsync("hrm.settlement_writeoff", item, checker);
        Assert.Equal((HttpStatusCode.BadRequest, "errors.hrm.settlement.writeoff_grew"), (refused.Status, refused.Json.GetProperty("title").GetString()));
        Assert.Equal((whole, "pending"), (await BalanceAsync(early), await _h.ScalarAsync<string>("select status from hrm.final_settlement_items where id = $1", Ct, item)));

        // Rejected, the item is open; asked again, it carries the right amount, and that one may be approved.
        Assert.Equal(HttpStatusCode.OK, (await rig.DecideAsync("hrm.settlement_writeoff", item, checker, "reject")).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await rig.ResolveAsync(id, item, "written_off", "Cannot repay", user: rig.Approver)).Status);
        Assert.Equal(whole, await _h.ScalarAsync<decimal>("select amount from hrm.final_settlement_items where id = $1", Ct, item));
        var decided = await rig.DecideAsync("hrm.settlement_writeoff", item, checker);
        Assert.True(decided.Status == HttpStatusCode.OK, decided.Body);
        Assert.Equal(0m, await BalanceAsync(early));
    }

    // ------------------------------------------------------------------ M2: another pay group, the same days

    [Fact]
    public async Task R_2171_a_person_moved_to_another_pay_group_is_not_paid_early_twice_and_that_months_run_takes_the_first_payment_off_whole()
    {
        var p = await PaymentRig.CreateAsync(_h, fx, thisMonth: true);
        var one = await p.EmployeeAsync(60_000m, p.Offline("cash"));
        var two = await p.EmployeeAsync(40_000m, p.Offline("cash"));
        var three = await p.EmployeeAsync(30_000m, p.Offline("cash"));
        var parts = await PartsAsync(p.Rig);
        await SwitchAsync(p.Rig.Group, on: true);
        await p.Rig.SettingAsync("hrm.loan.recovery_cap_percent", 5); // a carried debt would be held back by it; pay already received is not
        var month = p.Rig.Period;
        var first = await CreatedAsync(p.Rig, month.Id, p.Rig.Today, parts, employmentIds: [one], share: 50m);
        await CalculatedAsync(p.Rig, first);
        await LockAsync(p.Rig, first);
        var waiting = await CreatedAsync(p.Rig, month.Id, p.Rig.Today, parts, employmentIds: [two], share: 50m);
        await CalculatedAsync(p.Rig, waiting);
        await ApprovedAsync(p.Rig, waiting);

        // Pay group B of the same company has a period row of its own for the same month. The three people are moved into it from the month's first day (as S1.20's transfer leaves them).
        var other = await OtherGroupAsync(p.Rig, null);
        foreach (var person in new[] { one, two, three })
        {
            await MoveAsync(person, other.Group);
        }

        // A second early payment of the same month is refused by the service, and by the database for any login.
        var second = await _h.PostAsync(p.Rig.Manager, Runs, EarlyBody(other.Group, other.Month, p.Rig.Today, parts, one, 50m), Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.pay.early.already_released"), (second.Status, second.Json.GetProperty("title").GetString()));
        var third = await CreatedAsync(p.Rig.Manager, other.Group, other.Month, p.Rig.Today, parts, three, 50m);
        foreach (var login in Logins)
        {
            await RefusedAsync(login, ["ex_early_salary_releases_employment_id_period"], """
                insert into hrm.early_salary_releases (id, company_id, employment_id, pay_run_id, pay_period_id, period_start, period_end, release_date, share_percent, payment_component_id, recovery_component_id,
                    currency_code, status, created_at, created_by, updated_at, updated_by, row_version)
                select $1, company_id, $2, pay_run_id, pay_period_id, period_start, period_end, release_date, share_percent, payment_component_id, recovery_component_id, currency_code, 'reserved', now(), created_by,
                    now(), created_by, 1 from hrm.early_salary_releases where pay_run_id = $3
                """, Guid.CreateVersion7(), one, third);
        }

        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(p.Rig.Manager, $"{Runs}/{third}/cancel", new { reason = "not now" }, Ct)).Status);

        // B's month: 60,000 − 30,000 already paid by A, whole and without the 5% cap, as pay of this month and not as an old debt.
        AfterMonth(month);
        var regular = await RegularAsync(p.Rig, other.Group, other.Month);
        Assert.Equal((60_000m, 30_000m, 30_000m), await FiguresAsync(regular, one));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_result_lines l join hrm.pay_results r on r.id = l.result_id where r.pay_run_id = $1 and l.period_start is not null", Ct, regular));
        await LockAsync(p.Rig, regular);
        Assert.Equal(0m, await BalanceAsync(first));

        // The early run of A that was approved before the move is refused at its lock: B already paid the person for these days.
        var late = await _h.PostAsync(p.Rig.Manager, $"{Runs}/{waiting}/lock", null, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.pay.early.period_final"), (late.Status, late.Json.GetProperty("title").GetString()));
    }

    [Fact]
    public async Task R_2171_R_2172_a_balance_the_run_cannot_take_off_is_a_visible_warning_and_never_silent()
    {
        var p = await PaymentRig.CreateAsync(_h, fx, thisMonth: true);
        var one = await p.EmployeeAsync(60_000m, p.Offline("cash"));
        var two = await p.EmployeeAsync(40_000m, p.Offline("cash"));
        var parts = await PartsAsync(p.Rig);
        await SwitchAsync(p.Rig.Group, on: true);
        var early = await CreatedAsync(p.Rig, p.Rig.Period.Id, p.Rig.Today, parts, employmentIds: [one, two], share: 50m);
        await CalculatedAsync(p.Rig, early);
        await LockAsync(p.Rig, early);

        // The next month is calculated before this one is final: the early payment is this month's to take off, not an old debt of the next one (review L3), and the run says why it is left out.
        var later = await LaterPeriodAsync(p.Rig);
        AfterMonth(later);
        var next = await p.Rig.RunAsync(later.Id);
        await CalculatedAsync(p.Rig, next);
        Assert.Equal((60_000m, 0m, 60_000m), await FiguresAsync(next, one));
        Assert.Contains("early_month_open", await FlagsAsync(p.Rig, next, one));

        // A pay group in another currency: the balance is left open and shown (review M2).
        var other = await OtherGroupAsync(p.Rig, "USD");
        await _h.ExecAsync("update hrm.compensation_assignments set currency_code = 'USD' where employment_id = $1", Ct, two);
        await MoveAsync(two, other.Group);
        var abroad = await RegularAsync(p.Rig, other.Group, other.Month);
        Assert.Equal((40_000m, 0m, 40_000m), await FiguresAsync(abroad, two));
        Assert.Contains("early_other_currency", await FlagsAsync(p.Rig, abroad, two));
        Assert.Equal(50_000m, await BalanceAsync(early));
    }

    // ------------------------------------------------------------------ M3: which month, which day

    [Fact]
    public async Task R_2173_only_a_month_that_has_begun_is_paid_early_on_a_day_from_today_to_its_last_day()
    {
        var p = await PaymentRig.CreateAsync(_h, fx, thisMonth: true);
        var employee = await p.EmployeeAsync(60_000m, p.Offline("cash"));
        var parts = await PartsAsync(p.Rig);
        await SwitchAsync(p.Rig.Group, on: true);
        var month = p.Rig.Period;
        var later = await LaterPeriodAsync(p.Rig);
        async Task<string> TryAsync(Guid period, DateOnly release)
        {
            var answer = await CreateAsync(p.Rig, period, release, parts, employmentIds: [employee], share: 100m);
            return answer.Status == HttpStatusCode.Created ? "made" : answer.Body;
        }

        Assert.Contains("errors.hrm.pay.early.period_not_begun", await TryAsync(later.Id, later.Start.AddDays(5)), StringComparison.Ordinal);
        Assert.Contains("errors.hrm.pay.early.release_date", await TryAsync(month.Id, p.Rig.Today.AddDays(-1)), StringComparison.Ordinal);
        Assert.Contains("errors.hrm.pay.early.release_date", await TryAsync(month.Id, month.End.AddDays(1)), StringComparison.Ordinal);

        // 23:30 UTC on the last day before the next month is already its first day in Karachi: the company's calendar decides.
        On(later.Start, hour: 1);
        Assert.Contains("errors.hrm.pay.early.release_date", await TryAsync(month.Id, month.End), StringComparison.Ordinal); // a month that ended is paid by its regular run
        Assert.Equal("made", await TryAsync(later.Id, later.End)); // the last day is allowed
    }

    // ------------------------------------------------------------------ M4, L2: the slips

    [Fact]
    [Trait("Requirement", "FR-HRM-PAY-28")]
    public async Task R_2178_CR_201_the_month_end_slip_shows_what_was_already_paid_and_what_is_carried_and_an_early_slip_without_the_projection_gives_nothing_away()
    {
        var r = await PayslipRig.CreateAsync(_h, fx, lockRun: false, thisMonth: true);
        var rig = r.Pay.Rig;
        var parts = await PartsAsync(rig);
        await SwitchAsync(rig.Group, on: true);
        await rig.SettingAsync("hrm.pay.early_slip_show_provisional_tax", false);
        var days = rig.Period.End.DayNumber - rig.Period.Start.DayNumber + 1;
        var basic = 2_000m * days;
        var person = await r.Pay.EmployeeAsync(basic, r.Pay.Offline("cash"));
        var user = await r.LinkAsync(person);

        // The setting is off: 80% of the projected month is paid; the slip says how much, when and that it is provisional, and nothing the projection could be worked out from (review L2).
        var early = await CreatedAsync(rig, rig.Period.Id, rig.Today, parts, employmentIds: [r.A], share: 80m);
        var whole = await CreatedAsync(rig, rig.Period.Id, rig.Today, parts, employmentIds: [person], share: 100m);
        foreach (var run in new[] { early, whole })
        {
            await CalculatedAsync(rig, run);
            await LockAsync(rig, run);
        }

        var (view, text) = await SlipAsync(r, early, r.A, r.UserA);
        var section = view.GetProperty("earlySalary");
        Assert.Equal((40_000m, PayRunRig.Iso(rig.Today)), (section.GetProperty("amount").GetDecimal(), section.GetProperty("releaseDate").GetString()));
        Assert.All(["projectedGross", "projectedDeductions", "projectedNet", "projectedFrom", "assumedDays"], name => Assert.Equal(JsonValueKind.Null, section.GetProperty(name).ValueKind));
        Assert.Contains("Early payment, provisional", text, StringComparison.Ordinal);
        Assert.Contains("40,000.00", text, StringComparison.Ordinal);
        Assert.DoesNotContain("50,000", text, StringComparison.Ordinal); // the projected gross and net
        // Nor the share, which gives the net away. The run's number and the names the test's own data makes up ("t" and six digits) are left out: they may hold any digits (R-2885).
        var words = System.Text.RegularExpressions.Regex.Replace(text.Replace(view.GetProperty("runNo").GetString()!, string.Empty, StringComparison.Ordinal), @"\bt[0-9]{6}\b", string.Empty);
        Assert.DoesNotContain("80", words, StringComparison.Ordinal);
        Assert.DoesNotContain("Projected", text, StringComparison.Ordinal);

        // Month end after three unpaid days: 2,000 x (days − 3) taken off, 6,000 carried; the shipped slip says both (review M4). Somebody never paid early sees no such lines.
        await UnpaidLeaveAsync(rig, person, rig.Today.AddDays(1), 3);
        AfterMonth(rig.Period);
        var regular = await r.CalculatedRunAsync();
        await LockAsync(rig, regular);
        var (_, month) = await SlipAsync(r, regular, person, user);
        Assert.Contains("Already paid early", month, StringComparison.Ordinal);
        Assert.True(month.Contains("Still to be taken off in later months", StringComparison.Ordinal), month);
        Assert.Contains((basic - 6_000m).ToString("N2", System.Globalization.CultureInfo.InvariantCulture), month, StringComparison.Ordinal);
        Assert.Contains("6,000.00", month, StringComparison.Ordinal);
        var (_, plain) = await SlipAsync(r, regular, r.B, r.UserB, generate: false);
        Assert.DoesNotContain("Already paid early", plain, StringComparison.Ordinal);

        // The shipped Urdu template says the same.
        var urdu = await _h.ScalarAsync<string>("""
            select v.body from doc.templates t join doc.template_versions v on v.id = t.active_version_id where t.code = 'payslip' and t.language = 'ur' and t.company_id is null
            """, Ct);
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        await _h.AssignAsync(admin, await _h.RoleAsync(Ct, ["doc.templates.read", "doc.templates.create", "doc.templates.update", "doc.templates.generate_salary", "hrm.pay_results.read"], [("*", "all")], [("*", "class:salary", "editable")]), null, rig.Today.AddDays(-1), null, Ct);
        async Task<string> PreviewAsync(decimal taken, decimal carried)
        {
            var sample = new
            {
                slip = new { currency = "PKR", gross = 1, deductions = 0, net = 1, paid_days = 30, show_employer_cost = false }, ytd = new { gross = 1, deductions = 0, net = 1, periods = 1, taxable_income = 0, tax = 0 },
                period = new { start_date = "2026-11-01", end_date = "2026-11-30", payment_date = "2026-11-30", run_no = "R", tax_year = 2026, no = 5 }, employee = new { full_name = "Test", employee_no = "E1", designation = "D", unit = "U" }, company = new { name = "C" },
                earnings = Array.Empty<object>(), deductions = Array.Empty<object>(), employer = Array.Empty<object>(), others = Array.Empty<object>(),
                early = new { already_paid = taken, carried_forward = carried }, early_carried = new[] { new { period_start = "2026-11-01", balance = taken + carried, taken, carried_forward = carried } },
            };
            var shown = await _h.PostAsync(admin, "/api/doc/templates/preview", new { body = urdu, outputFormat = "html", language = "ur", entityType = "hrm.pay_results", companyId = rig.Company, sampleData = sample }, Ct);
            Assert.True(shown.Status == HttpStatusCode.OK, shown.Body);
            return shown.Json.GetProperty("html").GetString()!;
        }

        var html = await PreviewAsync(54_000m, 6_000m);
        Assert.Contains("پہلے ہی قبل از وقت ادا شدہ", html, StringComparison.Ordinal);
        Assert.Contains("54,000.00", html, StringComparison.Ordinal);
        Assert.Contains("اگلے مہینوں میں منہا ہونا باقی", html, StringComparison.Ordinal);
        Assert.Contains("6,000.00", html, StringComparison.Ordinal);
        Assert.DoesNotContain("پہلے ہی قبل از وقت ادا شدہ", await PreviewAsync(0m, 0m), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ L1, L7: two actions at once, and a reversed regular result

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task R_2176_FR_XM_27_a_reversal_that_meets_the_month_end_lock_is_answered_in_words_and_a_reversed_month_is_corrected_once(bool lockFirst, bool atPeriod)
    {
        var p = await PaymentRig.CreateAsync(_h, fx, thisMonth: true);
        var people = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            people.Add(await p.EmployeeAsync(60_000m, p.Offline("cash")));
        }

        var parts = await PartsAsync(p.Rig);
        await SwitchAsync(p.Rig.Group, on: true);
        var early = await CreatedAsync(p.Rig, p.Rig.Period.Id, p.Rig.Today, parts, employmentIds: [.. people], share: 50m);
        await CalculatedAsync(p.Rig, early);
        await LockAsync(p.Rig, early);
        AfterMonth(p.Rig.Period);
        var regular = await p.Rig.RunAsync();
        await CalculatedAsync(p.Rig, regular);
        await ApprovedAsync(p.Rig, regular);
        var asked = await AskReversalAsync(early, people[0]);
        var approver = await _h.UserAsync(Ct, null, "payroll_manager");

        // The test holds the person's release, where both write their ledger entry: the first one stands there past all its checks when the second one arrives. Then both go on. The first wins, the
        // second is refused with its reason (before the fix: a database error, answered as a server error). Or it holds the month itself, as a third action on it does: both wait there and neither
        // holds what the other needs next (review N5; before the fix: a deadlock).
        Task<Answer>? reversing = null;
        Task<Answer>? locking = null;
        await using (var gate = await _h.OwnerAsync(null, Ct))
        {
            await using var hold = await gate.BeginTransactionAsync(Ct);
            await AccessHarness.ExecAsync(gate, atPeriod ? "select 1 from hrm.pay_periods where id = (select pay_period_id from hrm.pay_runs where id = $1) for update"
                : "select 1 from hrm.early_salary_releases where pay_run_id = $1 for update", Ct, early);
            foreach (var step in new[] { 1, 2 })
            {
                if (lockFirst == (step == 1))
                {
                    locking = _h.PostAsync(p.Rig.Manager, $"{Runs}/{regular}/lock", null, Ct);
                }
                else
                {
                    reversing = _h.PostAsync(approver, $"/api/iam/maker-checker-requests/{asked.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "Agreed" }, Ct);
                }

                await WaitersAsync(step);
            }

            await hold.RollbackAsync(Ct);
        }

        var (reversal, locked) = (await reversing!, await locking!);
        if (lockFirst)
        {
            Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
            Assert.Equal((HttpStatusCode.BadRequest, "errors.hrm.pay.early.recovered"), (reversal.Status, reversal.Json.GetProperty("title").GetString()));
        }
        else
        {
            Assert.True(reversal.Status == HttpStatusCode.OK, reversal.Body);
            Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.pay.early.release_changed"), (locked.Status, locked.Json.GetProperty("title").GetString()));
            await p.Rig.AskAsync(regular, "recalculate", new { freshSnapshot = true, acceptOpenItems = true });
            await p.Rig.RunJobsAsync();
            await LockAsync(p.Rig, regular);
        }

        Assert.Equal(0m, await BalanceAsync(early));

        // A month's result reversed before payment gives the early payment back, and its correction run takes it off again, once (review L7).
        await ReverseAsync(regular, people[1]);
        Assert.Equal(30_000m, await BalanceAsync(early));
        var made = await _h.PostAsync(p.Rig.Manager, Runs, new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id, kind = "correction" }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var correction = made.Json.GetProperty("id").GetGuid();
        await CalculatedAsync(p.Rig, correction);
        Assert.Equal((60_000m, 30_000m, 30_000m), await FiguresAsync(correction, people[1]));
        await LockAsync(p.Rig, correction);
        Assert.Equal(0m, await BalanceAsync(early));
        Assert.Equal("30000.0000,30000.0000,-30000.0000,-30000.0000", await _h.ScalarAsync<string>("""
            select string_agg(t.amount::text, ',' order by t.amount desc) from hrm.early_salary_transactions t join hrm.early_salary_releases r on r.id = t.release_id where r.pay_run_id = $1 and r.employment_id = $2
            """, Ct, early, people[1]));
    }

    // ------------------------------------------------------------------ L7: a loan and a carried amount share one cap

    [Fact]
    public async Task R_2097_a_loan_installment_and_a_carried_early_payment_share_one_cap_and_the_loan_comes_first()
    {
        var p = await PaymentRig.CreateAsync(_h, fx, thisMonth: true);
        var month = p.Rig.Period;
        var days = month.End.DayNumber - month.Start.DayNumber + 1;
        var basic = 2_000m * days;
        var employee = await p.EmployeeAsync(basic, p.Offline("cash"));
        var parts = await PartsAsync(p.Rig);
        await SwitchAsync(p.Rig.Group, on: true);
        var early = await CreatedAsync(p.Rig, month.Id, p.Rig.Today, parts, employmentIds: [employee], share: 100m);
        await CalculatedAsync(p.Rig, early);
        await LockAsync(p.Rig, early);
        await UnpaidLeaveAsync(p.Rig, employee, p.Rig.Today.AddDays(1), 3);
        AfterMonth(month);
        var regular = await p.Rig.RunAsync(month.Id);
        await CalculatedAsync(p.Rig, regular);
        await LockAsync(p.Rig, regular);
        Assert.Equal(6_000m, await BalanceAsync(early));

        // The next month: 10% of the gross is the most for both; the loan takes 5,000 first, the early payment what is left of the cap.
        await p.Rig.SettingAsync("hrm.loan.recovery_cap_percent", 10);
        var later = await LaterPeriodAsync(p.Rig);
        AfterMonth(later);
        await LoanAsync(p.Rig, employee, later, 5_000m);
        var next = await p.Rig.RunAsync(later.Id);
        await CalculatedAsync(p.Rig, next);
        var cap = basic * 0.10m;
        Assert.Equal((basic, cap, basic - cap), await FiguresAsync(next, employee));
        Assert.Equal(cap - 5_000m, await _h.ScalarAsync<decimal>("""
            select l.amount from hrm.pay_result_lines l join hrm.pay_results r on r.id = l.result_id where r.pay_run_id = $1 and l.component_id = $2
            """, Ct, next, parts.Recovery));
        await LockAsync(p.Rig, next);
        Assert.Equal(6_000m - (cap - 5_000m), await BalanceAsync(early));
    }

    // ------------------------------------------------------------------ with S1.75b: a salary agreed in another currency

    [Fact]
    [Trait("Requirement", "FR-HRM-PAY-37")]
    public async Task R_2064_R_2065_a_salary_agreed_in_another_currency_is_paid_early_at_the_approved_rate_which_the_early_run_does_not_fix()
    {
        var p = await PaymentRig.CreateAsync(_h, fx, thisMonth: true);
        var (rig, month) = (p.Rig, p.Rig.Period);
        var own = await _h.ScalarAsync<string>("select currency_code::text from hrm.pay_groups where id = $1", Ct, rig.Group);
        var foreign = await _h.ScalarAsync<string>("select code::text from ref.currencies where code <> $1 order by code limit 1", Ct, own);
        var from = month.Start.AddDays(-90);
        var component = await rig.ComponentAsync("earning", 1, new { validFrom = PayRunRig.Iso(from), method = "fixed", proRataRule = "calendar_days", statutoryFlags = new { } }); // in no statutory base (R-2066)
        var structure = await _h.PostAsync(rig.Manager, "/api/hrm/salary-structures", new { companyId = rig.Company, code = PayRunRig.Code("S"), nameI18n = new { en = "Foreign pay", ur = "غیر ملکی تنخواہ" } }, Ct);
        var structureId = structure.Json.GetProperty("id").GetGuid();
        var set = await _h.PutAsync(rig.Manager, $"/api/hrm/salary-structures/{structureId}", new
        {
            rowVersion = structure.Json.GetProperty("rowVersion").GetInt64(),
            components = new { validFrom = PayRunRig.Iso(from), items = new[] { new { componentId = component.Id, evaluationOrder = 1, isMandatory = false, currencyCode = foreign } } },
        }, Ct);
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        var employee = await rig.HireAsync(from);
        await rig.PayAsync(employee, structureId, from, (component.Id, 1_000m));
        await CashAsync(rig, employee, from);
        var parts = await PartsAsync(rig);
        await SwitchAsync(rig.Group, on: true);

        // No approved rate: nobody is paid early on a guess.
        var early = await CreatedAsync(rig, month.Id, rig.Today, parts, employmentIds: [employee], share: 50m);
        await rig.AskAsync(early);
        await rig.RunJobsAsync();
        Assert.Contains("errors.hrm.pay.calc.currency_rate_missing", (await rig.SummaryAsync(early)).GetRawText(), StringComparison.Ordinal);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_results where pay_run_id = $1", Ct, early));

        // 1,000.00 x 2.5 = 2,500.00, half of it early. A corrected rate asks for a new calculation: 1,000.00 x 2.6 = 2,600.00, half is 1,300.00.
        await RateAsync(2.5m);
        await AgainAsync(early);
        Assert.Equal(1_250m, await p.NetAsync(early, employee));
        await RateAsync(2.6m);
        var validated = await _h.PostAsync(rig.Manager, $"{Runs}/{early}/validate", null, Ct);
        Assert.False(validated.Json.GetProperty("passed").GetBoolean(), validated.Body);
        Assert.Contains("exchange_rate_changed", await FlagsAsync(rig, early, employee));
        await AgainAsync(early);
        Assert.Equal(1_300m, await p.NetAsync(early, employee));
        await LockAsync(rig, early);

        // The early payment is provisional, so the month's rate may still be corrected: 2,700.00, less the 1,300.00 already paid. The regular run fixes it.
        await RateAsync(2.7m);
        AfterMonth(month);
        var regular = await rig.RunAsync(month.Id);
        await CalculatedAsync(rig, regular);
        Assert.Equal((2_700m, 1_300m, 1_400m), await FiguresAsync(regular, employee));
        await LockAsync(rig, regular);
        Assert.Equal(0m, await BalanceAsync(early));
        await RefusedAsync(Logins[0], ["ck_pay_period_rates_rules"], "update hrm.pay_period_rates set superseded_at = now() where pay_period_id = $1 and superseded_at is null", month.Id);

        async Task RateAsync(decimal rate)
        {
            string[] rights = ["hrm.pay_period_rates.read", "hrm.pay_period_rates.manage", "hrm.pay_period_rates.approve"];
            var role = await _h.RoleAsync(Ct, rights, [("*", "all")]);
            var (maker, checker) = (await _h.UserAsync(Ct), await _h.UserAsync(Ct));
            foreach (var user in new[] { maker, checker })
            {
                await _h.AssignAsync(user, role, null, rig.Today.AddDays(-1), null, Ct);
            }

            var asked = await _h.PostAsync(maker, $"/api/hrm/pay-periods/{month.Id}/rates", new { fromCurrency = foreign, rate, rateDate = PayRunRig.Iso(rig.Today), source = "TEST rate sheet", reason = "TEST" }, Ct);
            Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
            await ApproveAsync(checker, asked);
        }

        async Task AgainAsync(Guid run)
        {
            await rig.AskAsync(run, "recalculate", new { acceptOpenItems = true, freshSnapshot = true });
            await rig.RunJobsAsync();
        }
    }

    // ------------------------------------------------------------------ question 4: comparisons are made before "already paid"

    [Fact]
    [Trait("Requirement", "FR-HRM-PAY-11")]
    [Trait("Requirement", "FR-HRM-PAY-13")]
    [Trait("Requirement", "FR-HRM-WSP-33")]
    public async Task R_2177_an_early_payment_alone_raises_no_variance_warning_no_second_approver_and_does_not_lower_the_executive_pay_figure()
    {
        var p = await PaymentRig.CreateAsync(_h, fx, thisMonth: true);
        var employee = await p.EmployeeAsync(60_000m, p.Offline("cash"));
        await p.EmployeeAsync(30_000m, p.Offline("cash")); // two people: the executive view shows no figure of one person
        var parts = await PartsAsync(p.Rig);
        await SwitchAsync(p.Rig.Group, on: true);
        await p.Rig.SettingAsync("hrm.pay.variance_threshold_percent", 10);
        await p.Rig.SettingAsync("hrm.pay.dual_approval_variance_percent", 10);
        AfterMonth(p.Rig.Period);
        var before = await p.Rig.RunAsync();
        await CalculatedAsync(p.Rig, before);
        await LockAsync(p.Rig, before);

        // The next month, 80% (48,000) paid early: the regular run pays 12,000, and compares 60,000 with 60,000.
        var later = await LaterPeriodAsync(p.Rig);
        On(later.Start.AddDays(14));
        var early = await CreatedAsync(p.Rig, later.Id, p.Rig.Today, parts, employmentIds: [employee], share: 80m);
        await CalculatedAsync(p.Rig, early);
        await LockAsync(p.Rig, early);
        AfterMonth(later);
        var run = await p.Rig.RunAsync(later.Id);
        await CalculatedAsync(p.Rig, run);
        Assert.Equal(12_000m, await p.NetAsync(run, employee));
        Assert.DoesNotContain("variance_above_threshold", await FlagsAsync(p.Rig, run, employee));
        var report = await _h.GetAsync(p.Rig.Manager, $"{Runs}/{run}/variance", Ct);
        Assert.True(report.Status == HttpStatusCode.OK, report.Body);
        var row = report.Json.GetProperty("employees").EnumerateArray().Single(e => e.GetProperty("employmentId").GetGuid() == employee);
        Assert.Equal((60_000m, 60_000m, 0m, 48_000m), (row.GetProperty("net").GetDecimal(), row.GetProperty("previousNet").GetDecimal(), row.GetProperty("difference").GetDecimal(), row.GetProperty("alreadyPaid").GetDecimal()));
        var reviewed = await _h.PostAsync(p.Rig.Manager, $"{Runs}/{run}/review", new { }, Ct);
        Assert.True(reviewed.Status == HttpStatusCode.Accepted, reviewed.Body);
        Assert.False(reviewed.Json.GetProperty("dualApproval").GetBoolean());
        var document = (await _h.GetAsync(p.Rig.Manager, $"{Runs}/{run}/review", Ct)).Json.GetProperty("document").GetProperty("comparison");
        Assert.Equal((0m, 48_000m), (document.GetProperty("percent").GetDecimal(), document.GetProperty("alreadyPaid").GetDecimal()));

        // The executive's pay figure of the latest final month: 90,000, not 42,000.
        var approver = await _h.UserAsync(Ct, null, "payroll_approver");
        var task = await _h.ScalarAsync<Guid>("select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id where i.document_id = $1 and t.status = 'pending'", Ct, run);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct)).Status);
        var locked = await _h.PostAsync(p.Rig.Manager, $"{Runs}/{run}/lock", null, Ct);
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
        var executive = await _h.UserAsync(Ct);
        await _h.AssignAsync(executive, await _h.RoleAsync(Ct, ["hrm.executive_dashboard.read", "hrm.pay_results.read"], [("*", "all")], [("*", "class:salary", "read_only")]), null, p.Rig.Today.AddDays(-1), null, Ct);
        await p.Rig.SettingAsync("hrm.exec.min_group_size", 2);
        var board = await _h.GetAsync(executive, $"/api/hrm/executive/dashboard?companyId={p.Rig.Company}", Ct);
        Assert.True(board.Status == HttpStatusCode.OK, board.Body);
        Assert.True(board.Body.Contains("\"net\":\"90000", StringComparison.Ordinal), board.Body);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-PAY-13")]
    public async Task R_2177_paying_part_of_a_month_early_does_not_take_the_month_below_the_approval_threshold()
    {
        // Threshold 50,000; the month is 60,000; 48,000 (80%) is paid early, below the threshold on its own. The month-end run pays out 12,000 and still needs the second approver; there is no earlier run to compare with.
        var p = await PaymentRig.CreateAsync(_h, fx, thisMonth: true);
        var employee = await p.EmployeeAsync(60_000m, p.Offline("cash"));
        var parts = await PartsAsync(p.Rig);
        await SwitchAsync(p.Rig.Group, on: true);
        await _h.ExecAsync("update hrm.pay_groups set approval_threshold = 50000 where id = $1", Ct, p.Rig.Group);
        var early = await CreatedAsync(p.Rig, p.Rig.Period.Id, p.Rig.Today, parts, employmentIds: [employee], share: 80m);
        await CalculatedAsync(p.Rig, early);
        await LockAsync(p.Rig, early);
        AfterMonth(p.Rig.Period);
        var regular = await p.Rig.RunAsync();
        await CalculatedAsync(p.Rig, regular);
        Assert.Equal(12_000m, await p.NetAsync(regular, employee));
        Assert.True((await _h.PostAsync(p.Rig.Manager, $"{Runs}/{regular}/validate", null, Ct)).Json.GetProperty("passed").GetBoolean());
        var reviewed = await _h.PostAsync(p.Rig.Manager, $"{Runs}/{regular}/review", new { }, Ct);
        Assert.True(reviewed.Status == HttpStatusCode.Accepted, reviewed.Body);
        Assert.True(reviewed.Json.GetProperty("dualApproval").GetBoolean());
        var document = (await _h.GetAsync(p.Rig.Manager, $"{Runs}/{regular}/review", Ct)).Json.GetProperty("document");
        Assert.True(document.GetProperty("aboveApprovalThreshold").GetBoolean());
        Assert.Equal((48_000m, JsonValueKind.Null), (document.GetProperty("alreadyPaid").GetDecimal(), document.GetProperty("comparison").ValueKind));
    }

    // ------------------------------------------------------------------ questions 2 and 3: who prepared it, and who may approve it

    [Fact]
    [Trait("Requirement", "FR-XM-32")]
    public async Task R_2175_FR_XM_32_the_approver_sees_that_the_maker_is_paid_and_a_run_that_pays_every_approver_is_refused_before_review()
    {
        // A customer of its own: only the approvers made here exist.
        var h = await AccessHarness.ForTenantAsync(fx, "ea");
        var clock = _h.Clock.UtcNow;
        h.Clock.Advance(clock - h.Clock.UtcNow);
        _h = h;
        var p = await PaymentRig.CreateAsync(h, fx, thisMonth: true);
        var maker = await p.EmployeeAsync(60_000m, p.Offline("cash"));
        var approverOne = await p.EmployeeAsync(50_000m, p.Offline("cash"));
        var approverTwo = await p.EmployeeAsync(40_000m, p.Offline("cash"));
        var parts = await PartsAsync(p.Rig);
        await h.ExecAsync("update hrm.pay_groups set early_release_enabled = true where id = $1", Ct, p.Rig.Group); // the held switch has its own test; its two managers would be approvers here
        var (first, second) = (await h.UserAsync(Ct, null, "payroll_approver"), await h.UserAsync(Ct, null, "payroll_approver"));
        foreach (var (employment, user) in new[] { (maker, p.Rig.Manager), (approverOne, first), (approverTwo, second) })
        {
            await h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, user, employment);
        }

        // All staff: every approver is paid by the run. It is refused with a reason, no request is left waiting, and nothing is approved by itself.
        var all = await CreatedAsync(p.Rig, p.Rig.Period.Id, p.Rig.Today, parts, employmentIds: [maker, approverOne, approverTwo], share: 50m);
        await CalculatedAsync(p.Rig, all);
        Assert.True((await h.PostAsync(p.Rig.Manager, $"{Runs}/{all}/validate", null, Ct)).Json.GetProperty("passed").GetBoolean());
        var refused = await h.PostAsync(p.Rig.Manager, $"{Runs}/{all}/review", new { }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.pay.early.nobody_to_approve"), (refused.Status, refused.Json.GetProperty("title").GetString()));
        Assert.Equal(("validated", 0L), (await StatusAsync(all), await h.ScalarAsync<long>("select count(*) from wf.workflow_instances where document_id = $1", Ct, all)));

        // The way the text says: one approver is taken out and paid by a run of their own, which the other approves; the first run now goes to the one taken out.
        await ResolveAsync(p.Rig, all, "exclude", approverTwo);
        Assert.True((await h.PostAsync(p.Rig.Manager, $"{Runs}/{all}/validate", null, Ct)).Json.GetProperty("passed").GetBoolean());
        var sent = await h.PostAsync(p.Rig.Manager, $"{Runs}/{all}/review", new { }, Ct);
        Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);

        // The maker is among the people paid (allowed, as in a regular run): the approver is told, in the request and in the review document.
        var context = await h.ScalarAsync<string>("select context::text from wf.workflow_instances where document_id = $1", Ct, all);
        Assert.True(context!.Contains("\"preparer_paid\": true", StringComparison.Ordinal), context);
        var document = (await h.GetAsync(p.Rig.Manager, $"{Runs}/{all}/review", Ct)).Json.GetProperty("document");
        Assert.Equal([p.Rig.Manager.ToString()], document.GetProperty("preparersPaid").EnumerateArray().Select(x => x.GetString()!).ToList());
        var task = await h.ScalarAsync<Guid>("select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id where i.document_id = $1 and t.status = 'pending'", Ct, all);
        var detail = await h.GetAsync(second, $"/api/wf/tasks/{task}", Ct);
        Assert.Contains("A person who prepared this early run is paid by it", detail.Body, StringComparison.Ordinal);
        Assert.NotEqual(HttpStatusCode.OK, (await h.PostAsync(first, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await h.PostAsync(second, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct)).Status);
    }

    // ------------------------------------------------------------------ M5: a move to another company

    [Fact]
    [Trait("Requirement", "FR-XM-30")]
    public async Task R_2179c_FR_XM_30_nobody_moves_to_another_company_while_an_early_payment_is_open_and_nobody_whose_move_is_recorded_is_paid_early()
    {
        var p = await PaymentRig.CreateAsync(_h, fx, thisMonth: true);
        var (rig, month) = (p.Rig, p.Rig.Period);
        var other = await PayRunRig.CreateAsync(_h, fx);
        await _h.ExecAsync("update hrm.pay_groups set currency_code = (select currency_code from hrm.pay_groups where id = $1) where id = $2", Ct, rig.Group, other.Group);
        var paid = await p.EmployeeAsync(60_000m, p.Offline("cash"));
        var held = await p.EmployeeAsync(60_000m, p.Offline("cash"));
        var leaving = await p.EmployeeAsync(60_000m, p.Offline("cash"));
        var parts = await PartsAsync(rig);
        await SwitchAsync(rig.Group, on: true);

        // Reserved in a run that is not locked: refused with the reason, whatever is chosen for the loans; taken out of the run, the person may go.
        var early = await CreatedAsync(rig, month.Id, rig.Today, parts, employmentIds: [paid, held], share: 100m);
        await CalculatedAsync(rig, early);
        await RefusedMoveAsync(held, rig.Today.AddDays(1), "carry");
        await ResolveAsync(rig, early, "exclude", held);
        Assert.Equal(HttpStatusCode.Created, (await MoveOutAsync(held, rig.Today.AddDays(1), "carry")).Status);

        // The reviewer's case: 60,000 paid early on the 15th for the whole month and a move from the 16th. Before the fix the first company took off its half and the rest was lost.
        await LockAsync(rig, early);
        await RefusedMoveAsync(paid, rig.Today.AddDays(1), "carry");
        await RefusedMoveAsync(paid, rig.Today.AddDays(1), "settle");
        Assert.Equal(60_000m, await BalanceAsync(early));

        // The other way round: a person whose move is recorded for a later day is refused when named, left out when matched by unit; so is one who has gone already.
        Assert.Equal(HttpStatusCode.Created, (await MoveOutAsync(leaving, month.End.AddDays(1), "carry")).Status);
        var named = await CreateAsync(rig, month.Id, rig.Today, parts, employmentIds: [leaving], share: 50m);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.pay.early.moving"), (named.Status, named.Json.GetProperty("title").GetString()));
        Assert.Contains(leaving.ToString(), named.Body, StringComparison.Ordinal);
        var nobody = await CreateAsync(rig, month.Id, rig.Today, parts, unitIds: [rig.Place.OrgUnit], share: 50m);
        Assert.Equal((HttpStatusCode.Conflict, 3), (nobody.Status, nobody.Json.GetProperty("leftOut").GetInt32()));

        // A move that waits for its approval does not stop an early payment; the approval asks again and is refused while the payment is open.
        var waiting = await p.EmployeeAsync(60_000m, p.Offline("cash"));
        await rig.SettingAsync("hrm.employment_events.approval_kinds", MovesWait);
        var asked = await MoveOutAsync(waiting, rig.Today.AddDays(1), "carry");
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        await rig.SettingAsync("hrm.employment_events.approval_kinds", Array.Empty<string>());
        var second = await CreatedAsync(rig, month.Id, rig.Today, parts, employmentIds: [waiting], share: 50m);
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", Ct, asked.Json.GetProperty("instanceId").GetGuid());
        var checker = await _h.UserAsync(Ct, null, "hr_admin");
        var approval = await _h.PostAsync(checker, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct);
        Assert.NotEqual(HttpStatusCode.OK, approval.Status);
        Assert.Contains("errors.hrm.transfer.open_items", approval.Body, StringComparison.Ordinal);
        Assert.Contains("hrm.pay.retro.impact.early_payment_open", approval.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Manager, $"{Runs}/{second}/cancel", new { reason = "the move comes first" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(checker, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct)).Status);

        // The month's payroll takes the payment off; then the person moves.
        AfterMonth(month);
        var regular = await rig.RunAsync(month.Id);
        await CalculatedAsync(rig, regular);
        await RefusedMoveAsync(paid, month.End.AddDays(1), "carry");
        await LockAsync(rig, regular);
        Assert.Equal(0m, await BalanceAsync(early));
        var moved = await MoveOutAsync(paid, month.End.AddDays(1), "carry");
        Assert.True(moved.Status == HttpStatusCode.Created, moved.Body);

        // S1.92 (R-2353): the month is reopened after the move and comes out 10,000 lower: no later run holds the person, so the run says so before it is locked. Nobody else is named.
        var reopen = await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_manager"), $"{Runs}/{regular}/reopen", new { reason = "A deduction was forgotten" }, Ct);
        Assert.True(reopen.Status == HttpStatusCode.Accepted, reopen.Body);
        await ApproveAsync(await _h.UserAsync(Ct, null, "payroll_manager"), reopen);
        await rig.AskAsync(regular, "recalculate", new { freshSnapshot = true, acceptOpenItems = true });
        await rig.RunJobsAsync();
        Assert.DoesNotContain("early_after_move", await FlagsAsync(rig, regular, paid)); // the same month again takes all of it off
        await _h.ExecAsync("update hrm.compensation_lines set amount = 50000 where assignment_id in (select id from hrm.compensation_assignments where employment_id = $1)", Ct, paid);
        await rig.AskAsync(regular, "recalculate", new { freshSnapshot = true, acceptOpenItems = true });
        await rig.RunJobsAsync();
        Assert.Contains("early_after_move", await FlagsAsync(rig, regular, paid));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_run_employees where pay_run_id = $1 and 'early_after_move' = any(validation_flags)", Ct, regular));
        await LockAsync(rig, regular);
        Assert.Equal(10_000m, await BalanceAsync(early));

        async Task RefusedMoveAsync(Guid employment, DateOnly day, string loans)
        {
            var refused = await MoveOutAsync(employment, day, loans);
            Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.transfer.open_items"), (refused.Status, refused.Json.GetProperty("title").GetString()));
            Assert.Equal("hrm.pay.retro.impact.early_payment_open", Assert.Single(refused.Json.GetProperty("openItems").EnumerateArray()).GetString());
        }

        async Task<Answer> MoveOutAsync(Guid employment, DateOnly day, string loans) => await MoveToAsync(rig, other, employment, day, loans);
    }

    [Fact]
    [Trait("Requirement", "FR-XM-30")]
    public async Task S192_R_2780_FR_XM_30_a_part_left_open_by_a_reopened_month_is_not_to_be_collected_by_hand_while_the_first_company_still_pays_a_month()
    {
        var p = await PaymentRig.CreateAsync(_h, fx, thisMonth: true);
        var (rig, month) = (p.Rig, p.Rig.Period);
        var other = await PayRunRig.CreateAsync(_h, fx);
        await _h.ExecAsync("update hrm.pay_groups set currency_code = (select currency_code from hrm.pay_groups where id = $1) where id = $2", Ct, rig.Group, other.Group);
        var employee = await p.EmployeeAsync(60_000m, p.Offline("cash"));
        var parts = await PartsAsync(rig);
        await SwitchAsync(rig.Group, on: true);
        var early = await CreatedAsync(rig, month.Id, rig.Today, parts, employmentIds: [employee], share: 100m);
        await CalculatedAsync(rig, early);
        await LockAsync(rig, early);
        var later = await LaterPeriodAsync(rig);
        AfterMonth(month);
        var first = await rig.RunAsync(month.Id);
        await CalculatedAsync(rig, first);
        await LockAsync(rig, first);

        // The move is recorded for the day after the second month: the first company still pays all of it. The first month is reopened and comes out 10,000 lower.
        var moved = await MoveToAsync(rig, other, employee, later.End.AddDays(1), "carry");
        Assert.True(moved.Status == HttpStatusCode.Created, moved.Body);
        var reopen = await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_manager"), $"{Runs}/{first}/reopen", new { reason = "A deduction was forgotten" }, Ct);
        Assert.True(reopen.Status == HttpStatusCode.Accepted, reopen.Body);
        await ApproveAsync(await _h.UserAsync(Ct, null, "payroll_manager"), reopen);
        await _h.ExecAsync("update hrm.compensation_lines set amount = 50000 where assignment_id in (select id from hrm.compensation_assignments where employment_id = $1)", Ct, employee);
        await rig.AskAsync(first, "recalculate", new { freshSnapshot = true, acceptOpenItems = true });
        await rig.RunJobsAsync();
        Assert.DoesNotContain("early_after_move", await FlagsAsync(rig, first, employee));
        await LockAsync(rig, first);
        Assert.Equal(10_000m, await BalanceAsync(early));

        // The second month takes the rest off by itself; collected by hand as well, it would be paid back twice.
        AfterMonth(later);
        var second = await rig.RunAsync(later.Id);
        await CalculatedAsync(rig, second);
        Assert.Equal((50_000m, 10_000m, 40_000m), await FiguresAsync(second, employee));
        Assert.DoesNotContain("early_after_move", await FlagsAsync(rig, second, employee));
        await LockAsync(rig, second);
        Assert.Equal(0m, await BalanceAsync(early));
    }

    [Fact]
    [Trait("Requirement", "FR-XM-30")]
    public async Task S193_R_2781_FR_XM_30_whether_a_month_is_still_to_be_paid_is_asked_of_the_pay_group_the_person_is_in_by_then()
    {
        var p = await PaymentRig.CreateAsync(_h, fx, thisMonth: true);
        var (rig, month) = (p.Rig, p.Rig.Period);
        var elsewhere = await PayRunRig.CreateAsync(_h, fx);
        await _h.ExecAsync("update hrm.pay_groups set currency_code = (select currency_code from hrm.pay_groups where id = $1) where id = $2", Ct, rig.Group, elsewhere.Group);
        var employee = await p.EmployeeAsync(60_000m, p.Offline("cash"));
        await p.EmployeeAsync(30_000m, p.Offline("cash")); // stays in group A, so that its second month has a run
        var parts = await PartsAsync(rig);
        await SwitchAsync(rig.Group, on: true);
        var later = await LaterPeriodAsync(rig);
        var other = await OtherGroupAsync(rig, null);
        await _h.PostAsync(rig.Manager, $"/api/hrm/pay-groups/{other.Group}/periods/generate", new { taxYear = later.Start.Month >= 7 ? later.Start.Year : later.Start.Year - 1 }, Ct); // already there when the year is the same
        var secondOfB = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, other.Group, later.Start);

        // 60,000 paid early and taken off by the first month of group A. The person moves to another company after the second month, and is in group B from its first day.
        var early = await CreatedAsync(rig, month.Id, rig.Today, parts, employmentIds: [employee], share: 100m);
        await CalculatedAsync(rig, early);
        await LockAsync(rig, early);
        AfterMonth(month);
        var first = await rig.RunAsync(month.Id);
        await CalculatedAsync(rig, first);
        await LockAsync(rig, first);
        var moved = await MoveToAsync(rig, elsewhere, employee, later.End.AddDays(1), "carry");
        Assert.True(moved.Status == HttpStatusCode.Created, moved.Body);
        await _h.ExecAsync("update hrm.employment_assignments set valid_to = $2, row_version = row_version + 1 where employment_id = $1", Ct, employee, later.Start);
        await _h.ExecAsync("""
            insert into hrm.employment_assignments
            select (jsonb_populate_record(a, jsonb_build_object('id', gen_random_uuid(), 'pay_group_id', $3::uuid, 'valid_from', $2::date, 'valid_to', $4::date))).*
            from hrm.employment_assignments a where a.employment_id = $1
            """, Ct, employee, later.Start, other.Group, later.End.AddDays(1));

        // Group A's second month is locked without the person; the first month is reopened and comes out 10,000 lower: group B's second month takes the rest off, so nobody is asked to collect it.
        AfterMonth(later);
        var secondOfA = await rig.RunAsync(later.Id);
        await CalculatedAsync(rig, secondOfA);
        await LockAsync(rig, secondOfA);
        var reopen = await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_manager"), $"{Runs}/{first}/reopen", new { reason = "A deduction was forgotten" }, Ct);
        Assert.True(reopen.Status == HttpStatusCode.Accepted, reopen.Body);
        await ApproveAsync(await _h.UserAsync(Ct, null, "payroll_manager"), reopen);
        await _h.ExecAsync("update hrm.compensation_lines set amount = 50000 where assignment_id in (select id from hrm.compensation_assignments where employment_id = $1)", Ct, employee);
        await rig.AskAsync(first, "recalculate", new { freshSnapshot = true, acceptOpenItems = true });
        await rig.RunJobsAsync();
        Assert.DoesNotContain("early_after_move", await FlagsAsync(rig, first, employee));

        // Were group B's month locked too, nobody would take it off any more, and the run says so.
        await _h.ExecAsync("update hrm.pay_periods set status = 'closed' where id = $1", Ct, secondOfB);
        Assert.Contains("early_after_move", await FlagsAsync(rig, first, employee));
    }

    [Theory]
    [Trait("Requirement", "FR-XM-30")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_2179c_FR_XM_30_a_move_and_an_early_run_at_the_same_moment_never_both_go_through(bool moveFirst)
    {
        var p = await PaymentRig.CreateAsync(_h, fx, thisMonth: true);
        var other = await PayRunRig.CreateAsync(_h, fx);
        await _h.ExecAsync("update hrm.pay_groups set currency_code = (select currency_code from hrm.pay_groups where id = $1) where id = $2", Ct, p.Rig.Group, other.Group);
        var employee = await p.EmployeeAsync(60_000m, p.Offline("cash"));
        var parts = await PartsAsync(p.Rig);
        await SwitchAsync(p.Rig.Group, on: true);

        // The test holds the employment, where both have to pass: each has read that nothing stands in its way. Then both go on, and the one that comes second sees the first.
        Task<Answer>? moving = null;
        Task<Answer>? creating = null;
        await using (var gate = await _h.OwnerAsync(null, Ct))
        {
            await using var hold = await gate.BeginTransactionAsync(Ct);
            await AccessHarness.ExecAsync(gate, "select 1 from hrm.employments where id = $1 for update", Ct, employee);
            foreach (var step in new[] { 1, 2 })
            {
                if (moveFirst == (step == 1))
                {
                    moving = MoveToAsync(p.Rig, other, employee, p.Rig.Today.AddDays(1), "carry");
                }
                else
                {
                    creating = CreateAsync(p.Rig, p.Rig.Period.Id, p.Rig.Today, parts, employmentIds: [employee], share: 50m);
                }

                await WaitersAsync(step);
            }

            await hold.RollbackAsync(Ct);
        }

        var (move, run) = (await moving!, await creating!);
        Assert.True((move.Status, run.Status) is (HttpStatusCode.Created, HttpStatusCode.Conflict) or (HttpStatusCode.Conflict, HttpStatusCode.Created), move.Body + run.Body);
        var refused = move.Status == HttpStatusCode.Conflict ? move : run;
        Assert.Equal(refused == move ? "errors.hrm.transfer.open_items" : "errors.hrm.pay.early.moving", refused.Json.GetProperty("title").GetString());
    }

    /// <summary>HR moves the person to the other company from a day.</summary>
    private async Task<Answer> MoveToAsync(PayRunRig rig, PayRunRig other, Guid employment, DateOnly day, string loans) =>
        await _h.PostAsync(rig.Hr, $"/api/hrm/employments/{employment}/transfer", new
        {
            toCompanyId = other.Company, effectiveDate = PayRunRig.Iso(day), carryOver = new { loans }, rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.employments where id = $1", Ct, employment),
            assignment = new { orgUnitId = other.Place.OrgUnit, branchId = other.Place.Branch, title = "Officer", payGroupId = other.Group },
        }, Ct);

    // ------------------------------------------------------------------ helpers

    /// <summary>
    /// Waits until so many sessions of the harness's customer stand at a database lock, and fails when they never do (the interleaving would not have happened). Asked by the server's administrator:
    /// PostgreSQL shows a customer's login only its own sessions (review S1.82 N1).
    /// </summary>
    private async Task WaitersAsync(int expected)
    {
        var database = await _h.ScalarAsync<string>("select current_database()::text", Ct);
        await using var admin = new NpgsqlConnection(fx.Options.ConnectionString);
        await admin.OpenAsync(Ct);
        var seen = 0L;
        for (var i = 0; i < 200; i++)
        {
            seen = await AccessHarness.ScalarAsync<long>(admin, "select count(*) from pg_stat_activity where datname = $1 and wait_event_type = 'Lock'", Ct, database);
            if (seen >= expected)
            {
                return;
            }

            await Task.Delay(50, Ct);
        }

        Assert.Fail($"Only {seen} of {expected} sessions wait at a lock after ten seconds.");
    }

    private Task<string> StatusAsync(Guid run) => _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, run)!;

    private async Task<Answer> AskReversalAsync(Guid run, Guid employment)
    {
        var result = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, employment);
        var asked = await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_officer"), $"/api/hrm/pay-results/{result}/reverse", new { reason = "Wrong person" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        return asked;
    }

    private async Task ReverseAsync(Guid run, Guid employment) => await ApproveAsync(await _h.UserAsync(Ct, null, "payroll_manager"), await AskReversalAsync(run, employment));

    /// <summary>The run's payment batches made; a cash line is marked by hand, a bank line by the bank's reply.</summary>
    private async Task MarkAsync(PaymentRig p, Guid run, Dictionary<Guid, string> marks)
    {
        var made = await p.BatchesAsync(run);
        Assert.True(made.Status == HttpStatusCode.OK, made.Body);
        var other = await _h.UserAsync(Ct);
        await _h.AssignAsync(other, await _h.RoleAsync(Ct, ["hrm.payment_batches.read", "hrm.payment_lines.read", "hrm.pay.payment_status.import", "hrm.pay_runs.read"], [("*", "all")], [("*", "class:salary", "editable")]), null,
            p.Rig.Today.AddDays(-1), null, Ct);
        foreach (var batch in made.Json.GetProperty("items").EnumerateArray())
        {
            var (id, bank) = (batch.GetProperty("id").GetGuid(), batch.GetProperty("mode").GetString() == "bank_transfer");
            var opened = await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{id}/{(bank ? "download" : "validate")}", null, Ct);
            Assert.True(opened.Status == HttpStatusCode.OK, opened.Body);
            var reply = "reference,status,bank_reference,reason,date\n";
            foreach (var (employment, status) in marks)
            {
                var line = await _h.ScalarAsync<string>("""
                    select coalesce(max(l.id::text || '|' || l.payment_reference), '') from hrm.payment_lines l join hrm.pay_results r on r.id = l.result_id where l.batch_id = $1 and r.employment_id = $2
                    """, Ct, id, employment);
                if (line!.Length == 0)
                {
                    continue; // in the other batch
                }

                if (bank)
                {
                    reply += $"{line.Split('|')[1]},{status},{(status == "paid" ? "BK-1" : string.Empty)},{(status == "failed" ? "Account closed" : string.Empty)},\n";
                    continue;
                }

                var marked = await _h.PostAsync(other, $"/api/hrm/payment-lines/{line.Split('|')[0]}/mark", new { status }, Ct);
                Assert.True(marked.Status == HttpStatusCode.OK, marked.Body);
            }

            if (bank)
            {
                var imported = await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{id}/status-import", new { content = reply, fileName = "reply.csv" }, Ct);
                Assert.True(imported.Status == HttpStatusCode.OK, imported.Body);
            }
        }
    }

    /// <summary>Another monthly pay group of the company with the same periods (of its own rows), in the currency given.</summary>
    private async Task<(Guid Group, Guid Month)> OtherGroupAsync(PayRunRig rig, string? currency)
    {
        if (currency is not null)
        {
            await _h.ExecAsync("insert into ref.currencies (code, name_i18n, symbol, decimals, is_active) values ($1, '{\"en\":\"TEST currency\"}', '$', 2, true) on conflict do nothing", Ct, currency);
        }

        var made = await _h.PostAsync(rig.Manager, "/api/hrm/pay-groups", new { companyId = rig.Company, code = PayRunRig.Code("PB"), nameI18n = new { en = "Group B", ur = "گروپ ب" }, frequency = "monthly", taxYearStartMonth = 7, currencyCode = currency }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var group = made.Json.GetProperty("id").GetGuid();
        var taxYear = rig.Period.Start.Month >= 7 ? rig.Period.Start.Year : rig.Period.Start.Year - 1;
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(rig.Manager, $"/api/hrm/pay-groups/{group}/periods/generate", new { taxYear }, Ct)).Status);
        await _h.ExecAsync("update hrm.pay_groups set early_release_enabled = true where id = $1", Ct, group); // the held switch has its own test
        return (group, await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, group, rig.Period.Start));
    }

    private Task MoveAsync(Guid employment, Guid group) => _h.ExecAsync("update hrm.employment_assignments set pay_group_id = $2 where employment_id = $1", Ct, employment, group);

    private async Task<Guid> RegularAsync(PayRunRig rig, Guid group, Guid period)
    {
        var made = await _h.PostAsync(rig.Manager, Runs, new { payGroupId = group, payPeriodId = period }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var run = made.Json.GetProperty("id").GetGuid();
        await CalculatedAsync(rig, run);
        return run;
    }

    /// <summary>The flags the validation raises for one person of the run.</summary>
    private async Task<string[]> FlagsAsync(PayRunRig rig, Guid run, Guid employment)
    {
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Manager, $"{Runs}/{run}/validate", null, Ct)).Status);
        return (await _h.ScalarAsync<string[]>("select validation_flags from hrm.pay_run_employees where pay_run_id = $1 and employment_id = $2", Ct, run, employment))!;
    }

    private static object EarlyBody(Guid group, Guid period, DateOnly release, Parts parts, Guid employment, decimal share) => new
    {
        payGroupId = group, payPeriodId = period, kind = "early_salary", employmentIds = new[] { employment },
        earlySalary = new { releaseDate = PayRunRig.Iso(release), sharePercent = share, reason = "Eid", paymentComponentId = parts.Payment, recoveryComponentId = parts.Recovery },
    };

    private async Task<Guid> CreatedAsync(Guid user, Guid group, Guid period, DateOnly release, Parts parts, Guid employment, decimal share)
    {
        var made = await _h.PostAsync(user, Runs, EarlyBody(group, period, release, parts, employment, share), Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    /// <summary>The person's slip of the run: what the portal shows and the text of its PDF.</summary>
    private async Task<(JsonElement View, string Text)> SlipAsync(PayslipRig r, Guid run, Guid employment, Guid user, bool generate = true)
    {
        if (generate)
        {
            Assert.Equal(HttpStatusCode.Accepted, (await r.GenerateAsync(run)).Status);
            await r.JobsAsync();
        }

        var slip = await _h.ScalarAsync<Guid>("select id from hrm.payslips where pay_run_id = $1 and employment_id = $2 and status = 'generated'", Ct, run, employment);
        var view = await _h.GetAsync(user, $"/api/hrm/payslips/{slip}", Ct);
        Assert.True(view.Status == HttpStatusCode.OK, view.Body);
        var (exit, text) = await PayslipRig.ReadAsync(await r.BytesAsync(user, slip), null);
        Assert.Equal(0, exit);
        return (view.Json, string.Join(' ', text.Normalize(System.Text.NormalizationForm.FormKC).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))); // a long line is broken in the PDF, "ff" may be one sign
    }

    /// <summary>An active loan with one installment due in the period (written as S1.41's services leave it).</summary>
    private async Task LoanAsync(PayRunRig rig, Guid employment, (Guid Id, DateOnly Start, DateOnly End) period, decimal principal)
    {
        var from = rig.Period.Start.AddDays(-300);
        var deduction = await rig.ComponentAsync("deduction", 70, new { validFrom = PayRunRig.Iso(from), method = "manual", proRataRule = "none", statutoryFlags = new { } }, oneTime: true);
        var (type, loan, by) = (Guid.CreateVersion7(), Guid.CreateVersion7(), BaselineSeed.SystemUserId);
        await _h.ExecAsync("""
            insert into hrm.loan_types (id, company_id, code, name_i18n, kind, deduction_component_id, is_active, is_deleted, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, '{"en":"TEST loan"}', 'loan', $4, true, false, now(), $5, now(), $5, 1)
            """, Ct, type, rig.Company, PayRunRig.Code("LT"), deduction.Id, by);
        await _h.ExecAsync("""
            insert into hrm.loans (id, company_id, loan_no, employment_id, loan_type_id, principal, currency_code, interest_rate, installments, start_period_id, status, interest_method, created_at, created_by, updated_at, updated_by, row_version)
            select $1, $2, $3, $4, $5, $6, g.currency_code, 0, 1, $7, 'applied', 'none', now(), $8, now(), $8, 1 from hrm.pay_groups g where g.id = $9
            """, Ct, loan, rig.Company, PayRunRig.Code("LN-"), employment, type, principal, period.Id, by, rig.Group);
        await _h.ExecAsync("update hrm.loans set status = 'approved' where id = $1", Ct, loan);
        await _h.ExecAsync("update hrm.loans set status = 'active', disbursed_on = $2 where id = $1", Ct, loan, period.Start.AddDays(-20));
        await _h.ExecAsync("""
            insert into hrm.loan_transactions (id, company_id, loan_id, kind, amount, txn_date, source_type, created_at, created_by) values ($1, $2, $3, 'disbursement', $4, $5, 'test', now(), $6)
            """, Ct, Guid.CreateVersion7(), rig.Company, loan, principal, period.Start.AddDays(-20), by);
        await _h.ExecAsync("""
            insert into hrm.loan_installments (id, company_id, loan_id, seq, pay_period_id, principal_amount, interest_amount, status, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, 1, $4, $5, 0, 'scheduled', now(), $6, now(), $6, 1)
            """, Ct, Guid.CreateVersion7(), rig.Company, loan, period.Id, principal, by);
    }
}
