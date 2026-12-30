using System.Globalization;
using System.Text.Json;
using Erp.Kernel.Contracts.Itg;

namespace Erp.Hrm.Application.Payroll;

/// <summary>An accounting event built from an HR event: its reference, accounting date, currency and facts (no employee, no account).</summary>
public sealed record JournalEventDraft(string SourceType, Guid SourceId, string Reference, DateOnly Date, string Currency, Guid CompanyId, IReadOnlyList<JournalFact> Facts);

/// <summary>
/// Turns the HR events that have a financial effect into the facts of an accounting event (slice S1.45, FR-HRM-PAY-30, FR-XM-27, FR-HRM-LON-07, FR-HRM-EXP-06). Pure: the payloads are
/// read as the events carry them. A payroll run gives one fact per component and cost allocation (employee detail stays in payroll; S1.62b: of the kind its run's kind names,
/// <see cref="FactKindOf"/>); a loan payout, a repayment received outside
/// payroll and an approved expense claim give theirs. A recovery taken through a run is not repeated here: the run's deduction component already carries it.
/// </summary>
public static class JournalFactRules
{
    public const string KindComponent = "pay_component";
    public const string KindLoan = "loan";
    public const string KindExpense = "expense";
    public const string KindLiability = "liability";

    /// <summary>G8 (CR-236): an approved claim under a benefit plan that the company pays, keyed by the plan's code; its payment is the run's own fact.</summary>
    public const string KindBenefitClaim = "benefit_claim";

    /// <summary>S1.62b: a fact of an <c>expense_payment</c> run (the claim's expense was booked when it was approved; this is its payment).</summary>
    public const string KindExpenseReimbursement = "expense_reimbursement";

    /// <summary>S1.62b: a fact of a <c>held_release</c> run (the salary was booked when the held run locked; this is its payment after the release).</summary>
    public const string KindHeldSalaryRelease = "held_salary_release";

    /// <summary>S1.82a (CR-201, R-2102): a fact of an <c>early_salary</c> run: the payment only; the month's pay is booked once, by the regular run, whose "already paid" line nets against it.</summary>
    public const string KindEarlySalaryPayment = "early_salary_payment";

    /// <summary>
    /// The fact kind of a run's component totals by the run's kind (S1.62b, slice S1.62 Build item 12): an expense payment run's and a held-salary release run's facts have kinds of their
    /// own, so the customer maps them apart from pay (a payment of an amount booked earlier, never a second expense); every other kind books pay components.
    /// </summary>
    public static string FactKindOf(string? runKind) => runKind switch
    {
        "expense_payment" => KindExpenseReimbursement,
        "held_release" => KindHeldSalaryRelease,
        "early_salary" => KindEarlySalaryPayment,
        _ => KindComponent,
    };
    public const string LoanDisbursement = "disbursement";
    public const string LoanReceipt = "receipt";
    public const string LoanInterest = "interest";

    /// <summary>S1.75b (R-2068): the rest of a loan leaving one company of the group and entering another; the customer maps each side.</summary>
    public const string LoanTransferOut = "transfer_out";
    public const string LoanTransferIn = "transfer_in";

    /// <summary>S1.83f: the liability keys of a provident fund balance that left with a person for another company, or came with them; each company maps its own.</summary>
    public const string FundTransferOut = "provident_fund_transfer_out";
    public const string FundTransferIn = "provident_fund_transfer_in";

    /// <summary>S1.75d (R-2059): keys of the kind <c>expense</c> next to the expense category codes.</summary>
    public const string CompanyCard = "company_card";
    public const string TravelAdvancePaid = "travel_advance_paid";
    public const string TravelAdvanceApplied = "travel_advance_applied";
    public const string TravelAdvanceReturned = "travel_advance_returned";
    public const string TravelAdvanceWrittenOff = "travel_advance_written_off";

    /// <summary>The department ids a run's allocation names, so the caller can look their codes up once.</summary>
    public static IReadOnlyList<Guid> DepartmentsOf(JsonElement finalized)
    {
        var ids = new HashSet<Guid>();
        if (finalized.TryGetProperty("by_allocation", out var rows) && rows.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in rows.EnumerateArray())
            {
                if (Guid(r, "department_id") is { } d)
                {
                    ids.Add(d);
                }
            }
        }

