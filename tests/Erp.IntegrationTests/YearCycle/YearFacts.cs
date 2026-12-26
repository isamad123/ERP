using System.Globalization;
using System.Text.Json;
using Npgsql;

namespace Erp.IntegrationTests.YearCycle;

/// <summary>A line of a stored payslip: its component by script code and, for arrears, the month it belongs to.</summary>
internal sealed record StoredLine(string Part, string Kind, DateOnly? For, decimal Amount);

/// <summary>A stored pay result with its lines and the frozen snapshot it was worked out from.</summary>
internal sealed record StoredResult(
    Guid Id, Guid RunId, string Person, DateOnly Month, string Run, int TaxYear, decimal Gross, decimal Deductions, decimal Net, decimal EmployerCost, decimal TaxableToDate, decimal TaxToDate,
    decimal SeparateIncome, decimal SeparateTax, bool Reversed, string Snapshot, byte[] SnapshotHash, IReadOnlyList<StoredLine> Lines);

/// <summary>A stored run: its month, kind and state, and the totals written at its calculation.</summary>
internal sealed record StoredRun(Guid Id, string No, DateOnly Month, string Run, string Status, string Currency, decimal Gross, decimal Net, decimal Employer, int People);

/// <summary>A live payment line: the run whose batch carries it, the result it pays and its state.</summary>
internal sealed record StoredPayment(Guid Batch, string Mode, DateOnly PaidIn, string PaidByRun, string Person, DateOnly ResultMonth, string ResultRun, decimal Amount, string Status, string Reference);

/// <summary>A payment batch with the totals written on it.</summary>
internal sealed record StoredBatch(Guid Id, string No, DateOnly Month, string Run, string Mode, decimal Total, int Lines, string PaidFrom);

/// <summary>A row of a loan: its principal, or one ledger entry, or one installment.</summary>
internal sealed record StoredLoan(Guid Id, string Person, decimal Principal, string Status);

internal sealed record StoredLoanEntry(string Person, string Kind, decimal Amount, DateOnly On);

internal sealed record StoredInstallment(string Person, int Seq, DateOnly Month, decimal Principal, decimal Interest, string Status, DateOnly? TakenIn);

internal sealed record StoredLeave(string Person, string Type, int Year, DateOnly On, string Kind, decimal Quantity, DateOnly? Expires);

internal sealed record StoredFundEntry(string Person, DateOnly On, string Kind, decimal Amount, string SourceType);

internal sealed record StoredAccrual(string Person, DateOnly Month, string Kind, int Seq, decimal Movement, decimal Balance, string Currency, bool Reversal);

/// <summary>One fact of an accounting event: what kind of amount, which component or category, which department (by the script's word) bears it.</summary>
internal sealed record StoredFact(string Kind, string Key, string Unit, decimal Amount);

/// <summary>An accounting event: what it is about and its facts.</summary>
internal sealed record StoredEvent(Guid Id, string Source, Guid SourceId, int Version, DateOnly On, string Currency, IReadOnlyList<StoredFact> Facts, Guid? Export);

internal sealed record StoredCertificate(string Person, int TaxYear, int Version, bool Provisional, IReadOnlyDictionary<string, decimal> Figures);

internal sealed record StoredCompanyFund(string Status, decimal Base, decimal Liability, Guid Id);

/// <summary>A row that is final: what it is, whose, of which month, and the hash of everything stored in it.</summary>
internal sealed record FinalRow(string What, string Person, DateOnly Month, Guid Id, string Hash);

/// <summary>
/// The stored rows of the simulated company, read with plain SQL on one connection (R-2113). No product service is asked: what is checked here is what is in the tables. Reading takes
/// the connection it is given, so a proof can break a row in a transaction, read the facts in it and roll it back.
/// </summary>
internal sealed class YearFacts
{
    public required IReadOnlyList<StoredRun> Runs { get; init; }

    public required IReadOnlyList<StoredResult> Results { get; init; }

    public required IReadOnlyList<StoredBatch> Batches { get; init; }

    public required IReadOnlyList<StoredPayment> Payments { get; init; }

    public required IReadOnlyList<StoredLoan> Loans { get; init; }

    public required IReadOnlyList<StoredLoanEntry> LoanEntries { get; init; }

    public required IReadOnlyList<StoredInstallment> Installments { get; init; }

