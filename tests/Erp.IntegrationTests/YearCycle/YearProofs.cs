using Erp.IntegrationTests.Load;
using Erp.IntegrationTests.Tenancy;
using Npgsql;

namespace Erp.IntegrationTests.YearCycle;

/// <summary>
/// One stored figure broken on purpose (R-2114): the invariant that must notice, whose figure, the month asked about and what the finding must name. <paramref name="Break"/> gives the
/// statements that forge the rows; <paramref name="BreakFile"/> forges a file instead; <paramref name="Silent"/> is an invariant that must not notice it, which shows why another is needed;
/// <paramref name="AtTheEnd"/>: added to a month long closed, found when the closed months are asked again. A person named "(second company)" is broken and looked for there.
/// </summary>
internal sealed record Proof(
    string Invariant, string Name, string Person, DateOnly Month, string Figure, Func<YearCompany, IEnumerable<(string Sql, object[] Values)>>? Break = null, Func<YearFiles, YearFiles>? BreakFile = null, string? Silent = null, bool AtTheEnd = false)
{
    /// <summary>Whether the figure is one of the second company (R-2371).</summary>
    public bool InSecond => Person.EndsWith(MonthCheck.Second, StringComparison.Ordinal);
}

/// <summary>
/// The proofs that every invariant can fail (R-2114). Each breaks rows as the server's administrator with the database's own rules switched off, inside a transaction that is rolled back,
/// reads the facts on that connection and asks the same invariants the simulation is judged by. What counts is a finding that was not there before the break.
/// </summary>
internal static partial class YearProofs
{
    private static readonly DateOnly August = YearScript.Day(2031, 8, 1);
    private static readonly DateOnly December = YearScript.Day(2031, 12, 1);
    private static readonly DateOnly January = YearScript.Day(2032, 1, 1);
    private static readonly DateOnly June = YearScript.Day(2032, 6, 1);

    /// <summary>The result of a person in a month's regular run, as a subquery ($1 employment, $2 month).</summary>
    private const string Result = "(select x.id from hrm.pay_results x join hrm.pay_runs r on r.id = x.pay_run_id join hrm.pay_periods p on p.id = x.pay_period_id where x.employment_id = $1 and p.start_date = $2 and r.kind = 'regular')";