        return [.. ids];
    }

    /// <summary>
    /// The event of a finalized run: the cost allocation key of a fact is the cost-centre reference when the share names one, else the code of the department; none means "any".
    /// A component without a code in the event is left out of the facts and named in <paramref name="unnamed"/> (never guessed).
    /// </summary>
    public static JournalEventDraft? FromRunFinalized(JsonElement p, IReadOnlyDictionary<Guid, string> departmentCodes, out IReadOnlyList<Guid> unnamed)
    {
        ArgumentNullException.ThrowIfNull(departmentCodes);
        var missing = new List<Guid>();
        unnamed = missing;
        var runId = Guid(p, "pay_run_id");
        var company = Guid(p, "company_id");
        if (runId is null || company is null)
        {
            return null;
        }

        var codes = new Dictionary<Guid, string>();
        if (p.TryGetProperty("by_component", out var comps) && comps.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in comps.EnumerateArray())
            {
                if (Guid(c, "component_id") is { } id && Text(c, "code") is { Length: > 0 } code)
                {
                    codes[id] = code;
                }
            }
        }

        var facts = new List<JournalFact>();
        var factKind = FactKindOf(Text(p, "kind"));
        if (p.TryGetProperty("by_allocation", out var rows) && rows.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in rows.EnumerateArray())
            {
                var component = Guid(r, "component_id");
                if (component is null || !codes.TryGetValue(component.Value, out var code))
                {
                    if (component is not null && !missing.Contains(component.Value))
                    {
                        missing.Add(component.Value);
                    }

                    continue;
                }

                var department = Guid(r, "department_id");
                var allocation = Text(r, "cost_center_ref") ?? (department is { } d && departmentCodes.TryGetValue(d, out var dc) ? dc : null);
                facts.Add(new JournalFact(factKind, code, allocation, Text(r, "project"), Amount(r, "amount"), code));
            }
        }

        // S1.82a: an early payment is booked on the day it is paid, not at the end of the month it belongs to.
        var date = (factKind == KindEarlySalaryPayment ? Date(p, "release_date") : null) ?? Date(p, "period_end") ?? Date(p, "payment_date");
        var currency = Text(p, "currency_code");
        if (date is null || currency is null)
        {
            return null;
        }

        var runNo = Text(p, "run_no") ?? runId.Value.ToString("N")[..8];
        return new JournalEventDraft("hrm.pay_run", runId.Value, "PAY-" + runNo, date.Value, currency, company.Value, facts);
    }

    /// <summary>
    /// The reversal of one result before payment (S1.39b, FR-XM-27): the result's totals by component and cost allocation, as the run's journal booked them, booked back
    /// (every fact negated), with the reversal as source so it is one event of its own; the corrected amount is the correction run's own journal.
    /// </summary>
    public static JournalEventDraft? FromResultReversed(JsonElement p, IReadOnlyDictionary<Guid, string> departmentCodes)
    {
        var reversal = Guid(p, "reversal_id");
        if (reversal is null || FromRunFinalized(p, departmentCodes, out _) is not { } draft)
        {
            return null;
        }

        return draft with
        {
            SourceType = "hrm.pay_result_reversal",
            SourceId = reversal.Value,
            Reference = draft.Reference + "-REV-" + reversal.Value.ToString("N")[..8],
            Facts = [.. draft.Facts.Select(f => f with { Amount = -f.Amount })],
        };
    }

    /// <summary>
    /// The liability accrued for a pay period (S1.44b, FR-HRM-CMP-07, FR-XM-27): one fact per liability kind with the movement of ONE accrual batch (the rows written in one transaction), keyed by the batch, so every event is additive: a
    /// recalculation is a new event with its own net movement and never replaces one that was exported (review H2). No employee is in the payload.
    /// </summary>
    public static JournalEventDraft? FromLiabilityAccrued(JsonElement p)
    {
        var period = Guid(p, "payPeriodId");
        var batch = Guid(p, "batchId");
        var company = Guid(p, "companyId");
        var date = Date(p, "periodEnd");
        var currency = Text(p, "currencyCode");
        if (period is null || batch is null || company is null || date is null || currency is null || !p.TryGetProperty("byKind", out var kinds) || kinds.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var facts = new List<JournalFact>();
        foreach (var k in kinds.EnumerateArray())
        {
            if (Text(k, "kind") is { } kind && Amount(k, "movement") != 0m)
            {
                facts.Add(new JournalFact(KindLiability, kind, null, null, Amount(k, "movement"), kind));
            }
        }

        var no = p.TryGetProperty("periodNo", out var n) && n.ValueKind == JsonValueKind.Number ? n.GetInt32().ToString("00", CultureInfo.InvariantCulture) : period.Value.ToString("N")[..8];
        var year = p.TryGetProperty("taxYear", out var y) && y.ValueKind == JsonValueKind.Number ? y.GetInt32().ToString(CultureInfo.InvariantCulture) : date.Value.Year.ToString(CultureInfo.InvariantCulture);
        return new JournalEventDraft("hrm.liability_accrual", batch.Value, "LIAB-" + year + "-" + no + "-" + batch.Value.ToString("N")[..6], date.Value, currency, company.Value, facts);
    }

    /// <summary>A loan paid out by hand; null for an advance an advance run paid (S1.39b: the payout is in that run's journal, <c>payRunId</c> names it).</summary>
    public static JournalEventDraft? FromLoanDisbursed(JsonElement p)
    {
        if (Guid(p, "payRunId") is not null)
        {
            return null;
        }

        var loan = Guid(p, "loanId");
        var company = Guid(p, "companyId");
        var date = Date(p, "disbursedOn");
        var currency = Text(p, "currencyCode");
        if (loan is null || company is null || date is null || currency is null)
        {
            return null;
        }

        var no = Text(p, "loanNo") ?? loan.Value.ToString("N")[..8];
        return new JournalEventDraft("hrm.loan.disbursed", loan.Value, "LOAN-" + no, date.Value, currency, company.Value,
            [new JournalFact(KindLoan, LoanDisbursement, null, null, Amount(p, "principal"), no)]);
    }

    /// <summary>A repayment received outside payroll; null for an installment a run recovered (already in the run's journal) .</summary>
    public static JournalEventDraft? FromLoanRecovered(JsonElement p, Guid eventId)
    {
        if (Guid(p, "payRunId") is not null)
        {
            return null;
        }

        var company = Guid(p, "companyId");
        var date = Date(p, "txnDate");
        var currency = Text(p, "currencyCode");
        if (company is null || date is null || currency is null)
        {
            return null;
        }

        var no = Text(p, "loanNo") ?? eventId.ToString("N")[..8];
        var reference = Text(p, "reference");
        var facts = new List<JournalFact> { new(KindLoan, LoanReceipt, null, null, Amount(p, "principalAmount"), no) };
        if (Amount(p, "interestAmount") != 0m)
        {
            facts.Add(new JournalFact(KindLoan, LoanInterest, null, null, Amount(p, "interestAmount"), no));
        }

        return new JournalEventDraft("hrm.loan.receipt", eventId, "LOANRCPT-" + no + (reference is null ? string.Empty : "-" + reference), date.Value, currency, company.Value, facts);
    }

    /// <summary>One company's side of a loan that moved with a person to another company (S1.75b, FR-XM-30): the balance that left, or the same balance that came in.</summary>
    public static JournalEventDraft? FromLoanTransferred(JsonElement p, Guid eventId)
    {
        var company = Guid(p, "companyId");
        var date = Date(p, "txnDate");
        var currency = Text(p, "currencyCode");
        if (company is null || date is null || currency is null || Text(p, "direction") is not ("out" or "in"))
        {
            return null;
        }

        var no = Text(p, "loanNo") ?? eventId.ToString("N")[..8];
        var key = Text(p, "direction") == "out" ? LoanTransferOut : LoanTransferIn;
        return new JournalEventDraft("hrm.loan.transfer", eventId, "LOANMOVE-" + no, date.Value, currency, company.Value, [new JournalFact(KindLoan, key, null, null, Amount(p, "amount"), no)]);
    }

    /// <summary>One company's side of a provident fund account that moved with a person to another company (S1.83f, FR-XM-30): the fund it no longer keeps for them, or the fund it keeps from now on. Names no person.</summary>
    public static JournalEventDraft? FromFundTransferred(JsonElement p, Guid eventId)
    {
        var company = Guid(p, "companyId");
        var date = Date(p, "entryDate");
        var currency = Text(p, "currencyCode");
        if (company is null || date is null || currency is null || Text(p, "direction") is not ("out" or "in"))
        {
            return null;
        }

        var key = Text(p, "direction") == "out" ? FundTransferOut : FundTransferIn;
        return new JournalEventDraft("hrm.provident_fund.transfer", eventId, "FUNDMOVE-" + (Text(p, "movedOn") ?? date.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) + "-" + eventId.ToString("N")[^8..], date.Value, currency, company.Value, [new JournalFact(KindLiability, key, null, null, Amount(p, "amount"), key)]);
    }

    /// <summary>
    /// An approved claim: one fact per category. The claim's cost centre and project are put on the facts when the lines name exactly one pair; with several the facts carry none
    /// (the claim event does not keep the split by category and coding together, R-190).
    /// </summary>
    public static JournalEventDraft? FromExpenseApproved(JsonElement p)
    {
        var claim = Guid(p, "claimId");
        var company = Guid(p, "companyId");
        var currency = Text(p, "currencyCode");
        var at = p.TryGetProperty("approvedAt", out var a) && a.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(a.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : (DateTimeOffset?)null;
        if (claim is null || company is null || currency is null || at is null)
        {
            return null;
        }

        string? centre = null;
        string? project = null;
        if (p.TryGetProperty("byCoding", out var coding) && coding.ValueKind == JsonValueKind.Array && coding.GetArrayLength() == 1)
        {
            var only = coding[0];
            centre = Text(only, "costCentre");
            project = Text(only, "project");
        }

        var facts = new List<JournalFact>();
        if (p.TryGetProperty("byCategory", out var cats) && cats.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in cats.EnumerateArray())
            {
                if (Text(c, "categoryCode") is { } code)
                {
                    facts.Add(new JournalFact(KindExpense, code, centre, project, Amount(c, "amount"), code));
                }
            }
        }

        var no = Text(p, "claimNo") ?? claim.Value.ToString("N")[..8];
        return new JournalEventDraft("hrm.expense_claim.approved", claim.Value, "EXP-" + no, DateOnly.FromDateTime(at.Value.UtcDateTime), currency, company.Value, facts);
    }

    /// <summary>
    /// G8 (CR-236; FR-HRM-CMP-05, FR-XM-27): an approved benefit claim the company pays: one fact, the approved amount under the plan's code. No person, patient or reason is in the event.
    /// </summary>
    public static JournalEventDraft? FromBenefitClaimApproved(JsonElement p)
    {
        var claim = Guid(p, "claimId");
        var company = Guid(p, "companyId");
        var currency = Text(p, "currencyCode");
        var plan = Text(p, "planCode");
        var date = Date(p, "date");
        if (claim is null || company is null || currency is null || plan is null || date is null)
        {
            return null;
        }

        var no = Text(p, "claimNo") ?? claim.Value.ToString("N")[..8];
        return new JournalEventDraft("hrm.benefit_claim.approved", claim.Value, no, date.Value, currency, company.Value, [new JournalFact(KindBenefitClaim, plan, null, null, Amount(p, "amount"), no)]);
    }

    /// <summary>
    /// S1.75d (R-2059): what moves an approved claim's payable away from the employee, or a travel advance. Facts of the mapping kind <c>expense</c> with keys of their own, so the customer
    /// maps each to its two accounts (for example employee payable against card issuer payable); an unmapped key blocks the export like any other. An undone match is a negative fact.
    /// </summary>
    public static JournalEventDraft? FromExpenseOffset(JsonElement p, Guid eventId, string sourceType)
    {
        var company = Guid(p, "companyId");
        var date = Date(p, "date");
        var currency = Text(p, "currencyCode");
        var key = Text(p, "kind") switch
        {
            null => CompanyCard,
            "paid" => TravelAdvancePaid,
            "applied" => TravelAdvanceApplied,
            "returned" => TravelAdvanceReturned,
            "written_off" => TravelAdvanceWrittenOff,
            _ => null,
        };
        if (company is null || date is null || currency is null || key is null || Amount(p, "amount") == 0m)
        {
            return null;
        }

        var no = Text(p, "requestNo") ?? Text(p, "claimNo") ?? eventId.ToString("N")[..8];
        return new JournalEventDraft(sourceType, eventId, no + "-" + eventId.ToString("N")[^8..], date.Value, currency, company.Value, [new JournalFact(KindExpense, key, null, null, Amount(p, "amount"), no)]);
    }

    private static Guid? Guid(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && System.Guid.TryParse(v.GetString(), out var g) ? g : null;

    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => string.IsNullOrWhiteSpace(v.GetString()) ? null : v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null,
        } : null;

    private static DateOnly? Date(JsonElement e, string name) =>
        Text(e, name) is { } s && DateOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    private static decimal Amount(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.Number => v.GetDecimal(),
                JsonValueKind.String when decimal.TryParse(v.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var d) => d,
                _ => 0m,
            }
            : 0m;
}
