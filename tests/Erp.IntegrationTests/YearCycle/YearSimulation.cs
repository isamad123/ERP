using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.IntegrationTests.PayRuns;
using Erp.IntegrationTests.Settlements;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.YearCycle;

/// <summary>
/// Carries the script out on the company, month after month (slice S1.83, CR-202 part 1): what people do on their dates, then on the payroll day of the next month every run of the
/// month through every stage, payment, journal and close. Everything goes through the API and the real worker; <c>afterMonth</c> is called once a month is finished.
/// </summary>
internal sealed partial class YearSimulation(YearCompany y, Action<string>? log = null, YearSimulation? second = null)
{
    private static readonly string[] SetupFlags =
    [
        PayFlags.OvertimeNotPaid, PayFlags.LatenessNotDeducted, PayFlags.UnpaidLeaveNotDeducted, PayFlags.AbsenceNotDeducted, PayFlags.LeavePayoutNotPaid, PayFlags.TaxComponentMissing, PayFlags.TaxWordMissing,
        PayFlags.MonthlyAmountUndivided, PayFlags.DaysWithoutSalary, PayFlags.DaysWithoutPayGroup, PayFlags.StructureNotForPerson, PayFlags.LeaveTakenTwice,
    ];

    private bool _earlyAllowed;
    private bool _managerAccepted;
    private const string PayRuns = PayRunRig.Runs;