    /// <summary>Proofs that need only the first two months and the people of the small script.</summary>
    public static IReadOnlyList<Proof> OfTwoMonths { get; } =
    [
        new("1a", "a total raised by one", "STEADY", August, "gross pay (sum of the earnings)", y => [($"update hrm.pay_results set gross = gross + 1 where id = {Result}", [Id(y, "STEADY"), August])]),
        new("1a", "a line lost", "UNPAID", August, "deductions (sum of the deductions)", y => [($"delete from hrm.pay_result_lines where result_id = {Result} and component_id = $3", [Id(y, "UNPAID"), August, y.Components[Parts.Welfare].Id])]),
        new("1b", "a payslip forged together with its totals", "LEAVE", August, "BASIC", y => Forged(y, "LEAVE", August), Silent: "1a"),
        new("1b", "a working paper exchanged", "LEAVE", August, "fingerprint of the working paper",
            y => [("update hrm.pay_run_employees e set snapshot_hash = sha256('other'::bytea) from hrm.pay_runs r, hrm.pay_periods p where r.id = e.pay_run_id and p.id = r.pay_period_id and e.employment_id = $1 and p.start_date = $2", [Id(y, "LEAVE"), August])]),
        new("1c", "a payslip forged together with its totals", "LEAVE", August, "BASIC", y => Forged(y, "LEAVE", August), Silent: "1a"),
        new("2", "somebody paid a hundred too little, the batch total adjusted", "UNPAID", August, "paid by the regular run", y =>
        [
            ($"update hrm.payment_batches set total_amount = total_amount - 100 where id = (select batch_id from hrm.payment_lines where result_id = {Result} limit 1)", [Id(y, "UNPAID"), August]),
            ($"update hrm.payment_lines set amount = amount - 100 where id = (select id from hrm.payment_lines where result_id = {Result} order by id limit 1)", [Id(y, "UNPAID"), August]),
        ]),
        new("2", "a payment that vanished", "STEADY", August, "all payments for the payslip", y => [($"delete from hrm.payment_lines where result_id = {Result}", [Id(y, "STEADY"), August])]),
        new("2", "a bank file that names another amount", "STEADY", August, "amount in the bank file", BreakFile: f => f.With(bank: text => string.Join('\n', text.Split('\n').Select(l => l.StartsWith('D') ? l[..^12] + "000000000001" : l)))),
        new("2", "a bank file that names another account", "LEAVE", August, "sent by the regular run into account",
            BreakFile: f => f.With(bank: text => string.Join('\n', text.Split('\n').Select(l => l.StartsWith('D') ? l[..29] + "PK00TEST0000000000000001" + l[53..] : l)))),
        new("3", "a recovery written a rupee short in the ledger", "STEADY", August, "still owed on the loan",
            y => [("update hrm.loan_transactions t set amount = amount + 1 from hrm.loans l where l.id = t.loan_id and l.employment_id = $1 and t.kind = 'recovery' and t.id = (select min(id::text)::uuid from hrm.loan_transactions where loan_id = l.id and kind = 'recovery')", [Id(y, "STEADY")])]),
        new("3", "an installment with other interest", "STEADY", August, "interest taken by this month's payroll",
            y => [("update hrm.loan_installments i set interest_amount = interest_amount + 5 from hrm.loans l, hrm.pay_periods p where l.id = i.loan_id and p.id = i.pay_period_id and l.employment_id = $1 and p.start_date = $2", [Id(y, "STEADY"), August])]),
        new("4", "a day of leave taken off the books", "LEAVE", August, "ANNUAL leave 2031: usage of 2031-08-11", y => [("update hrm.leave_ledger set quantity = quantity + 1 where employment_id = $1 and kind = 'usage' and entry_date = '2031-08-11'", [Id(y, "LEAVE")])]),
        new("4", "a month's leave never earned", "UNPAID", August, "ANNUAL leave 2031: balance at the month's end", y => [("delete from hrm.leave_ledger where employment_id = $1 and kind = 'accrual' and entry_date = '2031-08-31'", [Id(y, "UNPAID")])]),
        new("5", "tax of the month taken fifty too low", "UNPAID", August, "tax of the month",
            y => [($"update hrm.pay_result_lines set amount = amount - 50 where result_id = {Result} and component_id = $3", [Id(y, "UNPAID"), August, y.Components[Parts.Tax].Id])]),
        new("5", "a wrong year to date on the payslip", "STEADY", August, "year-to-date tax written on the payslip", y => [($"update hrm.pay_results set tax_ytd = tax_ytd + 1 where id = {Result}", [Id(y, "STEADY"), August])]),
        new("6", "a contribution posted twice to the fund", "STEADY", August, "fund account: own share posted", y =>
        [
            ("""
             insert into hrm.provident_fund_ledger (id, company_id, account_id, entry_date, kind, amount, source_type, source_id, created_at, created_by)
             select gen_random_uuid(), l.company_id, l.account_id, l.entry_date, l.kind, l.amount, 'test.twice', gen_random_uuid(), l.created_at, l.created_by from hrm.provident_fund_ledger l
             join hrm.provident_fund_accounts a on a.id = l.account_id where a.employment_id = $1 and l.kind = 'employee_contribution' and l.entry_date between '2031-08-01' and '2031-08-31'
             """, [Id(y, "STEADY")]),
        ]),
        new("6", "an amount set aside that is not the rule's", "LEAVE", August, "set aside for gratuity",
            y => [("update hrm.liability_accruals a set balance = balance + 10 from hrm.pay_periods p where p.id = a.pay_period_id and a.employment_id = $1 and a.kind = 'gratuity' and p.start_date <= $2", [Id(y, "LEAVE"), August])]),
        new("7", "a component left out of the recorded journal", "the company", August, "journal of the month: BASIC", y =>
        [
            ("""
             update itg.accounting_events e set lines = jsonb_set(e.lines, '{facts}', (select jsonb_agg(f) from jsonb_array_elements(e.lines->'facts') f where f->>'key' <> $1))
             where e.source_type = 'hrm.pay_run' and e.event_date = '2031-08-31'
             """, [y.Components[Parts.Basic].Code]),
        ]),
        new("7", "a cost that lost its department", "the company", August, "journal by department: BASIC of the main department", _ =>
        [
            ("""
             update itg.accounting_events e set lines = jsonb_set(e.lines, '{facts}', (select jsonb_agg(f || '{"allocation": null}') from jsonb_array_elements(e.lines->'facts') f))
             where e.source_type = 'hrm.pay_run' and e.event_date = '2031-08-31'
             """, []),
        ]),
        new("7", "a payroll recorded again under another name", "the company", August, "journal: an entry nobody expects, hrm.loan.receipt " + Parts.Basic, y =>
        [
            ("""
             insert into itg.accounting_events select (jsonb_populate_record(e, jsonb_build_object('id', gen_random_uuid(), 'source_id', gen_random_uuid(), 'source_type', 'hrm.loan.receipt'))).* from itg.accounting_events e
             where e.source_type = 'hrm.pay_run' and e.event_date = '2031-08-31' and e.company_id = $1
             """, [y.Company]),
        ]),
        new("7", "a journal file that does not balance", "the company", August, "debit equals credit", BreakFile: f => f.With(journal: text => string.Join('\n', text.Split('\n').Where((_, n) => n != 1)))),
        new("11", "a journal that names another tax than the payslips", "the company", August, "tie-out, income tax: payslips and journal", y =>
        [
            ("""
             update itg.accounting_events e set lines = jsonb_set(e.lines, '{facts}', (select jsonb_agg(case when f->>'key' = $1 then jsonb_set(f, '{amount}', to_jsonb(((f->>'amount')::numeric + 1)::text)) else f end) from jsonb_array_elements(e.lines->'facts') f))
             where e.source_type = 'hrm.pay_run' and e.event_date = '2031-08-31'
             """, [y.Components[Parts.Tax].Code]),
        ]),
        new("8", "a closed payslip changed by one paisa", "STEADY", August, "payslip line of Jul 2031",
            y => [($"update hrm.pay_result_lines set amount = amount + 0.01 where result_id = {Result} and component_id = $3", [Id(y, "STEADY"), YearScript.First, y.Components[Parts.House].Id])]),
        new("8", "an old leave entry removed", "UNPAID", August, "leave ledger entry of Jul 2031", y => [("delete from hrm.leave_ledger where employment_id = $1 and kind = 'opening'", [Id(y, "UNPAID")])]),
    ];

