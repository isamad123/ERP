using Npgsql;

namespace Erp.IntegrationTests.YearCycle;

/// <summary>An entry of the ledger of travel advances (paid out, used by a claim, given back): the amount as it is stored, always positive.</summary>
internal sealed record StoredAdvance(string Person, DateOnly On, string Kind, decimal Amount);

/// <summary>An expense claim as it stands: the month its expense is of, and what is approved, paid by the company, and covered by the advance.</summary>
internal sealed record StoredClaim(string Person, DateOnly Month, decimal Approved, decimal ByCompany, decimal ByAdvance, string Status, string Payment, DateOnly PaidIn);

/// <summary>A medical claim as it stands (G8): the day of the treatment, the bill, what is approved and how it is paid.</summary>
internal sealed record StoredTreatment(Guid Id, string Person, DateOnly On, decimal Billed, decimal Approved, string Way, string Status, string Payment);

/// <summary>A line of a card statement: whether it found its claim line, and whether it came after the money was paid.</summary>
internal sealed record StoredCardLine(string Person, DateOnly On, decimal Amount, string PaidBy, string Match, bool TooLate);

/// <summary>A salary held back from a month's regular run.</summary>
internal sealed record StoredHold(string Person, DateOnly Month, string Status);

/// <summary>An exchange rate of a month's payroll; one that was replaced stays in the table.</summary>
internal sealed record StoredRate(DateOnly Month, decimal Rate, bool Replaced);

/// <summary>The rows of the second part (slice S1.83c), read as the others are.</summary>
internal sealed record PartTwoFacts(IReadOnlyList<StoredAdvance> Advances, IReadOnlyList<StoredClaim> Claims, IReadOnlyList<StoredCardLine> CardLines, IReadOnlyList<StoredHold> Holds, IReadOnlyList<StoredRate> Rates, IReadOnlyList<StoredTreatment> Treatments)
{
    public static PartTwoFacts Nothing { get; } = new([], [], [], [], [], []);

    public static async Task<PartTwoFacts> ReadAsync(NpgsqlConnection c, Guid company, Func<object, string> who)
    {
        static DateOnly Day(object? value) => value is DateOnly d ? d : DateOnly.FromDateTime((DateTime)value!);
        return new PartTwoFacts(
            [.. (await YearFacts.RowsAsync(c, "select r.employment_id, a.entry_date, a.kind, a.amount from hrm.travel_advance_entries a join hrm.travel_requests r on r.id = a.request_id where a.company_id = $1 order by a.entry_date, a.id", company))
                .Select(r => new StoredAdvance(who(r[0]!), Day(r[1]), (string)r[2]!, (decimal)r[3]!))],
            [.. (await YearFacts.RowsAsync(c, """
                select k.employment_id, date_trunc('month', (select min(l.expense_date) from hrm.expense_claim_lines l where l.claim_id = k.id))::date, coalesce(k.approved_total, 0), k.company_paid_total, k.advance_applied_total,
                       k.status, k.payment_status,
                       coalesce((select p.start_date from hrm.pay_inputs i join hrm.pay_periods p on p.id = i.pay_period_id where i.source_type = 'expense_claim' and i.source_id = k.id and i.status <> 'cancelled'),
                                date_trunc('month', (select min(l.expense_date) from hrm.expense_claim_lines l where l.claim_id = k.id))::date)
                from hrm.expense_claims k where k.company_id = $1 order by k.claim_no
                """, company)).Select(r => new StoredClaim(who(r[0]!), Day(r[1]), (decimal)r[2]!, (decimal)r[3]!, (decimal)r[4]!, (string)r[5]!, (string)r[6]!, Day(r[7])))],
            [.. (await YearFacts.RowsAsync(c, """
                select coalesce(l.employment_id, '00000000-0000-0000-0000-000000000000'), l.txn_date, l.amount, s.paid_by, l.match_status, l.already_reimbursed from hrm.card_statement_lines l
                join hrm.card_statements s on s.id = l.statement_id where l.company_id = $1 order by l.txn_date, l.id
                """, company)).Select(r => new StoredCardLine(who(r[0]!), Day(r[1]), (decimal)r[2]!, (string)r[3]!, (string)r[4]!, (bool)r[5]!))],
            [.. (await YearFacts.RowsAsync(c, """
                select h.employment_id, p.start_date, h.status from hrm.salary_holds h join hrm.pay_runs r on r.id = h.held_from_run_id join hrm.pay_periods p on p.id = r.pay_period_id where h.company_id = $1
                """, company)).Select(r => new StoredHold(who(r[0]!), Day(r[1]), (string)r[2]!))],
            [.. (await YearFacts.RowsAsync(c, "select p.start_date, x.rate, x.superseded_at is not null from hrm.pay_period_rates x join hrm.pay_periods p on p.id = x.pay_period_id where x.company_id = $1 order by p.start_date, x.created_at", company))
                .Select(r => new StoredRate(Day(r[0]), (decimal)r[1]!, (bool)r[2]!))],
            [.. (await YearFacts.RowsAsync(c, """
                select k.id, e.employment_id, k.claim_date, k.amount_claimed, coalesce(k.amount_approved, 0), coalesce(k.paid_via, ''), k.status, k.payment_status from hrm.benefit_claims k
                join hrm.benefit_enrollments e on e.id = k.enrollment_id where k.company_id = $1 order by k.claim_date, k.id
                """, company)).Select(r => new StoredTreatment((Guid)r[0]!, who(r[1]!), Day(r[2]), (decimal)r[3]!, (decimal)r[4]!, (string)r[5]!, (string)r[6]!, (string)r[7]!))]);
    }
}
