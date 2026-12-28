using System.Data.Common;
using System.Text.Json;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Compensation;
using Erp.Hrm.Contracts.Expenses;
using Erp.Hrm.Contracts.Payroll;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Org;

namespace Erp.Hrm.Infrastructure.Payroll.Journal;

/// <summary>
/// Turns the HR events that have a financial effect into accounting events through the kernel posting stub (slice S1.45, FR-HRM-PAY-30, FR-XM-27, FR-HRM-LON-07, FR-HRM-EXP-06;
/// D-43: no ledger, no Finance call). Consumer <c>hrm.journal_events</c>, once per event in the dispatcher's transaction: a finalized run, a loan payout, a repayment received
/// outside payroll and an approved claim (an expense claim or, G8, a benefit claim the company pays) each raise one event; a reopened run voids its waiting event (the stub's next version has no facts), so a recalculated run is
/// exported once, with its final numbers. Nothing here reads an employee: the events carry totals by component and cost allocation only.
/// </summary>
public sealed class PayJournalConsumer(IAccountingEvents accounting, IOrgStructure org, IClock clock) : IEventConsumer
{
    public string Name => JournalCodesHrm.Consumer;

    public bool Accepts(string eventType) =>
        eventType is PayRunEvents.Finalized or PayRunEvents.Reopened or LoanEvents.Disbursed or LoanEvents.InstallmentRecovered or LoanEvents.Transferred or FundEvents.Transferred or ExpenseEvents.ClaimApproved or ExpenseEvents.ClaimCompanyPaid or ExpenseEvents.TravelAdvanceRecorded
            or BenefitClaimEvents.Approved or OffCycleEvents.ResultReversed or Erp.Hrm.Contracts.Compensation.FundEvents.LiabilityAccrued;

    public async Task HandleAsync(OutboxEvent message, DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var actor = message.Headers.ValueKind == JsonValueKind.Object && message.Headers.TryGetProperty("actor", out var a) && a.ValueKind == JsonValueKind.String && Guid.TryParse(a.GetString(), out var g) ? g : Guid.Empty;
        var p = message.Payload;
        JournalEventDraft? draft;
        switch (message.EventType)
        {
            case PayRunEvents.Finalized:
                var ids = JournalFactRules.DepartmentsOf(p);
                var codes = ids.Count == 0 ? [] : (await org.FindAsync(OrgRecordKind.OrgUnit, ids, cancellationToken).ConfigureAwait(false)).ToDictionary(r => r.Id, r => r.Code);
                draft = JournalFactRules.FromRunFinalized(p, codes, out _);
                break;
            case OffCycleEvents.ResultReversed:
                var reversedIds = JournalFactRules.DepartmentsOf(p);
                var reversedCodes = reversedIds.Count == 0 ? [] : (await org.FindAsync(OrgRecordKind.OrgUnit, reversedIds, cancellationToken).ConfigureAwait(false)).ToDictionary(r => r.Id, r => r.Code);
                draft = JournalFactRules.FromResultReversed(p, reversedCodes);
                break;
            case Erp.Hrm.Contracts.Compensation.FundEvents.LiabilityAccrued:
                draft = JournalFactRules.FromLiabilityAccrued(p);
                break;
            case PayRunEvents.Reopened:
                await VoidRunAsync(p, actor, connection, transaction, cancellationToken).ConfigureAwait(false);
                return;
            case LoanEvents.Disbursed:
                draft = JournalFactRules.FromLoanDisbursed(p);
                break;
            case LoanEvents.InstallmentRecovered:
                draft = JournalFactRules.FromLoanRecovered(p, message.Id);
                break;
            case LoanEvents.Transferred:
                draft = JournalFactRules.FromLoanTransferred(p, message.Id);
                break;
            case FundEvents.Transferred:
                draft = JournalFactRules.FromFundTransferred(p, message.Id);
                break;
            case ExpenseEvents.ClaimCompanyPaid:
            case ExpenseEvents.TravelAdvanceRecorded:
                draft = JournalFactRules.FromExpenseOffset(p, message.Id, message.EventType);
                break;
            case BenefitClaimEvents.Approved:
                draft = JournalFactRules.FromBenefitClaimApproved(p);
                break;
            default:
                draft = JournalFactRules.FromExpenseApproved(p);
                break;
        }

        if (draft is null || draft.Facts.Count == 0)
        {
            return;
        }

        await accounting.RaiseAsync(new AccountingEventRequest(draft.CompanyId, JournalCodesHrm.SourceModule, draft.SourceType, draft.SourceId, draft.Reference, draft.Date, draft.Currency, draft.Facts, actor),
            connection, transaction, cancellationToken).ConfigureAwait(false);
    }

    private async Task VoidRunAsync(JsonElement p, Guid actor, DbConnection connection, DbTransaction transaction, CancellationToken ct)
    {
        if (!p.TryGetProperty("pay_run_id", out var r) || !Guid.TryParse(r.GetString(), out var run) || !p.TryGetProperty("company_id", out var c) || !Guid.TryParse(c.GetString(), out var company))
        {
            return;
        }

        var runNo = p.TryGetProperty("run_no", out var n) && n.ValueKind is JsonValueKind.String or JsonValueKind.Number ? n.ToString() : run.ToString("N")[..8];
        await accounting.RaiseAsync(new AccountingEventRequest(company, JournalCodesHrm.SourceModule, "hrm.pay_run", run, "PAY-" + runNo + "-VOID", DateOnly.FromDateTime(clock.UtcNow.UtcDateTime), "XXX", [], actor),
            connection, transaction, ct).ConfigureAwait(false);
    }
}
