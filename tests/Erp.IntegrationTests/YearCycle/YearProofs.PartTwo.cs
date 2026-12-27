namespace Erp.IntegrationTests.YearCycle;

/// <summary>The proofs of the second part (slice S1.83c): trips and cards, pay in a second currency, the second company, and the tie-out.</summary>
internal static partial class YearProofs
{
    private static readonly DateOnly September = YearScript.Day(2031, 9, 1);
    private static readonly DateOnly October = YearScript.Day(2031, 10, 1);
    private static readonly DateOnly February = YearScript.Day(2032, 2, 1);
    private static readonly DateOnly March = YearScript.Day(2032, 3, 1);
    private static readonly DateOnly April = YearScript.Day(2032, 4, 1);

    /// <summary>One more on every fact of a journal entry with this key.</summary>
    private const string OneMore = """
        update itg.accounting_events e set lines = jsonb_set(e.lines, '{facts}', (select jsonb_agg(case when f->>'key' = $1 then jsonb_set(f, '{amount}', to_jsonb(((f->>'amount')::numeric + 1)::text)) else f end) from jsonb_array_elements(e.lines->'facts') f))
        where e.source_type = $2 and e.event_date between $3 and $4 and e.company_id = $5
        and exists (select 1 from jsonb_array_elements(e.lines->'facts') f where f->>'key' = $1)
        """;

    /// <summary>The claim whose expense lies in a month ($1 employment, $2 and $3 the month's days).</summary>
    private const string Claim = "(select k.id from hrm.expense_claims k join hrm.expense_claim_lines l on l.claim_id = k.id where k.employment_id = $1 and l.expense_date between $2 and $3 limit 1)";

