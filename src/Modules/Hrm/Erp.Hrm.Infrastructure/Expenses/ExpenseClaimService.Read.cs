using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Expenses;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Expenses;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Hrm.Infrastructure.Employments;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Expenses;

internal sealed partial class ExpenseClaimService
{
    public async Task<PeopleResult> GetAsync(Guid claimId, CancellationToken cancellationToken)
    {
        var claim = await db.Set<ExpenseClaim>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == claimId, cancellationToken).ConfigureAwait(false);
        if (claim is null)
        {
            return PeopleResult.NotFound;
        }

        var seat = await SeatAsync(claim, cancellationToken).ConfigureAwait(false);
        if (!seat.Theirs && !seat.Approver && !seat.Reader)
        {
            return PeopleResult.NotFound; // a claim outside the caller's reach is never confirmed to exist
        }

        return new PeopleResult(PeopleOutcome.Done, Body: await ViewAsync(claim, cancellationToken, seat).ConfigureAwait(false));
    }

    /// <summary>
    /// How the caller stands to a claim: the person it is for or who made it (who never decides it, <c>Party</c>), an approver with an open task, a reader inside the data scope (and whether salary-class
    /// amounts are open to them). <c>Theirs</c>: the person, or who made it for them while it waits and they could still make one (R-3354).
    /// </summary>
    private sealed record Seat(bool Party, bool Approver, bool Reader, bool AmountsOpen, bool Theirs, bool Person);

    private async Task<Seat> SeatAsync(ExpenseClaim claim, CancellationToken ct)
    {
        var person = await RequestFiles.IsPersonAsync(db, actor.UserId, claim.EmploymentId, ct).ConfigureAwait(false);
        var party = person || claim.CreatedBy == actor.UserId;
        var theirs = person || RequestFiles.IsMaker(actor.UserId, claim.CreatedBy, claim.Status is "draft" or "submitted",
            await permissions.HasPermissionAsync(ExpensePermissions.Create, ct).ConfigureAwait(false)
                && await scope.AllowsAsync(claim, ExpenseClaimAccess.Scope, "create", Source, ct).ConfigureAwait(false));
        var approver = !party && await ExpenseApprovers.IsApproverAsync(claim, actor.UserId, scope, approvals, Source, ct).ConfigureAwait(false);
        var reader = await permissions.HasPermissionAsync(ExpensePermissions.Read, ct).ConfigureAwait(false)
            && await scope.AllowsAsync(claim, ExpenseClaimAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var open = theirs || approver;
        if (!open && reader)
        {
            var plan = await fields.PlanAsync(ExpenseClaimAccess.Fields, ExpenseClaimAccess.Scope, "read", Source, ct).ConfigureAwait(false);
            open = (await plan.ResolveAsync([claim], Source, ct).ConfigureAwait(false))[0].Of("total_amount") >= FieldAccessLevel.ReadOnly;
        }

        return new Seat(party, approver, reader, open, theirs, person);
    }

    /// <summary>The claim as the caller may see it: header, lines with their flags and decisions, and what the caller may do next. Amounts only when open to the caller (GHR-06).</summary>
    private async Task<object> ViewAsync(ExpenseClaim claim, CancellationToken ct, Seat? known = null)
    {
        var seat = known ?? await SeatAsync(claim, ct).ConfigureAwait(false);
        var lines = await db.Set<ExpenseClaimLine>().AsNoTracking().Where(l => l.ClaimId == claim.Id).OrderBy(l => l.ExpenseDate).ThenBy(l => l.Id).ToListAsync(ct).ConfigureAwait(false);
        var categoryIds = lines.Select(l => l.CategoryId).Distinct().ToList();
        var categories = await db.Set<ExpenseCategory>().AsNoTracking().Where(c => categoryIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct).ConfigureAwait(false);
        var employee = await db.Set<Employment>().AsNoTracking().Where(e => e.Id == claim.EmploymentId).Select(e => new { e.EmployeeNo, e.UserRef }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var input = claim.PayInputId is { } pid ? await db.Set<PayInput>().AsNoTracking().Where(i => i.Id == pid).Select(i => i.Status).FirstOrDefaultAsync(ct).ConfigureAwait(false) : null;
        var amounts = seat.AmountsOpen;

        // The rate and the quantity have no class of the product's own. Once the customer gives them one, they are shown to whom the amounts are: the person, the one who decides, and whoever may read them (R-3251).
        var (showsRate, showsQuantity) = await ShowsFiguresAsync(seat.Theirs || seat.Approver, ct).ConfigureAwait(false);
        var maker = claim.Status == "draft" && (seat.Theirs || await permissions.HasPermissionAsync(ExpensePermissions.Create, ct).ConfigureAwait(false) && await scope.AllowsAsync(claim, ExpenseClaimAccess.Scope, "create", Source, ct).ConfigureAwait(false));
        // Review S1.75d L1: whoever decides a claim sees the person's other open advances; a claim that names no trip is paid in full.
        var advances = !seat.Approver ? [] : await (from r in db.Set<TravelRequest>().AsNoTracking()
                                                    where r.EmploymentId == claim.EmploymentId && r.Id != claim.TravelRequestId && r.Status == "approved"
                                                    let left = db.Set<TravelAdvanceEntry>().Where(e => e.RequestId == r.Id).Sum(e => e.Kind == "paid" ? e.Amount : -e.Amount)
                                                    where left > 0m
                                                    orderby r.RequestNo
                                                    select new { r.Id, r.RequestNo, r.CurrencyCode, Open = left }).ToListAsync(ct).ConfigureAwait(false);
        var alsoIn = seat.Party ? [] : await AlsoInAsync(claim, lines, ct).ConfigureAwait(false); // G29, R-3937
        if (amounts)
        {
            await accessLog.RecordAsync(ExpenseClaimAccess.Scope.Resource, claim.Id, ["total_amount", "approved_total"], "view", 1, ct).ConfigureAwait(false);
        }

        var canDecide = claim.Status == "submitted" && seat.Approver && await permissions.HasPermissionAsync(ExpensePermissions.Decide, ct).ConfigureAwait(false)
            && await approvals.AwaitsCallerAsync(ExpenseEvents.DocumentType, claim.Id, ct).ConfigureAwait(false);
        return new
        {
            id = claim.Id,
            claimNo = claim.ClaimNo,
            status = claim.Status,
            title = claim.Title,
            employmentId = claim.EmploymentId,
            employeeNo = employee?.EmployeeNo,
            currencyCode = claim.CurrencyCode,
            reimburseVia = claim.ReimburseVia,
            paymentStatus = claim.PaymentStatus,
            paymentReference = claim.PaymentReference,
            payrollInput = input,
            needsFinance = claim.NeedsFinance,
            submittedAt = claim.SubmittedAt,
            reimbursedAt = claim.ReimbursedAt,
            instanceId = claim.WorkflowInstanceId,
            returned = claim.Status == "draft" && claim.WorkflowInstanceId is not null,
            totalAmount = amounts ? claim.TotalAmount : (decimal?)null,
            approvedTotal = amounts ? claim.ApprovedTotal : null,
            companyPaidTotal = amounts ? claim.CompanyPaidTotal : (decimal?)null,
            advanceAppliedTotal = amounts ? claim.AdvanceAppliedTotal : (decimal?)null,
            travelRequestId = claim.TravelRequestId,
            openAdvances = advances.Select(a => new { requestId = a.Id, requestNo = a.RequestNo, currencyCode = a.CurrencyCode.Trim(), open = amounts ? a.Open : (decimal?)null }).ToList(),
            amountsHidden = !amounts,
            canEdit = maker,
            canDecide,
            // Finance's own words about the payment are for whoever pays, not for the claimant (R-3355).
            paymentMovedAt = claim.PaymentMovedAt,
            paymentMoveReason = seat.Person ? null : claim.PaymentMoveReason,
            canMovePayment = claim.Status == "approved" && claim.ReimburseVia == ExpenseReimbursement.Payroll && claim.PaymentStatus == "pending" && input == "pending"
                && !seat.Person && await MayMoveAsync(claim, ct).ConfigureAwait(false),
            rowVersion = claim.RowVersion,
            lines = lines.Select(l => new
            {
                id = l.Id,
                categoryId = l.CategoryId,
                categoryCode = categories.GetValueOrDefault(l.CategoryId)?.Code,
                categoryName = categories.TryGetValue(l.CategoryId, out var c) ? Names(c.NameI18n) : null,
                taxTreatment = categories.GetValueOrDefault(l.CategoryId)?.TaxTreatment,
                expenseDate = l.ExpenseDate,
                originalCurrencyCode = l.OriginalCurrencyCode,
                originalAmount = amounts ? l.OriginalAmount : null,
                exchangeRate = showsRate ? l.ExchangeRate : null,
                rateDate = l.RateDate,
                amount = amounts ? l.Amount : (decimal?)null,
                quantity = showsQuantity ? l.Quantity : null,
                quantityHidden = !showsQuantity, // the form then sends nothing and the stored figure stays (R-3486)
                description = l.Description,
                receiptFileId = l.ReceiptFileId,
                project = Coding(l.CostAllocation, "project"),
                costCentre = Coding(l.CostAllocation, "costCentre"),
                flags = l.PolicyFlags,
                receiptAlsoIn = l.ReceiptHash is { } hash ? alsoIn.GetValueOrDefault(hash) : null,
                blocksSubmit = l.PolicyFlags.Any(ExpenseFlags.Blocks) && categories.GetValueOrDefault(l.CategoryId)?.FlagsBlockSubmit == true,
                approvedAmount = amounts ? l.ApprovedAmount : null,
                decisionReason = l.DecisionReason,
                decidedAt = l.DecidedAt,
                companyPaid = l.CompanyPaid,
            }).ToList(),
        };
    }

    /// <summary>Whether the rate and the quantity of a line are shown: to the person and whoever decides always, to everybody else as the field rules of the customer say.</summary>
    private async Task<(bool Rate, bool Quantity)> ShowsFiguresAsync(bool theirs, CancellationToken ct)
    {
        if (theirs)
        {
            return (true, true);
        }

        var closed = await fields.ClosedAsync(ExpenseClaimLineAccess.Fields, ExpenseClaimLineAccess.Scope.IsScoped, null, ct).ConfigureAwait(false);
        var rates = await fields.ClosedAsync(ExchangeRateAccess.Fields, ExchangeRateAccess.Scope.IsScoped, null, ct).ConfigureAwait(false);
        return (!closed.Contains("exchange_rate") && !rates.Contains("rate"), !closed.Contains("quantity"));
    }

    /// <summary>The numbers of the other claims that carry a receipt of this one, by the receipt, as far as the reader may read those claims themselves; of the others the flag alone tells that there is one.</summary>
    private async Task<Dictionary<string, List<string>>> AlsoInAsync(ExpenseClaim claim, List<ExpenseClaimLine> lines, CancellationToken ct)
    {
        var hashes = lines.Where(l => l.PolicyFlags.Contains(ExpenseFlags.ReceiptReused) || l.PolicyFlags.Contains(ExpenseFlags.Duplicate)).Select(l => l.ReceiptHash).OfType<string>().Distinct().ToList();
        if (hashes.Count == 0 || !await permissions.HasPermissionAsync(ExpensePermissions.Read, ct).ConfigureAwait(false))
        {
            return [];
        }

        var readable = await scope.ApplyAsync(db.Set<ExpenseClaim>().AsNoTracking().Where(c => c.Id != claim.Id && c.Status != "cancelled" && c.Status != "rejected"), ExpenseClaimAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var found = await (from l in db.Set<ExpenseClaimLine>().AsNoTracking()
                           join c in readable on l.ClaimId equals c.Id
                           where l.ReceiptHash != null && hashes.Contains(l.ReceiptHash)
                           select new { l.ReceiptHash, c.ClaimNo }).Distinct().ToListAsync(ct).ConfigureAwait(false);
        return found.GroupBy(f => f.ReceiptHash!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Select(f => f.ClaimNo).Order(StringComparer.Ordinal).ToList(), StringComparer.Ordinal);
    }

    private static string? Coding(JsonDocument coding, string name) =>
        coding.RootElement.ValueKind == JsonValueKind.Object && coding.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static Dictionary<string, string> Names(JsonDocument names) =>
        names.RootElement.ValueKind == JsonValueKind.Object
            ? names.RootElement.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String).ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal)
            : [];

    public async Task<PeopleResult> DecideLinesAsync(Guid claimId, ExpenseDecisionsInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(ExpensePermissions.Decide, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<ExpenseClaim>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == claimId, cancellationToken).ConfigureAwait(false);
        if (peek is null)
        {
            return PeopleResult.NotFound;
        }

        var seat = await SeatAsync(peek, cancellationToken).ConfigureAwait(false);
        if (seat.Party)
        {
            return PeopleResult.Forbidden(NotApprover); // nobody decides their own claim, or the claim of the person they made it for (FR-XM-32)
        }

        if (!seat.Approver)
        {
            return PeopleResult.NotFound;
        }

        // R-3349: the amounts are written by the person whose step it is now; whoever may only decide claims in general reads them.
        if (peek.Status == "submitted" && !await approvals.AwaitsCallerAsync(ExpenseEvents.DocumentType, peek.Id, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(NotYourStep);
        }

        if (input.Decisions is not { Count: > 0 } decisions)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["decisions"] = [ExpenseRules.Required] });
        }

        return await InTransactionAsync(peek.EmploymentId, async () =>
        {
            var claim = await db.Set<ExpenseClaim>().FirstAsync(c => c.Id == claimId, cancellationToken).ConfigureAwait(false);
            if (claim.Status != "submitted")
            {
                return PeopleResult.Conflict(NotWaiting);
            }

            var lines = await db.Set<ExpenseClaimLine>().Where(l => l.ClaimId == claim.Id).ToDictionaryAsync(l => l.Id, cancellationToken).ConfigureAwait(false);
            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
            var now = clock.UtcNow;
            for (var n = 0; n < decisions.Count; n++)
            {
                var d = decisions[n];
                if (d.LineId is not { } id || !lines.TryGetValue(id, out var line))
                {
                    errors[$"decisions[{n}].lineId"] = [d.LineId is null ? ExpenseRules.Required : "errors.data.not_found"];
                    continue;
                }

                if (ExpenseRules.CheckDecision(line.Amount, d.ApprovedAmount, d.Reason) is { } problem)
                {
                    errors[$"decisions[{n}].approvedAmount"] = [problem];
                    continue;
                }

                line.ApprovedAmount = d.ApprovedAmount;
                line.DecisionReason = d.ApprovedAmount < line.Amount ? d.Reason!.Trim() : null;
                line.DecidedBy = actor.UserId;
                line.DecidedAt = now;
                EmploymentApplier.Bump(line, now, actor.UserId);
            }

            if (errors.Count > 0)
            {
                return PeopleResult.Fields(errors);
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            // A decision that changes nothing for the claim as a whole is still shown: the view carries each line's decision.
            return new PeopleResult(PeopleOutcome.Done, Body: await ViewAsync(claim, cancellationToken, seat).ConfigureAwait(false));
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> OpenClaimsAsync(Guid employmentId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(ExpensePermissions.Read, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId, cancellationToken).ConfigureAwait(false);
        if (employment is null || !await scope.AllowsAsync(new ExpenseClaim { CompanyId = employment.CompanyId, EmploymentId = employment.Id }, ExpenseClaimAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var open = await new ExpenseOpenClaimsReader(db).OpenForAsync(employmentId, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { employmentId, items = open });
    }

    public async Task<PeopleResult> NewClaimContextAsync(Guid? employmentId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(ExpensePermissions.Create, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var (employment, failure) = await EmploymentAsync(employmentId, cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            // Nobody to make a claim for (no current employment of the caller's own): the form says so; a named person out of scope is not found.
            return employmentId is null ? new PeopleResult(PeopleOutcome.Done, Body: new { employmentId = (Guid?)null, currencyCode = (string?)null }) : failure!;
        }

        var today = await applier.TodayAsync(employment.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var currency = await ExpenseCurrency.OfAsync(db, employment, today, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            employmentId = employment.Id,
            employeeNo = employment.EmployeeNo,
            companyId = employment.CompanyId,
            currencyCode = currency,
            onBehalf = employment.UserRef != actor.UserId,
            today,
        });
    }
}