    public required IReadOnlyList<StoredLeave> Leave { get; init; }

    public required IReadOnlyList<StoredFundEntry> Fund { get; init; }

    public required IReadOnlyList<StoredAccrual> Accruals { get; init; }

    public required IReadOnlyList<StoredEvent> Events { get; init; }

    /// <summary>Whose each expense claim is.</summary>
    public required IReadOnlyDictionary<Guid, string> Claims { get; init; }

    /// <summary>The departments' codes, as they stand in a journal file, in the script's words.</summary>
    public required IReadOnlyDictionary<string, string> UnitOfCode { get; init; }

    public required IReadOnlyList<StoredCertificate> Certificates { get; init; }

    public required IReadOnlyList<StoredCompanyFund> CompanyFunds { get; init; }

    public required IReadOnlyList<FinalRow> Final { get; init; }

    /// <summary>Trips, card statements, held salaries and exchange rates (slice S1.83c).</summary>
    public PartTwoFacts PartTwo { get; init; } = PartTwoFacts.Nothing;

    /// <summary>The currency of the company's payroll.</summary>
    public required string Currency { get; init; }

    /// <summary>A database with no row in it.</summary>
    public static YearFacts Nothing { get; } = new()
    {
        Runs = [], Results = [], Batches = [], Payments = [], Loans = [], LoanEntries = [], Installments = [], Leave = [], Fund = [], Accruals = [], Events = [], Claims = new Dictionary<Guid, string>(), UnitOfCode = new Dictionary<string, string>(), Certificates = [], CompanyFunds = [], Final = [], Currency = "TST",
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The line manager of everybody: employed, never paid by this company's payroll, not a person of the script.</summary>
    public const string Manager = "the line manager";

    /// <summary>The run kinds of the database in the book's words.</summary>
    private static string RunName(string kind) => kind switch
    {
        "regular" => YearCycle.Runs.Regular,
        "final_settlement" => YearCycle.Runs.Settlement,
        "correction" => YearCycle.Runs.Correction,
        "bonus" => YearCycle.Runs.Bonus,
        "advance" => YearCycle.Runs.Advance,
        "expense_payment" => YearCycle.Runs.Expense,
        "held_release" => YearCycle.Runs.Release,
        "early_salary" => YearCycle.Runs.Early,
        _ => kind,
    };

    public static async Task<YearFacts> ReadAsync(NpgsqlConnection c, YearCompany y)
    {
        ArgumentNullException.ThrowIfNull(c);
        ArgumentNullException.ThrowIfNull(y);
        var company = y.Company;
        var person = y.People.ToDictionary(p => p.Value.Employment, p => p.Key);
        var part = y.Components.ToDictionary(p => p.Value.Id, p => p.Key);
        var partOfCode = y.Components.ToDictionary(p => p.Value.Code, p => p.Key, StringComparer.Ordinal);
        person[y.ManagerEmployment] = Manager;
        var wordOf = y.Departments.ToDictionary(d => d.Value, d => d.Key);
        var unitOfCode = (await RowsAsync(c, "select code, id from org.org_units where company_id = $1", company)).ToDictionary(r => (string)r[0]!, r => wordOf.GetValueOrDefault((Guid)r[1]!, "(unknown department)"), StringComparer.Ordinal);
        string Who(object id) => person.GetValueOrDefault((Guid)id, "(unknown person)");

        var lines = (await RowsAsync(c, """
                select l.result_id, l.component_id, c.kind, l.period_start, l.amount from hrm.pay_result_lines l join hrm.pay_components c on c.id = l.component_id where l.company_id = $1
                """, company))
            .GroupBy(r => (Guid)r[0]!).ToDictionary(g => g.Key, g => (IReadOnlyList<StoredLine>)[.. g.Select(r => new StoredLine(part.GetValueOrDefault((Guid)r[1]!, "(unknown component)"), (string)r[2]!, Date(r[3]), (decimal)r[4]!))]);

        return new YearFacts
        {
            Currency = y.Currency,
            PartTwo = await PartTwoFacts.ReadAsync(c, company, Who),
            UnitOfCode = unitOfCode,
            Claims = (await RowsAsync(c, "select id, employment_id from hrm.expense_claims where company_id = $1", company)).ToDictionary(r => (Guid)r[0]!, r => Who(r[1]!)),
            Runs = [.. (await RowsAsync(c, """
                select r.id, r.run_no, p.start_date, r.kind, r.status, r.currency_code::text, coalesce(r.total_gross, 0), coalesce(r.total_net, 0), coalesce(r.total_employer, 0), coalesce(r.employee_count, 0)
                from hrm.pay_runs r join hrm.pay_periods p on p.id = r.pay_period_id where r.company_id = $1 order by p.start_date, r.run_no
                """, company)).Select(r => new StoredRun((Guid)r[0]!, (string)r[1]!, Date(r[2])!.Value, RunName((string)r[3]!), (string)r[4]!, ((string)r[5]!).Trim(), (decimal)r[6]!, (decimal)r[7]!, (decimal)r[8]!, (int)r[9]!))],
            Results = [.. (await RowsAsync(c, """
                select x.id, x.pay_run_id, x.employment_id, p.start_date, r.kind, x.tax_year, x.gross, x.deductions, x.net, x.employer_cost, x.taxable_income_ytd, x.tax_ytd, x.separate_taxed_income, x.separate_tax,
                       exists (select 1 from hrm.pay_result_reversals v where v.result_id = x.id), e.snapshot::text, e.snapshot_hash
                from hrm.pay_results x join hrm.pay_runs r on r.id = x.pay_run_id join hrm.pay_periods p on p.id = x.pay_period_id
                join hrm.pay_run_employees e on e.pay_run_id = x.pay_run_id and e.employment_id = x.employment_id
                where x.company_id = $1 and r.status in ('locked', 'paid', 'posted', 'closed') order by p.start_date, r.run_no
                """, company)).Select(r => new StoredResult((Guid)r[0]!, (Guid)r[1]!, Who(r[2]!), Date(r[3])!.Value, RunName((string)r[4]!), (int)r[5]!, (decimal)r[6]!, (decimal)r[7]!, (decimal)r[8]!, (decimal)r[9]!, (decimal)r[10]!,
                    (decimal)r[11]!, (decimal)r[12]!, (decimal)r[13]!, (bool)r[14]!, (string)r[15]!, (byte[])r[16]!, lines.GetValueOrDefault((Guid)r[0]!, [])))],
            Batches = [.. (await RowsAsync(c, """
                select b.id, coalesce(b.batch_no, ''), p.start_date, r.kind, b.payment_mode, b.total_amount, b.line_count,
                       case when b.payment_mode <> 'bank_transfer' then 'cash'
                            when exists (select 1 from org.company_bank_accounts a where a.id = b.company_bank_account_id and a.company_id = b.company_id) then 'the company''s own account' else 'another account' end
                from hrm.payment_batches b join hrm.pay_runs r on r.id = b.pay_run_id
                join hrm.pay_periods p on p.id = r.pay_period_id where b.company_id = $1 and b.status <> 'cancelled' order by b.batch_no
                """, company)).Select(r => new StoredBatch((Guid)r[0]!, (string)r[1]!, Date(r[2])!.Value, RunName((string)r[3]!), (string)r[4]!, (decimal)r[5]!, (int)r[6]!, (string)r[7]!))],
            Payments = [.. (await RowsAsync(c, """
                select l.batch_id, b.payment_mode, bp.start_date, br.kind, x.employment_id, sp.start_date, sr.kind, l.amount, l.status, coalesce(l.payment_reference, '')
                from hrm.payment_lines l join hrm.payment_batches b on b.id = l.batch_id join hrm.pay_runs br on br.id = b.pay_run_id join hrm.pay_periods bp on bp.id = br.pay_period_id
                join hrm.pay_results x on x.id = l.result_id join hrm.pay_runs sr on sr.id = x.pay_run_id join hrm.pay_periods sp on sp.id = sr.pay_period_id
                where l.company_id = $1 and b.status <> 'cancelled' and l.status <> 'reissued'
                """, company)).Select(r => new StoredPayment((Guid)r[0]!, (string)r[1]!, Date(r[2])!.Value, RunName((string)r[3]!), Who(r[4]!), Date(r[5])!.Value, RunName((string)r[6]!), (decimal)r[7]!, (string)r[8]!, (string)r[9]!))],
            Loans = [.. (await RowsAsync(c, "select id, employment_id, principal, status from hrm.loans where company_id = $1", company)).Select(r => new StoredLoan((Guid)r[0]!, Who(r[1]!), (decimal)r[2]!, (string)r[3]!))],
            LoanEntries = [.. (await RowsAsync(c, "select l.employment_id, t.kind, t.amount, t.txn_date from hrm.loan_transactions t join hrm.loans l on l.id = t.loan_id where t.company_id = $1 order by t.txn_date, t.id", company))
                .Select(r => new StoredLoanEntry(Who(r[0]!), (string)r[1]!, (decimal)r[2]!, Date(r[3])!.Value))],
            Installments = [.. (await RowsAsync(c, """
                select l.employment_id, i.seq, p.start_date, i.principal_amount, i.interest_amount, i.status, tp.start_date from hrm.loan_installments i join hrm.loans l on l.id = i.loan_id
                join hrm.pay_periods p on p.id = i.pay_period_id left join hrm.pay_result_lines rl on rl.id = i.pay_result_line_id left join hrm.pay_periods tp on tp.id = rl.pay_period_id
                where i.company_id = $1 order by l.employment_id, i.seq
                """, company)).Select(r => new StoredInstallment(Who(r[0]!), (int)r[1]!, Date(r[2])!.Value, (decimal)r[3]!, (decimal)r[4]!, (string)r[5]!, Date(r[6])))],
            Leave = [.. (await RowsAsync(c, """
                select l.employment_id, t.code, l.leave_year, l.entry_date, l.kind, l.quantity, l.expires_on from hrm.leave_ledger l join hrm.leave_types t on t.id = l.leave_type_id where l.company_id = $1
                order by l.entry_date, l.id
                """, company)).Select(r => new StoredLeave(Who(r[0]!), (string)r[1]!, (int)r[2]!, Date(r[3])!.Value, (string)r[4]!, (decimal)r[5]!, Date(r[6])))],
            Fund = [.. (await RowsAsync(c, """
                select a.employment_id, l.entry_date, l.kind, l.amount, coalesce(l.source_type, '') from hrm.provident_fund_ledger l join hrm.provident_fund_accounts a on a.id = l.account_id where l.company_id = $1
                order by l.entry_date, l.id
                """, company)).Select(r => new StoredFundEntry(Who(r[0]!), Date(r[1])!.Value, (string)r[2]!, (decimal)r[3]!, (string)r[4]!))],
            Accruals = [.. (await RowsAsync(c, """
                select a.employment_id, p.start_date, a.kind, a.seq, a.movement, a.balance, a.currency_code::text, a.reverses_accrual_id is not null from hrm.liability_accruals a join hrm.pay_periods p on p.id = a.pay_period_id
                where a.company_id = $1 order by p.start_date, a.kind, a.seq
                """, company)).Select(r => new StoredAccrual(Who(r[0]!), Date(r[1])!.Value, (string)r[2]!, (int)r[3]!, (decimal)r[4]!, (decimal)r[5]!, ((string)r[6]!).Trim(), (bool)r[7]!))],
            Events = [.. (await RowsAsync(c, """
                select e.id, e.source_type, e.source_id, e.posting_version, e.event_date, e.currency_code::text, e.lines::text, (select x.export_id from itg.accounting_event_exports x where x.event_id = e.id limit 1)
                from itg.accounting_events e where e.company_id = $1 order by e.event_date, e.source_type, e.source_id, e.posting_version
                """, company)).Select(r => new StoredEvent((Guid)r[0]!, (string)r[1]!, (Guid)r[2]!, (int)r[3]!, Date(r[4])!.Value, ((string)r[5]!).Trim(), FactsOf((string)r[6]!, partOfCode, unitOfCode), r[7] as Guid?))],
            Certificates = [.. (await RowsAsync(c, "select employment_id, tax_year, version_no, provisional, figures::text from hrm.statutory_returns where company_id = $1 and kind = 'certificate' order by version_no", company))
                .Select(r => new StoredCertificate(Who(r[0]!), (int)r[1]!, (int)r[2]!, (bool)r[3]!, Figures((string)r[4]!)))],
            CompanyFunds = [.. (await RowsAsync(c, "select status, base_amount, coalesce(liability, 0), id from hrm.company_contributions where company_id = $1", company))
                .Select(r => new StoredCompanyFund((string)r[0]!, (decimal)r[1]!, (decimal)r[2]!, (Guid)r[3]!))],
            Final = [.. (await RowsAsync(c, FinalRows, company)).Select(r => new FinalRow((string)r[0]!, r[1] is Guid id ? person.GetValueOrDefault(id, "the company") : "the company", Date(r[2])!.Value, (Guid)r[3]!, (string)r[4]!))],
        };
    }

    /// <summary>
    /// Every row that is final once its month is done, with the hash of the whole row as it is stored. Rows that still have a way to go (a run's own stage, a batch's status) are hashed without
    /// the columns that move forward by rule; nothing else is left out.
    /// </summary>
    private const string FinalRows = """
        with final_runs as (select r.id, r.pay_period_id, p.start_date from hrm.pay_runs r join hrm.pay_periods p on p.id = r.pay_period_id where r.company_id = $1 and r.status in ('locked', 'paid', 'posted', 'closed'))
        select 'payslip', x.employment_id, f.start_date, x.id, encode(sha256(convert_to(x::text, 'UTF8')), 'hex') from hrm.pay_results x join final_runs f on f.id = x.pay_run_id
        union all select 'payslip line', l.employment_id, f.start_date, l.id, encode(sha256(convert_to(l::text, 'UTF8')), 'hex') from hrm.pay_result_lines l join hrm.pay_results x on x.id = l.result_id join final_runs f on f.id = x.pay_run_id
        union all select 'payslip working', x.employment_id, f.start_date, t.result_id, encode(sha256(convert_to(t::text, 'UTF8')), 'hex') from hrm.pay_traces t join hrm.pay_results x on x.id = t.result_id join final_runs f on f.id = x.pay_run_id
        union all select 'payslip inputs (snapshot)', e.employment_id, f.start_date, e.id, encode(sha256(convert_to(e.snapshot::text, 'UTF8') || e.snapshot_hash), 'hex') from hrm.pay_run_employees e join final_runs f on f.id = e.pay_run_id
        union all select 'run totals', null, f.start_date, r.id, encode(sha256(convert_to(concat_ws('|', r.run_no, r.kind, r.pay_period_id, r.total_gross, r.total_net, r.total_employer, r.employee_count, r.currency_code), 'UTF8')), 'hex') from hrm.pay_runs r join final_runs f on f.id = r.id
        union all select 'payment', x.employment_id, f.start_date, l.id, encode(sha256(convert_to(concat_ws('|', l.batch_id, l.result_id, l.source_run_id, l.amount, l.payment_reference, l.status, l.bank_reference), 'UTF8')), 'hex')
            from hrm.payment_lines l join hrm.payment_batches b on b.id = l.batch_id join final_runs f on f.id = b.pay_run_id join hrm.pay_results x on x.id = l.result_id where l.status = 'paid'
        union all select 'attendance day', d.employment_id, a.period_start, d.id, encode(sha256(convert_to(d::text, 'UTF8')), 'hex') from hrm.attendance_days d join hrm.attendance_periods a on a.id = d.period_id where d.company_id = $1 and a.status = 'locked'
        union all select 'attendance period', null, a.period_start, a.id, encode(sha256(convert_to(concat_ws('|', a.period_start, a.period_end, a.status, a.locked_by_run_id, a.locked_at), 'UTF8')), 'hex') from hrm.attendance_periods a where a.company_id = $1 and a.status = 'locked'
        union all select 'closed pay period', null, p.start_date, p.id, encode(sha256(convert_to(p::text, 'UTF8')), 'hex') from hrm.pay_periods p where p.company_id = $1 and p.status = 'closed'
        union all select 'leave ledger entry', l.employment_id, date_trunc('month', l.entry_date)::date, l.id, encode(sha256(convert_to(l::text, 'UTF8')), 'hex') from hrm.leave_ledger l where l.company_id = $1
        union all select 'loan ledger entry', o.employment_id, date_trunc('month', t.txn_date)::date, t.id, encode(sha256(convert_to(t::text, 'UTF8')), 'hex') from hrm.loan_transactions t join hrm.loans o on o.id = t.loan_id where t.company_id = $1
        union all select 'fund ledger entry', a.employment_id, date_trunc('month', l.entry_date)::date, l.id, encode(sha256(convert_to(l::text, 'UTF8')), 'hex') from hrm.provident_fund_ledger l join hrm.provident_fund_accounts a on a.id = l.account_id where l.company_id = $1
        union all select 'travel advance entry', r.employment_id, date_trunc('month', t.entry_date)::date, t.id, encode(sha256(convert_to(t::text, 'UTF8')), 'hex') from hrm.travel_advance_entries t join hrm.travel_requests r on r.id = t.request_id where t.company_id = $1
        union all select 'exchange rate of the payroll', null, p.start_date, x.id, encode(sha256(convert_to(x::text, 'UTF8')), 'hex') from hrm.pay_period_rates x join hrm.pay_periods p on p.id = x.pay_period_id where x.company_id = $1 and exists (select 1 from final_runs f where f.pay_period_id = p.id)
        union all select 'accounting event', null, date_trunc('month', e.event_date)::date, e.id, encode(sha256(convert_to(e::text, 'UTF8')), 'hex') from itg.accounting_events e where e.company_id = $1
        union all select 'journal export', null, date_trunc('month', e.period_to)::date, e.id, encode(sha256(convert_to(concat_ws('|', e.format, e.event_count, e.file_id, d.checksum), 'UTF8')), 'hex') from itg.journal_exports e join doc.files d on d.id = e.file_id where e.company_id = $1
        union all select 'tax certificate', s.employment_id, make_date(s.tax_year + 1, 6, 1), s.id, encode(sha256(convert_to(s::text, 'UTF8') || convert_to(d.checksum, 'UTF8')), 'hex') from hrm.statutory_returns s join doc.files d on d.id = s.file_id where s.company_id = $1
        union all select 'final settlement', s.employment_id, f.start_date, s.id, encode(sha256(convert_to(s::text, 'UTF8')), 'hex') from hrm.final_settlements s join final_runs f on f.id = s.pay_run_id where s.status = 'paid'
        union all select 'final settlement line', s.employment_id, f.start_date, l.id, encode(sha256(convert_to(l::text, 'UTF8')), 'hex') from hrm.final_settlement_lines l join hrm.final_settlements s on s.id = l.settlement_id join final_runs f on f.id = s.pay_run_id where s.status = 'paid'
        union all select 'company fund year', null, date_trunc('month', s.period_end)::date, s.id, encode(sha256(convert_to(s::text, 'UTF8')), 'hex') from hrm.company_contributions s where s.company_id = $1 and s.status = 'locked'
        """;

    /// <summary>The word for a cost that names no department.</summary>
    public const string NoUnit = "no department";

    private static List<StoredFact> FactsOf(string json, Dictionary<string, string> partOfCode, Dictionary<string, string> unitOfCode)
    {
        using var doc = JsonDocument.Parse(json);
        return [.. doc.RootElement.GetProperty("facts").EnumerateArray().Select(f =>
        {
            var key = f.GetProperty("key").GetString()!;
            var unit = f.TryGetProperty("allocation", out var a) && a.ValueKind == JsonValueKind.String ? unitOfCode.GetValueOrDefault(a.GetString()!, a.GetString()!) : NoUnit;
            return new StoredFact(f.GetProperty("kind").GetString()!, partOfCode.GetValueOrDefault(key, key), unit, Decimal(f.GetProperty("amount")));
        })];
    }

    private static Dictionary<string, decimal> Figures(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateObject().Where(p => p.Name != "currency").ToDictionary(p => p.Name, p => Decimal(p.Value), StringComparer.Ordinal);
    }

    private static decimal Decimal(JsonElement e) => e.ValueKind == JsonValueKind.Number ? e.GetDecimal() : decimal.Parse(e.GetString()!, CultureInfo.InvariantCulture);

    private static DateOnly? Date(object? value) => value switch
    {
        null => null,
        DateOnly d => d,
        DateTime t => DateOnly.FromDateTime(t),
        _ => throw new InvalidCastException(value.GetType().Name),
    };

    public static async Task<List<object?[]>> RowsAsync(NpgsqlConnection c, string sql, params object[] values)
    {
#pragma warning disable CA2100 // fixed test SQL
        await using var command = new NpgsqlCommand(sql, c);
#pragma warning restore CA2100
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        var rows = new List<object?[]>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < row.Length; i++)
            {
                row[i] = await reader.IsDBNullAsync(i, Ct) ? null : reader.GetValue(i);
            }

            rows.Add(row);
        }

        return rows;
    }
}