    public static IReadOnlyList<Proof> OfPartTwo { get; } =
    [
        // Trips and cards (check 10).
        new("10", "a travel advance written a rupee too high", "TRAVEL", September, "travel advance paid of 2031-09-04", y => Entry(y, "paid", September)),
        new("10", "money of a trip given back, but not written down", "TRAVEL", February, "travel advance still open at the month's end",
            y => [("delete from hrm.travel_advance_entries a using hrm.travel_requests r where r.id = a.request_id and r.employment_id = $1 and a.kind = 'returned'", [Id(y, "TRAVEL")])]),
        new("10", "a claim that forgets the advance", "TRAVEL", September, "claims: covered by the travel advance",
            y => [($"update hrm.expense_claims set advance_applied_total = 0 where id = {Claim}", [Id(y, "TRAVEL"), September, YearScript.MonthEnd(September)])]),
        new("10", "a claim that forgets what the company paid by card", "CARD", August, "claims: paid by the company to the card issuer",
            y => [($"update hrm.expense_claims set company_paid_total = 0 where id = {Claim}", [Id(y, "CARD"), August, YearScript.MonthEnd(August)])]),
        new("10", "a claim paid a rupee too much with the salary", "CARD", August, "claims: paid to the person",
            y => [("update hrm.pay_result_lines l set amount = amount + 1 from hrm.pay_results x, hrm.pay_periods p where x.id = l.result_id and p.id = x.pay_period_id and x.employment_id = $1 and p.start_date = $2 and l.component_id = $3", [Id(y, "CARD"), August, y.Components[Parts.Claim].Id])]),
        new("10", "a card purchase that lost its claim line", "CARD", October, "card purchase of 2031-10-14",
            y => [("update hrm.card_statement_lines set match_status = 'unmatched', match_method = null, matched_at = null, claim_line_id = null, already_reimbursed = false where employment_id = $1 and txn_date = '2031-10-14'", [Id(y, "CARD")])]),
        new("10", "a late statement that looks as if it had moved money", "CARD", June, "already paid to the person",
            y => [("update hrm.card_statement_lines set already_reimbursed = false where employment_id = $1 and txn_date = '2032-05-11'", [Id(y, "CARD")])]),
        new("10", "an advance booked with another amount", "the company", September, "journal: travel advance paid", y => Booked(y, "hrm.travel_advance.recorded", Offsets.AdvancePaid, September)),

        new("10", "a wrong card match and its correction both missing in the journal", "the company", March, "journal: entries company card of", y =>
            [("delete from itg.accounting_events where source_type = 'hrm.expense_claim.company_paid' and event_date between $1 and $2 and company_id = $3", [March, YearScript.MonthEnd(March), y.Company])]),
        new("7", "an advance given back that is booked as written off", "the company", February, "journal: an entry nobody expects, hrm.travel_advance.recorded travel_advance_written_off", y =>
        [
            ("""
             update itg.accounting_events e set lines = jsonb_set(e.lines, '{facts}', (select jsonb_agg(jsonb_set(f, '{key}', '"travel_advance_written_off"')) from jsonb_array_elements(e.lines->'facts') f))
             where e.source_type = 'hrm.travel_advance.recorded' and e.event_date between $1 and $2 and e.company_id = $3
             """, [February, YearScript.MonthEnd(February), y.Company]),
        ]),

        // Pay in the second currency: the engine asked again (1b) and the book (1c, 5, 6).
        new("1b", "converted pay forged together with its totals", "ABROAD", October, Parts.Abroad, y => Forged(y, "ABROAD", October, Parts.Abroad), Silent: "1a"),
        new("1c", "converted pay forged together with its totals", "ABROAD", October, Parts.Abroad, y => Forged(y, "ABROAD", October, Parts.Abroad), Silent: "1a"),
        new("5", "converted pay counted for the tax", "ABROAD", October, "year-to-date taxed income written on the payslip",
            y => [($"update hrm.pay_results set taxable_income_ytd = taxable_income_ytd + 100 where id = {Result}", [Id(y, "ABROAD"), October])]),

        new("1c", "the wrong exchange rate in force and the right one replaced", "the company", February, "exchange rate in force", y =>
        [
            ("update hrm.pay_period_rates x set rate = case when x.superseded_at is null then x.rate + 1 else x.rate - 1 end from hrm.pay_periods p where p.id = x.pay_period_id and p.start_date = $1 and x.company_id = $2", [February, y.Company]),
        ]),
        new("6", "nothing set aside where the wage is unknown, written down as zero", "ABROAD", August, "rows written although the wage is unknown", y =>
        [
            ("""
             insert into hrm.liability_accruals select (jsonb_populate_record(a, jsonb_build_object('id', gen_random_uuid(), 'employment_id', $1, 'movement', 0, 'balance', 0))).* from hrm.liability_accruals a
             join hrm.pay_periods p on p.id = a.pay_period_id where a.employment_id = $2 and a.kind = 'gratuity' and p.start_date = $3
             """, [Id(y, "ABROAD"), Id(y, "STEADY"), August]),
        ]),

        // The move, on both sides.
        new("3", "a loan that has moved and still stands as active", "TRANSFER", March, "state of the loan", y => [("update hrm.loans set status = 'active' where employment_id = $1", [Id(y, "TRANSFER")])]),
        new("2", "the second company's salaries paid from the first one's account", "the company" + MonthCheck.Second, March, "run is paid from", y =>
            [("update hrm.payment_batches set company_bank_account_id = (select a.id from org.company_bank_accounts a where a.company_id <> $1 limit 1) where company_id = $1 and company_bank_account_id is not null", [y.Company])]),
        new("3", "the loan taken to the second company a rupee short", "TRANSFER", March, "still owed on the loan", y => Moved(y, "transfer_out")),
        new("3", "the loan received in the second company a rupee short", "TRANSFER" + MonthCheck.Second, March, "still owed on the loan", y => Moved(y, "transfer_in")),
        new("4", "leave that never arrived in the second company", "TRANSFER" + MonthCheck.Second, March, "ANNUAL leave 2032: transfer_in of 2032-03-01",
            y => [("delete from hrm.leave_ledger where employment_id = $1 and kind = 'transfer_in'", [Id(y, "TRANSFER")])]),
        new("1c", "a payslip of the second company forged together with its totals", "TRANSFER" + MonthCheck.Second, April, Parts.Basic, y => Forged(y, "TRANSFER", April), Silent: "1a"),
        new("5", "a wrong year to date in the second company", "TRANSFER" + MonthCheck.Second, April, "year-to-date tax written on the payslip", y => [($"update hrm.pay_results set tax_ytd = tax_ytd + 1 where id = {Result}", [Id(y, "TRANSFER"), April])]),
        new("6", "the service before the move forgotten in what is set aside", "TRANSFER" + MonthCheck.Second, March, "set aside for gratuity",
            y => [("update hrm.liability_accruals a set balance = 0, movement = 0 from hrm.pay_periods p where p.id = a.pay_period_id and a.employment_id = $1 and a.kind = 'gratuity' and p.start_date = $2", [Id(y, "TRANSFER"), March])]),

        // The tie-out (check 11): one proof for each book that is held against another.
        new("11", "a bank file that sends another amount than the batch", "the company", August, "tie-out, payments sent",
            BreakFile: f => f.With(bank: text => string.Join('\n', text.Split('\n').Select(l => l.StartsWith('D') ? l[..^12] + "000000000001" : l)))),
        new("11", "a fund entry the payslips do not know", "the company", August, "tie-out, fund contributions, both shares: payslips and ledger",
            y => [("update hrm.provident_fund_ledger l set amount = amount + 1 from hrm.provident_fund_accounts a where a.id = l.account_id and a.employment_id = $1 and l.kind = 'employee_contribution' and l.entry_date between $2 and $3", [Id(y, "STEADY"), August, YearScript.MonthEnd(August)])]),
        new("11", "a loan recovered with another amount than the payslip took", "the company", August, "tie-out, loans and advances taken back: payslips and ledger",
            y => [("update hrm.loan_installments i set interest_amount = interest_amount + 1 from hrm.loans l, hrm.pay_periods p where l.id = i.loan_id and p.id = i.pay_period_id and l.employment_id = $1 and p.start_date = $2", [Id(y, "STEADY"), August])]),
        new("11", "repayments booked a second time outside the payroll's entry", "the company", August, "tie-out, loans and advances taken back: payslips and journal", y => BookedTwice(y, August)),
        new("7", "repayments booked a second time outside the payroll's entry", "the company", August, "journal: an entry nobody expects, hrm.loan.receipt receipt", y => BookedTwice(y, August)),
        new("11", "an amount set aside that the journal does not know", "the company", August, "tie-out, set aside for gratuity",
            y => [("update hrm.liability_accruals a set movement = movement + 1 from hrm.pay_periods p where p.id = a.pay_period_id and a.employment_id = $1 and a.kind = 'gratuity' and p.start_date = $2", [Id(y, "STEADY"), August])]),
        new("11", "social contributions booked with another amount", "the company", August, "tie-out, social contributions, both shares", y => Booked(y, "hrm.pay_run", y.Components[Parts.SocialEmployer].Code, August)),
        new("11", "the net of the journal another than what was sent", "the company", August, "tie-out, net pay", y => Booked(y, "hrm.pay_run", y.Components[Parts.House].Code, August)),
        new("11", "a card purchase booked with another amount", "the company", August, "tie-out, card purchases the company pays", y => Booked(y, "hrm.expense_claim.company_paid", Offsets.Card, August)),
        new("11", "a loan that leaves the first company with another amount than its ledger says", "the company", March, "tie-out, loan moved to the second company", y => Booked(y, "hrm.loan.transfer", Offsets.LoanOut, March)),
        new("11", "a loan that arrives with another amount than its ledger says", "the company" + MonthCheck.Second, March, "tie-out, loan that came from the first company", y => Booked(y, "hrm.loan.transfer", Offsets.LoanIn, March)),
        new("6", "a fund balance that arrives a rupee short in the second company", "TRANSFER" + MonthCheck.Second, March, "fund account", y => FundMoved(y, "transfer_in")),
        new("11", "a fund balance that leaves with another amount than the journal says", "the company", March, "tie-out, fund moved to the second company", y => FundMoved(y, "transfer_out")),
        new("11", "a fund balance that arrives with another amount than its ledger says", "the company" + MonthCheck.Second, March, "tie-out, fund that came from the first company", y => Booked(y, "hrm.provident_fund.transfer", Offsets.FundIn, March)),
        new("11", "a tax certificate that shows less tax than the payslips", "the company", June, "tie-out, tax certificates of the year: tax",
            y => [("update hrm.statutory_returns set figures = jsonb_set(figures, '{taxDeducted}', '\"1.0000\"') where employment_id = $1 and tax_year = 2031", [Id(y, "RAISE")])]),
    ];