    /// <summary>Proofs that need the whole fourteen months.</summary>
    public static IReadOnlyList<Proof> OfTheYear { get; } =
    [
        new("2", "a held salary paid as well", "HELD", YearScript.Day(2032, 3, 1), "paid for a held payslip", y =>
        [
            ($"""
              insert into hrm.payment_lines (id, company_id, batch_id, batch_status, result_id, source_run_id, amount, status, payment_reference, created_at, created_by, updated_at, updated_by)
              select gen_random_uuid(), l.company_id, l.batch_id, l.batch_status, x.id, l.source_run_id, x.net, 'paid', 'TWICE', now(), l.created_by, now(), l.created_by from hrm.pay_results x, hrm.payment_lines l
              where x.id = {Result} and l.source_run_id = x.pay_run_id limit 1
              """, [Id(y, "HELD"), YearScript.Day(2032, 3, 1)]),
        ]),
        new("4", "carried leave that never expires", "RAISE", January, "last day to use it",
            y => [("update hrm.leave_ledger set expires_on = '2032-12-31' where employment_id = $1 and kind = 'carry_forward' and entry_date = '2032-01-01'", [Id(y, "RAISE")])]),
        new("5", "a certificate that shows other pay", "JOINER", June, "tax certificate 2031: gross pay",
            y => [("update hrm.statutory_returns set figures = jsonb_set(figures, '{gross}', '\"1.0000\"') where employment_id = $1 and tax_year = 2031 and version_no = 2", [Id(y, "JOINER")])]),
        new("5", "a certificate that was never made final", "JOINER", June, "tax certificate 2031", y => [("delete from hrm.statutory_returns where employment_id = $1 and version_no = 2", [Id(y, "JOINER")])]),
        new("6", "the year's profit credited twice over", "STEADY", June, "fund account: profit of the year",
            y => [("update hrm.provident_fund_ledger l set amount = amount * 2 from hrm.provident_fund_accounts a where a.id = l.account_id and a.employment_id = $1 and l.kind = 'profit'", [Id(y, "STEADY")])]),
        new("6", "the company fund entered with another liability", "the company", June, "company fund: liability of the year", _ => [("update hrm.company_contributions set liability = liability + 1", [])]),
        new("7", "a claim recorded with twice its amount", "CLAIMS", YearScript.Day(2031, 11, 1), "journal: claims approved", _ =>
        [
            ("""
             update itg.accounting_events e set lines = jsonb_set(e.lines, '{facts}', (select jsonb_agg(jsonb_set(f, '{amount}', to_jsonb(((f->>'amount')::numeric * 2)::text))) from jsonb_array_elements(e.lines->'facts') f))
             where e.source_type = 'hrm.expense_claim.approved' and e.event_date between '2031-11-01' and '2031-11-30'
             """, []),
        ]),
        new("1a", "a line added to a payslip long closed", "STEADY", August, "gross pay (sum of the earnings)", y =>
        [
            ($"insert into hrm.pay_result_lines select (jsonb_populate_record(l, jsonb_build_object('id', gen_random_uuid()))).* from hrm.pay_result_lines l where l.result_id = {Result} and l.component_id = $3", [Id(y, "STEADY"), August, y.Components[Parts.House].Id]),
        ], AtTheEnd: true),
        new("2", "a salary paid a second time long after", "STEADY", August, "all payments for the payslip", y =>
        [
            ($"insert into hrm.payment_lines select (jsonb_populate_record(l, jsonb_build_object('id', gen_random_uuid(), 'bank_account_id', gen_random_uuid(), 'payment_reference', 'TWICE'))).* from hrm.payment_lines l where l.result_id = {Result}", [Id(y, "STEADY"), August]),
        ], AtTheEnd: true),
        new("7", "a month's payroll recorded a second time long after", "the company", August, "journal of the month: BASIC", _ =>
        [
            ("""
             insert into itg.accounting_events select (jsonb_populate_record(e, jsonb_build_object('id', gen_random_uuid(), 'source_id', gen_random_uuid()))).* from itg.accounting_events e
             where e.source_type = 'hrm.pay_run' and e.event_date = '2031-08-31'
             """, []),
        ], AtTheEnd: true),
        new("8", "a locked attendance day changed", "CLOCK", YearScript.Day(2032, 8, 1), "attendance day of Dec 2031",
            y => [("update hrm.attendance_days set worked_minutes = worked_minutes + 1 where employment_id = $1 and work_date = '2031-12-10'", [Id(y, "CLOCK")])]),
        new("8", "an exported journal exchanged", "the company", YearScript.Day(2032, 8, 1), "journal export of Dec 2031",
            y => [("update doc.files d set checksum = 'other' from itg.journal_exports e where d.id = e.file_id and e.company_id = $1 and e.period_to between $2 and $3", [y.Company, December, YearScript.MonthEnd(December)])]),
        new("8", "an issued tax certificate exchanged", "RAISE", YearScript.Day(2032, 8, 1), "tax certificate of Jun 2032",
            y => [("update doc.files d set checksum = 'other' from hrm.statutory_returns s where d.id = s.file_id and s.employment_id = $1", [Id(y, "RAISE")])]),
    ];