    private readonly List<(DateOnly On, int Order, string What, Func<Task> Do)> _agenda = [];
    private readonly Dictionary<string, Guid> _loans = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Person, DateOnly Month), Guid> _holds = [];
    private readonly Dictionary<string, Guid> _claims = new(StringComparer.Ordinal);
    private readonly List<(Guid Run, DateOnly Month, string Kind)> _open = [];
    private int _orderOfDay;

    /// <summary>Every file that left the system, as the bank and the bookkeeper would read it.</summary>
    public YearFiles Files { get; } = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Iso(DateOnly d) => YearCompany.Iso(d);

    public async Task RunAsync(Func<DateOnly, Task> afterMonth)
    {
        ArgumentNullException.ThrowIfNull(afterMonth);
        YearSimulation[] companies = second is null ? [this] : [this, second];
        foreach (var company in companies)
        {
            company.Prepare();
        }

        foreach (var month in y.Script.Months)
        {
            var payroll = YearScript.PayrollOn(month);
            var due = companies.SelectMany((c, n) => c._agenda.Where(a => a.On < payroll && a.On >= (month == YearScript.First ? month : YearScript.PayrollOn(month.AddMonths(-1)))).Select(a => (Company: c, No: n, Item: a)));
            foreach (var (company, _, item) in due.OrderBy(a => a.Item.On).ThenBy(a => a.No).ThenBy(a => a.Item.Order).ToList())
            {
                y.At(item.On);
                await company.DoAsync(item.What, item.Do);
            }

            y.At(payroll);
            foreach (var company in companies)
            {
                await company.PayrollAsync(month);
            }

            await afterMonth(month);
        }
    }

    private void Prepare()
    {
        Plan();
        foreach (var (part, component) in y.Components)
        {
            Files.Codes[component.Code] = part;
        }
    }

    private async Task DoAsync(string what, Func<Task> action)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await action();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new InvalidOperationException($"The simulation stopped at \"{what}\" on {y.Pay.Today:yyyy-MM-dd}: {e.Message}", e);
        }

        log?.Invoke($"{y.Pay.Today:yyyy-MM-dd} {what} ({watch.Elapsed.TotalSeconds:0.0} s)");
    }

    // ------------------------------------------------------------------ what people do on their dates

    private void On(DateOnly day, string what, Func<Task> action) => _agenda.Add((day, _orderOfDay++, what, action));

    private void Plan()
    {
        foreach (var s in y.Script.People)
        {
            PlanPartTwo(s);
            PlanCorrections(s);
            if (s.Joined >= YearScript.First && s.From is null)
            {
                On(s.Joined, s.Key + " joins", () => y.HireAsync(s));
            }

            foreach (var raise in s.Pay.Skip(1))
            {
                On(raise.EnteredOn, $"{s.Key}: basic {raise.Basic:0} from {Iso(raise.From)} is {(raise.Corrects ? "corrected" : "entered")}", () => y.SalaryAsync(s, raise));
            }

            foreach (var ask in s.Leave)
            {
                On(ask.AskedOn, $"{s.Key} asks for {ask.Type} from {Iso(ask.First)}", () => LeaveAsync(s, ask));
            }

            if (s.Loan is { } loan && s.From is null)
            {
                On(loan.AskedOn, $"{s.Key} asks for {(loan.Type == "advance" ? "an advance" : "a loan")} of {loan.Principal:0}", () => LoanAsync(s, loan));
                if (loan.SkipAskedOn is { } skip)
                {
                    On(skip, s.Key + " asks to skip an installment", () => ChangeLoanAsync(s, new { loanId = _loans[s.Key], kind = "skip", skipCount = 1, reason = "TEST school fees" }));
                }

                if (loan.SettleAskedOn is { } settle)
                {
                    On(settle, s.Key + " asks to settle the loan early", () => ChangeLoanAsync(s, new { loanId = _loans[s.Key], kind = "early_settlement", reason = "TEST savings" }));
                }
            }

            foreach (var claim in s.Claims)
            {
                On(claim.MadeOn, $"{s.Key} claims {claim.Amount:0.00}", () => ClaimAsync(s, claim));
            }

            foreach (var bill in s.Treatments)
            {
                On(bill.On, $"{s.Key} sends a medical bill of {bill.Billed:0.00}", () => TreatmentAsync(s, bill));
            }

            if (s.MovesUnitOn is { } moves)
            {
                On(moves, s.Key + " moves to another unit", () => MoveAsync(s, moves));
            }

            if (s.Withdraws is { } w)
            {
                On(w.On, $"{s.Key} withdraws {w.Amount:0} from the fund", () => WithdrawAsync(s, w.On, w.Amount));
            }

            if (s.Leaves is { ToSecondCompany: false } leaves)
            {
                On(leaves.HandedIn, s.Key + " resigns", () => ResignAsync(s, leaves));
                On(leaves.LastDay.AddDays(1), s.Key + " has left", () => y.JobAsync("hrm.separation_complete", new { }));
                if (leaves.SettledOn is { } soon)
                {
                    On(soon, s.Key + " is settled and paid before the month is over", () => SettleAsync(s, new DateOnly(soon.Year, soon.Month, 1)));
                }
            }
        }

        foreach (var month in y.Script.Months)
        {
            // What the schedules do on the first night of the next month.
            On(month.AddMonths(1), "Leave accrual and expiry of the month", async () =>
            {
                await y.JobAsync("hrm.leave_accrual", new { });
                await y.JobAsync("hrm.leave_expiry", new { });
            });
            if (month.Month == 12)
            {
                On(month.AddMonths(1).AddDays(3), "Leave year end", () => LeaveYearEndAsync(month.Year));
            }
        }
    }

    private Hired Of(Story s) => y.People[s.Key];

    private async Task LeaveAsync(Story s, LeaveAsk ask)
    {
        var asked = await y.PostAsync(Of(s).User, "/api/hrm/leave-requests", new
        {
            leaveTypeId = y.LeaveTypes[ask.Type], startDate = Iso(ask.First), endDate = Iso(ask.Last), startPart = ask.LastIsHalf && ask.First == ask.Last ? "first_half" : null,
            endPart = ask.LastIsHalf && ask.First != ask.Last ? "first_half" : null, reason = "TEST family", submit = true,
        }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var id = asked.Json.GetProperty("id").GetGuid();
        await y.ApproveAsync(id);
        Assert.Equal("approved", await y.Harness.ScalarAsync<string>("select status from hrm.leave_requests where id = $1", Ct, id));
    }

    private async Task LoanAsync(Story s, Borrowing loan)
    {
        var asked = await y.PostAsync(Of(s).User, "/api/hrm/loans", new
        {
            loanTypeId = y.LoanTypes[loan.Type], principal = loan.Principal, installments = loan.Installments, startPeriodId = await y.PeriodAsync(loan.FirstMonth), reason = "TEST family need",
        }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var id = asked.Json.GetProperty("id").GetGuid();
        _loans[s.Key] = id;
        await y.ApproveAsync(id);
        if (loan.Type != "advance")
        {
            var paidOut = await y.PostAsync(y.Hr, $"/api/hrm/loans/{id}/disburse", new { date = Iso(loan.AskedOn), reference = "TEST-" + s.Key }, Ct);
            Assert.True(paidOut.Status == HttpStatusCode.OK, paidOut.Body);
        }
    }

    private async Task ChangeLoanAsync(Story s, object body)
    {
        var asked = await y.PostAsync(Of(s).User, "/api/hrm/loan-change-requests", body, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        await y.ApproveAsync(asked.Json.GetProperty("id").GetGuid());
    }

    private async Task ClaimAsync(Story s, Claim claim)
    {
        var made = await y.PostAsync(Of(s).User, "/api/hrm/expense-claims", new
        {
            title = "TEST claim", reimburseVia = claim.ThroughPayroll ? "payroll" : "payment_batch", submit = true,
            travelRequestId = claim.Trip is { } trip ? _trips[$"{s.Key}/{trip}"] : (Guid?)null,
            lines = LinesOf(claim).Select(amount => new { categoryId = y.ExpenseCategory, expenseDate = Iso(claim.MadeOn), amount, currencyCode = y.Currency, description = "TEST travel" }).ToArray(),
        }, Ct);
        Assert.True(made.Status is HttpStatusCode.Accepted or HttpStatusCode.Created, made.Body);
        var id = made.Json.GetProperty("id").GetGuid();
        _claims[$"{s.Key}/{Iso(claim.MadeOn)}"] = id;
        await y.ApproveAsync(id);
        Assert.True(await y.Harness.ScalarAsync<string>("select status from hrm.expense_claims where id = $1", Ct, id) is "approved" or "reimbursed"); // finished at once when the advance covers it
    }

    private async Task MoveAsync(Story s, DateOnly on)
    {
        var moved = await y.PostAsync(y.Hr, $"/api/hrm/employments/{Of(s).Employment}/events", new
        {
            kind = "transfer", reasonCode = "business_need", effectiveDate = Iso(on), assignment = new { orgUnitId = y.OtherUnit },
            rowVersion = await y.Harness.ScalarAsync<long>("select row_version from hrm.employments where id = $1", Ct, Of(s).Employment),
        }, Ct);
        Assert.True(moved.Status is HttpStatusCode.Created or HttpStatusCode.OK, moved.Body);
    }

    private async Task WithdrawAsync(Story s, DateOnly on, decimal amount)
    {
        var account = await y.Harness.ScalarAsync<Guid>("select id from hrm.provident_fund_accounts where employment_id = $1 and scheme_code = $2", Ct, Of(s).Employment, YearCompany.FundScheme);
        await y.ApproveHeldAsync(await y.PostAsync(y.Asker, $"/api/hrm/pf/accounts/{account}/entries", new { kind = "withdrawal", amount, date = Iso(on), reason = "TEST house" }, Ct), y.Checker);
    }

    private async Task ResignAsync(Story s, Leaving leaves)
    {
        var sent = await y.PostAsync(Of(s).User, "/api/hrm/separations", new { requestedLastDay = Iso(leaves.LastDay), exitReasonCode = "relocation", note = "TEST" }, Ct);
        Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
        var id = sent.Json.GetProperty("id").GetGuid();
        await y.ApproveAsync(id);
        Assert.Equal("accepted", await y.Harness.ScalarAsync<string>("select status from hrm.separations where id = $1", Ct, id));
    }

    private async Task LeaveYearEndAsync(int leaveYear)
    {
        await y.JobAsync("hrm.leave_year_end", new { leave_year = leaveYear });
        var run = await y.Harness.ScalarAsync<Guid>("select id from hrm.leave_year_end_runs where company_id = $1 and status = 'preview'", Ct, y.Company);
        await y.ApproveHeldAsync(await y.PostAsync(y.Hr, $"/api/hrm/leave-year-end-runs/{run}/confirm", new { reason = "TEST year closed" }, Ct), y.SecondHr);
        Assert.Equal("applied", await y.Harness.ScalarAsync<string>("select status from hrm.leave_year_end_runs where id = $1", Ct, run));
    }

    // ------------------------------------------------------------------ the payroll day

    private async Task PayrollAsync(DateOnly month)
    {
        var name = YearScript.Name(month);
        foreach (var s in y.Script.People.Where(p => p.Clock && p.Joined <= month))
        {
            await DoAsync($"{name}: rosters, punches and overtime of {s.Key}", () => y.ClockMonthAsync(Of(s), month));
            await ClosedByHandAsync(s, month, name);
        }

        foreach (var one in y.Script.People.SelectMany(s => s.OneTimes.Where(o => o.Month == month).Select(o => (Story: s, Input: o))))
        {
            await DoAsync($"{name}: {one.Input.Component} of {one.Input.Amount:0} for {one.Story.Key}", () => InputAsync(one.Story, month, one.Input.Component, one.Input.Amount));
        }

        await DoAsync($"{name}: retroactive causes and other events", y.DispatchAsync);
        await OffCycleAsync(month, name);
        foreach (var s in y.Script.People.Where(p => p.Leaves is { ToSecondCompany: false, SettledOn: null } l && l.LastDay >= month && l.LastDay <= YearScript.MonthEnd(month)))
        {
            await DoAsync($"{name}: final settlement of {s.Key}", () => SettleAsync(s, month));
        }

        if (month.Month == 6)
        {
            await DoAsync($"{name}: tax certificates before the year is closed", () => CertificatesAsync(YearScript.TaxYear(month), regenerate: false));
        }

        await RegularAsync(month, name);
        await DoAsync($"{name}: events", y.DispatchAsync);
        await DoAsync($"{name}: liabilities of the month", async () =>
        {
            await y.JobAsync("hrm.liability_accrue", new { });
            await y.JobAsync("hrm.fund_transfer_daily", new { }); // S1.83f: the month is paid, so the fund of somebody who moved goes along
            await y.DispatchAsync();
        });
        await DoAsync($"{name}: journal export and close", () => PostAndCloseAsync(month));
        if (month.Month == 6)
        {
            await DoAsync($"{name}: tax certificates of the closed year", () => CertificatesAsync(YearScript.TaxYear(month), regenerate: true));
            await DoAsync($"{name}: year end of the fund", () => FundYearEndAsync(YearScript.MonthEnd(month)));
            await DoAsync($"{name}: year end of the company fund", () => CompanyFundAsync(YearScript.MonthEnd(month)));
        }
    }

    private async Task OffCycleAsync(DateOnly month, string name)
    {
        foreach (var s in y.Script.People.Where(p => p.Loan is { Type: "advance" } a && a.AskedOn >= month && a.AskedOn <= YearScript.MonthEnd(month)))
        {
            await DoAsync($"{name}: advance run", async () => await FinishAsync(await MakeAsync(month, Runs.Advance, new { kind = PayRunKinds.Advance, advanceComponentId = y.Components[Parts.AdvancePaid].Id })));
        }

        if (y.Script.BonusRunMonth == month)
        {
            await DoAsync($"{name}: bonus run", async () =>
            {
                var asked = await y.PostAsync(y.Asker, "/api/hrm/bonus-batches", new { policyId = y.BonusPolicy, payPeriodId = await y.PeriodAsync(month), asOf = Iso(YearScript.MonthEnd(month)) }, Ct);
                await y.ApproveHeldAsync(asked, y.Hr);
                var run = await y.Harness.ScalarAsync<Guid>("select id from hrm.pay_runs where pay_period_id = $1 and kind = 'bonus'", Ct, await y.PeriodAsync(month));
                _open.Add((run, month, Runs.Bonus));
                await FinishAsync(run);
            });
        }

        foreach (var (s, claim) in y.Script.People.SelectMany(s => s.Claims.Where(c => !c.ThroughPayroll && c.MadeOn >= month && c.MadeOn <= YearScript.MonthEnd(month)).Select(c => (s, c))))
        {
            if (await y.Harness.ScalarAsync<string>("select status from hrm.expense_claims where id = $1", Ct, _claims[$"{s.Key}/{Iso(claim.MadeOn)}"]) == "reimbursed")
            {
                continue; // nothing is left to pay: it is not among the claims that wait for a payment run
            }

            await DoAsync($"{name}: expense payment run", async () =>
                await FinishAsync(await MakeAsync(month, Runs.Expense, new { kind = PayRunKinds.ExpensePayment, claimIds = new[] { _claims[$"{s.Key}/{Iso(claim.MadeOn)}"] } }, y.Asker)));
        }

        await PayTreatmentsAsync(month, name);
        foreach (var (s, hold) in y.Script.People.SelectMany(s => s.Holds.Where(h => h.Month.AddMonths(1) == month).Select(h => (s, h))))
        {
            await DoAsync($"{name}: the held salary of {s.Key} is released", async () =>
            {
                var id = _holds[(s.Key, hold.Month)];
                var body = new { reason = "TEST cleared", payWith = hold.ReleasedByOwnRun ? "separate_run" : "next_regular" };
                await y.ApproveHeldAsync(await y.PostAsync(y.Asker, $"/api/hrm/salary-holds/{id}/release", body, Ct), y.Checker);
                if (hold.ReleasedByOwnRun)
                {
                    await FinishAsync(await MakeAsync(month, Runs.Release, new { kind = PayRunKinds.HeldRelease, holdIds = new[] { id }, releaseComponentId = y.Components[Parts.Released].Id }, y.Asker));
                }
            });
        }
    }

    private async Task RegularAsync(DateOnly month, string name)
    {
        var run = Guid.Empty;
        await DoAsync($"{name}: the regular run is calculated", async () =>
        {
            run = await MakeAsync(month, Runs.Regular, new { });
            await CalculateAsync(run);
        });
        foreach (var s in y.Script.People.Where(p => p.LeftOutOf == month))
        {
            await DoAsync($"{name}: {s.Key} is left out of the regular run", async () =>
            {
                var left = await y.PostAsync(y.Checker, $"{PayRuns}/{run}/flags/resolve", new { action = "exclude", employmentIds = new[] { Of(s).Employment }, reason = "TEST on leave of absence, paid by nobody" }, Ct);
                Assert.True(left.Status == HttpStatusCode.OK, left.Body);
                await CalculateAsync(run, "recalculate", new { reason = "TEST left out", freshSnapshot = true, acceptOpenItems = true });
            });
        }

        foreach (var s in y.Script.People.Where(p => p.Holds.Any(h => h.Month == month)))
        {
            await DoAsync($"{name}: the salary of {s.Key} is held", async () =>
                _holds[(s.Key, month)] = await y.CreatedAsync($"{PayRuns}/{run}/holds", new { employmentId = Of(s).Employment, reason = "TEST clearance first" }, y.Holder));
        }

        await DoAsync($"{name}: the regular run is approved and locked", () => LockAsync(run));
        if (y.Script.Reopened is { } again && again.Month == month)
        {
            await DoAsync($"{name}: the regular run is reopened, a forgotten amount added, and locked again", async () =>
            {
                await y.DispatchAsync(); // the first lock's accounting event exists before the reopen voids it
                await y.ApproveHeldAsync(await y.PostAsync(y.Asker, $"{PayRuns}/{run}/reopen", new { reason = "TEST an allowance was forgotten" }, Ct), y.Checker);
                await InputAsync(y.People[again.Person].Story, month, Parts.Forgotten, again.Forgotten);
                await CalculateAsync(run, "recalculate", new { freshSnapshot = true, acceptOpenItems = true });
                await LockAsync(run);
            });
        }

        foreach (var s in y.Script.People.Where(p => p.Corrected is { } c && c.Month == month))
        {
            await DoAsync($"{name}: the result of {s.Key} is reversed and paid by a correction run", async () =>
            {
                await y.Pay.PayAsync(Of(s).Employment, y.Structure, month, (y.Components[Parts.Basic].Id, s.Corrected!.Value.Basic));
                await y.DispatchAsync(); // the worker does not wait: the change is known to payroll before anybody reverses the payslip
                var result = await y.Harness.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, Of(s).Employment);
                await y.ApproveHeldAsync(await y.PostAsync(y.Asker, $"/api/hrm/pay-results/{result}/reverse", new { reason = "TEST salary keyed wrong" }, Ct), y.Checker);
                await FinishAsync(await MakeAsync(month, Runs.Correction, new { kind = PayRunKinds.Correction }));
            });
        }

        await DoAsync($"{name}: the regular run is paid", () => PayOutAsync(run));
    }

    private async Task InputAsync(Story s, DateOnly month, string part, decimal amount)
    {
        var input = await y.PostAsync(y.Pay.Manager, "/api/hrm/pay-inputs", new
        {
            items = new[] { new { employmentId = Of(s).Employment, payPeriodId = await y.PeriodAsync(month), componentId = y.Components[part].Id, amount, sourceType = "bonus" } },
        }, Ct);
        Assert.True(input.Status is HttpStatusCode.Created or HttpStatusCode.OK, input.Body);
    }

    private async Task<Guid> MakeAsync(DateOnly month, string kind, object extra, Guid? user = null)
    {
        var body = JsonSerializer.SerializeToNode(extra, JsonSerializerOptions.Web)!.AsObject();
        body["payGroupId"] = y.Pay.Group.ToString();
        body["payPeriodId"] = (await y.PeriodAsync(month)).ToString();
        var created = await y.PostAsync(user ?? y.Pay.Manager, PayRuns, body.ToJsonString(), Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var run = created.Json.GetProperty("id").GetGuid();
        _open.Add((run, month, kind));
        return run;
    }

    private async Task CalculateAsync(Guid run, string action = "calculate", object? body = null)
    {
        y.Tick();
        await y.Pay.AskAsync(run, action, body);
        await y.RunQueuedAsync();
        var summary = await y.Pay.SummaryAsync(run);
        Assert.True(summary.GetProperty("status").GetString() == "calculated", summary.ToString());
    }

    private async Task LockAsync(Guid run)
    {
        var validated = await y.PostAsync(y.Pay.Manager, $"{PayRuns}/{run}/validate", null, Ct);
        Assert.True(validated.Status == HttpStatusCode.OK && validated.Json.GetProperty("passed").GetBoolean(), validated.Body);
        await SetupIsRightAsync(run);
        var review = await y.PostAsync(y.Pay.Manager, $"{PayRuns}/{run}/review", new { }, Ct);
        Assert.True(review.Status == HttpStatusCode.Accepted, review.Body);
        await y.ApproveAsync(run);
        var locked = await y.PostAsync(y.Pay.Manager, $"{PayRuns}/{run}/lock", null, Ct);
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
    }

    /// <summary>
    /// The story of what is missing in a set-up (G6, CR-233, R-3280, R-3284): the company's pay parts are complete, so no warning of a missing part appears in any run of the year but for the one salary abroad that
    /// holds no income tax; its line manager is employed and in no
    /// pay group, which the first regular run says, somebody accepts with a reason, and no later run of the year asks again.
    /// </summary>
    private async Task SetupIsRightAsync(Guid run)
    {
        var flags = await y.Harness.GetAsync(y.Pay.Manager, $"{PayRuns}/{run}/flags", Ct);
        Assert.True(flags.Status == HttpStatusCode.OK, flags.Body);
        var abroad = y.Script.People.Where(p => p.Abroad && y.People.ContainsKey(p.Key)).Select(p => y.People[p.Key].Employment).ToHashSet();
        foreach (var item in flags.Json.GetProperty("items").EnumerateArray())
        {
            // The one salary abroad holds no income tax, although the company's tax rule is for everybody: exactly that is said, about exactly that person.
            var said = item.GetProperty("flags").EnumerateArray().Select(f => f.GetString()!).Where(f => SetupFlags.Contains(f)).ToList();
            Assert.Equal(abroad.Contains(item.GetProperty("employmentId").GetGuid()) ? [PayFlags.TaxComponentMissing] : [], said);
        }

        if (flags.Json.GetProperty("outside") is not { ValueKind: JsonValueKind.Object } outside)
        {
            return; // only a regular run asks who is left out
        }

        var named = outside.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("employmentId").GetGuid()).ToList();
        Assert.Equal(_managerAccepted ? [] : [y.ManagerEmployment], named);
        if (!_managerAccepted)
        {
            var accepted = await y.PostAsync(y.Checker, $"{PayRuns}/{run}/flags/resolve", new { action = "accept", employmentIds = named, flag = PayFlags.NotInPayGroup, reason = "TEST the manager is paid by the owner" }, Ct);
            Assert.True(accepted.Status == HttpStatusCode.OK, accepted.Body);
            _managerAccepted = true;
        }
    }

    /// <summary>The batches of a locked run are made and validated, each bank file is downloaded, and every line is marked paid.</summary>
    private async Task PayOutAsync(Guid run)
    {
        var made = await y.PostAsync(y.Officer, $"{PayRuns}/{run}/payment-batches", new { companyBankAccountId = y.CompanyAccount, templateId = y.BankFileTemplate }, Ct);
        Assert.True(made.Status == HttpStatusCode.OK, made.Body);
        foreach (var batch in await IdsAsync("select coalesce(array_agg(id order by payment_mode, id), '{}') from hrm.payment_batches where pay_run_id = $1 and status <> 'cancelled'", run))
        {
            var validated = await y.PostAsync(y.Officer, $"/api/hrm/payment-batches/{batch}/validate", null, Ct);
            Assert.True(validated.Status == HttpStatusCode.OK && validated.Json.GetProperty("passed").GetBoolean(), validated.Body);
            if (await y.Harness.ScalarAsync<string>("select payment_mode from hrm.payment_batches where id = $1", Ct, batch) == "bank_transfer")
            {
                // The bank file is downloaded, sent, and the bank answers for every reference in it.
                var file = await y.PostAsync(y.Officer, $"/api/hrm/payment-batches/{batch}/download", null, Ct);
                Assert.True(file.Status == HttpStatusCode.OK, file.Body);
                var text = (await y.Harness.GetAsync(y.Officer, $"/api/doc/attachments/{file.Json.GetProperty("fileId").GetGuid()}/content", Ct)).Body;
                Files.Bank[batch] = text;
                var reply = new StringBuilder("reference,status,bank_reference,reason,date\n");
                var n = 0;
                foreach (var reference in text.Split('\n').Where(l => l.StartsWith('D')).Select(l => l[1..29].Trim()))
                {
                    reply.Append(System.Globalization.CultureInfo.InvariantCulture, $"{reference},paid,BK-{++n},,{Iso(y.Pay.Today)}\n");
                }

                var imported = await y.PostAsync(y.Marker, $"/api/hrm/payment-batches/{batch}/status-import", new { content = reply.ToString(), fileName = "reply.csv" }, Ct);
                Assert.True(imported.Status == HttpStatusCode.OK && imported.Json.GetProperty("failed").GetInt32() == 0, imported.Body);
                continue;
            }

            foreach (var line in await IdsAsync("select coalesce(array_agg(id order by id), '{}') from hrm.payment_lines where batch_id = $1", batch))
            {
                var marked = await y.PostAsync(y.Marker, $"/api/hrm/payment-lines/{line}/mark", new { status = "paid" }, Ct);
                Assert.True(marked.Status == HttpStatusCode.OK, marked.Body);
            }
        }
    }

    /// <summary>Calculates, locks and pays an off-cycle run.</summary>
    private async Task FinishAsync(Guid run)
    {
        await CalculateAsync(run);
        await LockAsync(run);
        await PayOutAsync(run);
    }

    private Task<Guid[]> IdsAsync(string sql, params object?[] values) => y.Harness.ScalarAsync<Guid[]>(sql, Ct, values);

    private async Task SettleAsync(Story s, DateOnly month)
    {
        const string settlements = SettlementRig.Settlements;
        var separation = await y.Harness.ScalarAsync<Guid>("select id from hrm.separations where employment_id = $1 and status = 'completed'", Ct, Of(s).Employment);
        var id = await y.CreatedAsync(settlements, new { separationId = separation }, y.Asker);
        var run = await y.Harness.ScalarAsync<Guid>("select pay_run_id from hrm.final_settlements where id = $1", Ct, id);
        _open.Add((run, month, Runs.Settlement));
        var detail = await y.Harness.GetAsync(y.Asker, $"{settlements}/{id}", Ct);
        foreach (var item in detail.Json.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("source").GetString() == "loans"))
        {
            var recovered = await y.PostAsync(y.Asker, $"{settlements}/{id}/items/{item.GetProperty("id").GetGuid()}/resolve", new { resolution = "recovered" }, Ct);
            Assert.True(recovered.Status == HttpStatusCode.OK, recovered.Body);
        }

        var calculated = await y.PostAsync(y.Asker, $"{settlements}/{id}/calculate", new { }, Ct);
        Assert.True(calculated.Status == HttpStatusCode.OK, calculated.Body);
        await CalculateAsync(run);
        var sent = await y.PostAsync(y.Asker, $"{settlements}/{id}/submit", new { }, Ct);
        Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
        await y.ApproveAsync(id);
        Assert.Equal("approved", await y.Harness.ScalarAsync<string>("select status from hrm.final_settlements where id = $1", Ct, id));
        await LockAsync(run);
        await PayOutAsync(run);
    }

    // ------------------------------------------------------------------ journal, close and year ends

    /// <summary>The month's accounting events are mapped to TEST accounts and exported; every run that is paid and posted is closed, the regular run (which closes the period) last.</summary>
    private async Task PostAndCloseAsync(DateOnly month)
    {
        var waiting = await y.Harness.GetAsync(y.Hr, $"/api/hrm/journals/waiting?companyId={y.Company}", Ct);
        Assert.True(waiting.Status == HttpStatusCode.OK, waiting.Body);
        await MapAsync([.. waiting.Json.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("id").GetGuid())]);
        foreach (var (run, _, _) in _open.ToList())
        {
            if (await StatusAsync(run) == "paid")
            {
                var exported = await y.PostAsync(y.Hr, $"{PayRuns}/{run}/journal/export", new { format = "neutral_csv" }, Ct);
                Assert.True(exported.Status == HttpStatusCode.OK, exported.Body);
                await KeepJournalAsync(month, exported.Json);
            }
        }

        // What is not a run's (loans paid out, claims, liabilities, reversals) goes out together, one file per currency as the export asks (an event in an unknown currency is a finding of invariant 7).
        foreach (var currency in await y.Harness.ScalarAsync<string[]>("""
            select coalesce(array_agg(distinct currency_code::text), '{}') from itg.accounting_events e where company_id = $1 and source_type <> 'hrm.pay_run'
            and not exists (select 1 from itg.accounting_event_exports x where x.event_id = e.id)
            """, Ct, y.Company))
        {
            var events = await IdsAsync("""
                select array_agg(id order by event_date, id) from itg.accounting_events e where company_id = $1 and currency_code = $2 and source_type <> 'hrm.pay_run'
                and not exists (select 1 from itg.accounting_event_exports x where x.event_id = e.id)
                """, y.Company, currency);
            var exported = await y.PostAsync(y.Hr, "/api/hrm/journals/exports", new { companyId = y.Company, eventIds = events, format = "neutral_csv" }, Ct);
            Assert.True(exported.Status == HttpStatusCode.OK, exported.Body);
            await KeepJournalAsync(month, exported.Json);
        }

        foreach (var item in _open.OrderBy(r => r.Month).ThenBy(r => r.Kind == Runs.Regular ? 1 : 0).ToList())
        {
            if (await StatusAsync(item.Run) == "posted")
            {
                var closed = await y.PostAsync(y.Hr, $"{PayRuns}/{item.Run}/close", null, Ct);
                Assert.True(closed.Status == HttpStatusCode.OK, closed.Body);
                _open.Remove(item);
            }
        }
    }

    private async Task KeepJournalAsync(DateOnly month, JsonElement export)
    {
        var id = (export.TryGetProperty("export", out var inner) ? inner : export).GetProperty("id").GetGuid();
        var file = await y.Harness.GetAsync(y.Hr, $"/api/hrm/journals/exports/{id}/file?companyId={y.Company}", Ct);
        Assert.True(file.Status == HttpStatusCode.OK, file.Body);
        Files.Journals.Add(new JournalFile(month, id, file.Body));
    }

    private Task<string> StatusAsync(Guid run) => y.Harness.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, run);

    /// <summary>The customer's mapping of everything the preview says is not mapped: debit account D-key, credit account C-key.</summary>
    private async Task MapAsync(Guid[] events)
    {
        if (events.Length == 0)
        {
            return;
        }

        var preview = await y.PostAsync(y.Hr, "/api/hrm/journals/preview", new { companyId = y.Company, eventIds = events }, Ct);
        Assert.True(preview.Status == HttpStatusCode.OK, preview.Body);
        foreach (var missing in preview.Json.GetProperty("unmapped").EnumerateArray())
        {
            var (kind, key) = (missing.GetProperty("kind").GetString()!, missing.GetProperty("key").GetString()!);
            await y.Harness.ExecAsync("""
                insert into itg.account_mappings (id, company_id, source_kind, source_key, allocation_key, debit_account, credit_account, created_at, created_by, updated_at, updated_by)
                select $1, $2, $3, $4, null, 'D-' || $4, 'C-' || $4, now(), $5, now(), $5
                where not exists (select 1 from itg.account_mappings where company_id = $2 and source_kind = $3 and source_key = $4 and allocation_key is null)
                """, Ct, Guid.CreateVersion7(), y.Company, kind, key, y.Hr);
        }
    }

    /// <summary>Asks for everybody's certificate of the tax year; the real job makes the PDFs and stores the figures.</summary>
    private async Task CertificatesAsync(int taxYear, bool regenerate)
    {
        var asked = await y.PostAsync(y.Hr, "/api/hrm/tax-certificates/generate", regenerate
            ? (object)new { companyId = y.Company, taxYear, regenerate, reason = "TEST the year is closed" }
            : new { companyId = y.Company, taxYear }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        await y.RunQueuedAsync();
        var failed = await y.Harness.ScalarAsync<long>("select count(*) from job.runs r join job.definitions d on d.id = r.definition_id where d.code = 'hrm.tax_certificates_generate' and r.status <> 'succeeded'", Ct);
        Assert.True(failed == 0, "a certificate job failed");
    }

    private async Task FundYearEndAsync(DateOnly yearEnd) =>
        await y.ApproveHeldAsync(await y.PostAsync(y.Asker, "/api/hrm/pf/allocations", new
        {
            companyId = y.Company, schemeCode = YearCompany.FundScheme, ratePercent = TestRules.FundProfitPercent, date = Iso(yearEnd), reason = "TEST year end",
        }, Ct), y.Checker);

    private async Task CompanyFundAsync(DateOnly yearEnd)
    {
        var proof = await UploadAsync(y.Finance, y.Company);
        var draft = await y.PostAsync(y.Finance, "/api/hrm/company-funds", new
        {
            companyId = y.Company, fundCode = YearCompany.CompanyFund, periodStart = Iso(yearEnd.AddDays(1).AddYears(-1)), periodEnd = Iso(yearEnd), baseKind = "test_profit", baseAmount = TestRules.CompanyFundBase,
            currencyCode = y.Currency, baseSource = "TEST audited accounts", fileIds = new[] { proof },
        }, Ct);
        Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
        var id = draft.Json.GetProperty("row").GetProperty("id").GetGuid();
        foreach (var step in new[] { "approve", "lock" })
        {
            var done = await y.PostAsync(y.SecondFinance, $"/api/hrm/company-funds/{id}/{step}", new { }, Ct);
            Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        }
    }

    private async Task<Guid> UploadAsync(Guid user, Guid company)
    {
        using var client = TenancyFixture.Client(y.Harness.App, TenancyFixture.HostOf(y.Harness.Code), y.Harness.Token(user));
        using var form = new MultipartFormDataContent { { new StringContent("hrm.company_contributions"), "OwnerType" }, { new StringContent(company.ToString()), "OwnerId" }, { new StringContent("true"), "IsSensitive" } };
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes("%PDF-1.7\nTEST audited accounts\n"));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "File", "accounts.pdf");
        using var response = await client.PostAsync(new Uri("/api/doc/attachments", UriKind.Relative), form, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, text);
        return JsonDocument.Parse(text).RootElement.GetProperty("id").GetGuid();
    }
}