    private static IEnumerable<(string, object[])> Entry(YearCompany y, string kind, DateOnly month) =>
        [("update hrm.travel_advance_entries a set amount = a.amount + 1 from hrm.travel_requests r where r.id = a.request_id and r.employment_id = $1 and a.kind = $2 and a.entry_date between $3 and $4", [Id(y, "TRAVEL"), kind, month, YearScript.MonthEnd(month)])];

    private static IEnumerable<(string, object[])> Moved(YearCompany y, string kind) =>
        [("update hrm.loan_transactions t set amount = t.amount - 1 from hrm.loans l where l.id = t.loan_id and l.employment_id = $1 and t.kind = $2", [Id(y, "TRANSFER"), kind])];

    private static IEnumerable<(string, object[])> FundMoved(YearCompany y, string kind) =>
        [("update hrm.provident_fund_ledger l set amount = l.amount - 1 from hrm.provident_fund_accounts a where a.id = l.account_id and a.employment_id = $1 and l.kind = $2", [Id(y, "TRANSFER"), kind])];

    private static IEnumerable<(string, object[])> Booked(YearCompany y, string source, string key, DateOnly month) => [(OneMore, [key, source, month, YearScript.MonthEnd(month), y.Company])];

    /// <summary>What the review of S1.83c put into the product: the payroll's loan repayments once more, as if somebody had repaid outside it (R-2440).</summary>
    private static IEnumerable<(string, object[])> BookedTwice(YearCompany y, DateOnly month) =>
    [
        ("""
         insert into itg.accounting_events select (jsonb_populate_record(e, jsonb_build_object('id', gen_random_uuid(), 'source_id', gen_random_uuid(), 'source_type', 'hrm.loan.receipt',
             'lines', jsonb_build_object('facts', jsonb_build_array(jsonb_build_object('kind', 'loan', 'key', 'receipt', 'amount', '14484.88')))))).* from itg.accounting_events e
         where e.source_type = 'hrm.pay_run' and e.event_date = $1 and e.company_id = $2 limit 1
         """, [YearScript.MonthEnd(month), y.Company]),
    ];
}