    public static Proof Find(string invariant, string name) => OfTwoMonths.Concat(OfTheYear).Concat(OfPartTwo).Concat(OfMedical).Concat(OfLeftOut).Single(p => p.Invariant == invariant && p.Name == name);

    private static Guid Id(YearCompany y, string person) => y.People[person].Employment;

    /// <summary>Ten more on the basic, on the payslip's totals and on the run's: every addition still agrees.</summary>
    private static IEnumerable<(string, object[])> Forged(YearCompany y, string person, DateOnly month, string part = Parts.Basic) =>
    [
        ($"update hrm.pay_result_lines set amount = amount + 10 where result_id = {Result} and component_id = $3 and period_start is null", [Id(y, person), month, y.Components[part].Id]),
        ($"update hrm.pay_runs set total_gross = total_gross + 10, total_net = total_net + 10 where id = (select pay_run_id from hrm.pay_results where id = {Result})", [Id(y, person), month]),
        ($"update hrm.pay_results set gross = gross + 10, net = net + 10 where id = {Result}", [Id(y, person), month]),
    ];

    /// <summary>The stored rows with the break in place, read inside the transaction that is then rolled back.</summary>
    public static async Task<YearFacts> BrokenAsync(TenancyFixture fx, YearCompany y, Proof proof)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var c = await LoadGenerator.AdministratorAsync(fx, y.Harness.Code);
        if (proof.Break is null)
        {
            return await YearFacts.ReadAsync(c, y);
        }

        await using var tx = await c.BeginTransactionAsync(ct);
        await using (var off = new NpgsqlCommand("set local session_replication_role = replica", c))
        {
            await off.ExecuteNonQueryAsync(ct);
        }

        foreach (var (sql, values) in proof.Break(y))
        {
#pragma warning disable CA2100 // fixed test SQL
            await using var command = new NpgsqlCommand(sql, c);
#pragma warning restore CA2100
            foreach (var value in values)
            {
                command.Parameters.Add(new NpgsqlParameter { Value = value });
            }

            Assert.True(await command.ExecuteNonQueryAsync(ct) > 0, $"the break \"{proof.Name}\" changed no row");
        }

        var facts = await YearFacts.ReadAsync(c, y);
        await tx.RollbackAsync(ct);
        return facts;
    }

    /// <summary>Breaks the figure and asks: the invariant must name the person, the month and the figure; and before the break it must not have.</summary>
    public static async Task HoldsAsync(TenancyFixture fx, YearCompany y, YearInvariants invariants, YearFiles files, YearFacts intact, Proof proof)
    {
        var broken = await BrokenAsync(fx, y, proof);
        IReadOnlyList<MonthCheck> Asked(YearFacts f, YearFiles filed) => proof.AtTheEnd ? invariants.Again(f, filed) : invariants.After(proof.Month, f, filed, remember: false);
        var before = Asked(intact, files).SelectMany(c => c.Findings).ToHashSet();
        var found = Asked(broken, proof.BreakFile is { } forge ? forge(files) : files).SelectMany(c => c.Findings).Where(f => !before.Contains(f)).ToList();
        Assert.True(found.Any(f => f.Invariant == proof.Invariant && f.Person == proof.Person && f.Month == proof.Month && f.Figure.Contains(proof.Figure, StringComparison.Ordinal)),
            $"invariant {proof.Invariant} did not notice \"{proof.Name}\" ({proof.Person}, {YearScript.Name(proof.Month)}, {proof.Figure}). It found:{Environment.NewLine}{string.Join(Environment.NewLine, found.Take(20))}");
        if (proof.Silent is { } other)
        {
            Assert.DoesNotContain(found, f => f.Invariant == other);
        }
    }
}
