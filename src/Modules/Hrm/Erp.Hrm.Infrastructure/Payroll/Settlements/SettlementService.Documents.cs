using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Letters;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.People;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Settlements;

/// <summary>The settlement's detail and its documents: the statement and the full-and-final letter (slice S1.43 Build items 4 and 6; FR-HRM-PAY-27, ruling Q5).</summary>
internal sealed partial class SettlementService
{
    /// <summary>
    /// Build item 4 (FR-HRM-PAY-27, ruling Q5): once approved, the statement (letter type <c>settlement_statement</c>) and the full-and-final letter (type
    /// <c>full_final_letter</c>) are drafted and issued through the S1.24 letter service as the caller (their letter rights and the salary rule apply), numbered, made into
    /// PDFs and kept with the employee's letters for acknowledgement; each names the settlement as its source. Issued once (rules.yaml S1.43); one that was cancelled
    /// is made again (R-3521).
    /// </summary>
    public async Task<PeopleResult> IssueDocumentsAsync(Guid id, SettlementAction request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var ct = cancellationToken;
        var gate = await WriteAsync(id, request.RowVersion, SettlementPermissions.Manage, async (row, _, _, gateCt) =>
            row.Status is not (SettlementStatuses.Approved or SettlementStatuses.Paid) ? PeopleResult.Conflict(NotApproved, new Dictionary<string, object?> { ["status"] = row.Status })
            : await SettlementLetters.LiveAsync(db, row.StatementLetterId, gateCt).ConfigureAwait(false) is not null && await SettlementLetters.LiveAsync(db, row.FinalLetterId, gateCt).ConfigureAwait(false) is not null
                ? PeopleResult.Conflict(DocumentsIssued)
            : new PeopleResult(PeopleOutcome.Done), ct).ConfigureAwait(false);
        if (gate.Outcome != PeopleOutcome.Done)
        {
            return gate;
        }

        var current = await db.Set<FinalSettlement>().AsNoTracking().FirstAsync(s => s.Id == id, ct).ConfigureAwait(false);
        var made = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var (type, existing) in new[] { (SettlementEvents.StatementLetterType, current.StatementLetterId), (SettlementEvents.FinalLetterType, current.FinalLetterId) })
        {
            if (await SettlementLetters.LiveAsync(db, existing, ct).ConfigureAwait(false) is { } done)
            {
                made[type] = done;
                continue;
            }

            // A draft left by an earlier attempt that stopped half-way is taken up again; never a second letter for the same settlement.
            var draft = await db.Set<EmployeeLetter>().AsNoTracking()
                .Where(l => l.SourceType == SettlementEvents.SourceType && l.SourceId == id && l.LetterType == type && l.Status != LetterStatuses.Cancelled)
                .Select(l => new { l.Id, l.Status, l.RowVersion }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            Guid letterId;
            if (draft is null)
            {
                var drafted = await letters.DraftAsync(new LetterDraftInput(current.EmploymentId, type, null, null), ct).ConfigureAwait(false);
                if (drafted.Outcome is not (PeopleOutcome.Created or PeopleOutcome.Done) || drafted.Body is not LetterEntry entry)
                {
                    return drafted;
                }

                letterId = entry.Id;
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"update hrm.employee_letters set source_type = {SettlementEvents.SourceType}, source_id = {id} where id = {letterId} and status = 'draft'", ct).ConfigureAwait(false);
            }
            else
            {
                letterId = draft.Id;
            }

            var status = await db.Set<EmployeeLetter>().AsNoTracking().Where(l => l.Id == letterId).Select(l => new { l.Status, l.RowVersion }).FirstAsync(ct).ConfigureAwait(false);
            if (status.Status is LetterStatuses.Draft or LetterStatuses.Approved)
            {
                var issued = await letters.IssueAsync(letterId, status.RowVersion, ct).ConfigureAwait(false);
                if (issued.Outcome is not PeopleOutcome.Done)
                {
                    return issued;
                }
            }

            made[type] = letterId;
        }

        var document = await db.Set<EmployeeLetter>().AsNoTracking().Where(l => l.Id == made[SettlementEvents.StatementLetterType]).Select(l => l.GeneratedDocumentId).FirstAsync(ct).ConfigureAwait(false);
        return await WriteAsync(id, null, SettlementPermissions.Manage, async (row, now, user, ct2) =>
        {
            row.StatementLetterId = made[SettlementEvents.StatementLetterType];
            row.FinalLetterId = made[SettlementEvents.FinalLetterType];
            row.StatementDocumentId = document;
            EmploymentApplier.Bump(row, now, user);
            applier.RaiseFor(SettlementEvents.Issued, SettlementEvents.AggregateType, row.Id, now, user, new
            {
                settlementId = row.Id, employmentId = row.EmploymentId, companyId = row.CompanyId, statementLetterId = row.StatementLetterId, finalLetterId = row.FinalLetterId,
            });
            await db.SaveChangesAsync(ct2).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { id = row.Id, statementLetterId = row.StatementLetterId, finalLetterId = row.FinalLetterId, rowVersion = row.RowVersion });
        }, ct).ConfigureAwait(false);
    }

    /// <summary>The settlement as HR and payroll see it: amounts and the calculation's steps only with the salary class (GHR-06, recorded in the access log).</summary>
    private async Task<object> DetailAsync(FinalSettlement row, bool salary, CancellationToken ct)
    {
        var who = await (from e in db.Set<Employment>().AsNoTracking()
                         join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                         where e.Id == row.EmploymentId
                         select new { e.EmployeeNo, e.UserRef, Person = p }).FirstAsync(ct).ConfigureAwait(false);
        var lines = await db.Set<FinalSettlementLine>().AsNoTracking().Where(l => l.SettlementId == row.Id).OrderBy(l => l.Kind).ThenBy(l => l.CreatedAt).ToListAsync(ct).ConfigureAwait(false);
        var items = await db.Set<FinalSettlementItem>().AsNoTracking().Where(i => i.SettlementId == row.Id).OrderBy(i => i.Source).ThenBy(i => i.CreatedAt).ToListAsync(ct).ConfigureAwait(false);
        var componentIds = lines.Select(l => l.ComponentId).OfType<Guid>().ToList();
        var run = row.PayRunId is { } r ? await db.Set<PayRun>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == r, ct).ConfigureAwait(false) : null;
        var period = row.PayPeriodId is { } pp ? await db.Set<PayPeriod>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == pp, ct).ConfigureAwait(false) : null;
        var result = run is null ? null : await db.Set<PayResult>().AsNoTracking().FirstOrDefaultAsync(x => x.PayRunId == run.Id && x.EmploymentId == row.EmploymentId, ct).ConfigureAwait(false);
        var resultLines = result is null ? [] : await db.Set<PayResultLine>().AsNoTracking().Where(l => l.ResultId == result.Id).ToListAsync(ct).ConfigureAwait(false);
        componentIds.AddRange(resultLines.Select(l => l.ComponentId));
        var components = await db.Set<PayComponent>().AsNoTracking().Where(c => componentIds.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, c => new { c.Code, c.Kind, Name = c.NameI18n.RootElement.Clone(), c.PayslipOrder }, ct).ConfigureAwait(false);
        var closed = run is null || run.Status == "cancelled" ? null
            : await db.Set<PayRunEmployee>().AsNoTracking().FirstOrDefaultAsync(e => e.PayRunId == run.Id && e.EmploymentId == row.EmploymentId && e.AttendanceClosedThrough != null, ct).ConfigureAwait(false);
        var drafting = SettlementStatuses.Drafting.Contains(row.Status);
        var problems = drafting ? (await ProblemsAsync(row, ct).ConfigureAwait(false)).Problems : [];
        if (drafting && run is not null && row.CalculatedAt is not null && problems.Count == 0 && (await RunResultAsync(row, ct).ConfigureAwait(false)).Problem is { } runProblem)
        {
            problems.Add(runProblem);
        }

        // G6 (line B31, R-3288; FR-HRM-PAY-26): the leaver's provident fund is paid out by the fund's own rules, not by the settlement; until that is done the page says so. A reminder, never an open item.
        var fund = row.Status == SettlementStatuses.Cancelled ? [] : (await funds.ForAsync([row.EmploymentId], await applier.TodayAsync(row.CompanyId, clock.UtcNow, ct).ConfigureAwait(false), ct).ConfigureAwait(false)).Where(b => b.Balance > 0m).ToList();
        if (salary)
        {
            await accessLog.RecordAsync("hrm.final_settlements", row.Id, ["net_amount", "lines.amount", "lines.steps"], "view", 1, ct).ConfigureAwait(false);
        }

        return new
        {
            id = row.Id, companyId = row.CompanyId, employmentId = row.EmploymentId, employeeNo = who.EmployeeNo, employeeName = PersonService.DisplayName(who.Person),
            separationId = row.SeparationId, separationKind = row.SeparationKind, lastWorkingDay = row.LastWorkingDay, status = row.Status, clearanceStatus = row.ClearanceStatus,
            currencyCode = row.CurrencyCode, amountsShown = salary, netAmount = salary ? row.NetAmount : null, mine = who.UserRef == actor.UserId,
            payRun = run is null ? null : new { id = run.Id, runNo = run.RunNo, status = run.Status, periodStart = period?.StartDate, periodEnd = period?.EndDate },
            result = result is null || !salary ? null : new
            {
                id = result.Id, gross = result.Gross, deductions = result.Deductions, net = result.Net,
                lines = resultLines.OrderBy(l => components.GetValueOrDefault(l.ComponentId)?.PayslipOrder ?? 0).Select(l => new
                {
                    componentId = l.ComponentId, code = components.GetValueOrDefault(l.ComponentId)?.Code, name = components.GetValueOrDefault(l.ComponentId)?.Name,
                    kind = components.GetValueOrDefault(l.ComponentId)?.Kind, amount = l.Amount, periodStart = l.PeriodStart,
                    settlementLineId = lines.FirstOrDefault(s => s.ResultLineId == l.Id)?.Id,
                }).ToList(),
            },
            lines = lines.Select(l => new
            {
                id = l.Id, kind = l.Kind, source = l.Source, status = l.LineStatus, reasonKey = l.ReasonKey, componentId = l.ComponentId,
                componentCode = l.ComponentId is { } c ? components.GetValueOrDefault(c)?.Code : null, amount = salary ? l.Amount : (decimal?)null, note = l.Note, itemId = l.ItemId,
                steps = salary && l.Steps is not null ? l.Steps.RootElement.Clone() : (JsonElement?)null, inRun = l.ResultLineId is not null,
            }).ToList(),
            items = items.Select(i => new
            {
                id = i.Id, source = i.Source, key = i.ItemKey, titleKey = i.TitleKey, title = i.Title?.RootElement.Clone(), detail = i.Detail, manual = i.Manual,
                amount = salary ? i.Amount : null, resolution = i.Resolution, reason = i.Reason, reassignedTo = i.ReassignedTo, status = i.Status, lineId = i.LineId,
                workflowInstanceId = i.WorkflowInstanceId, resolvedAt = i.ResolvedAt, resolvedBy = i.ResolvedBy,
            }).ToList(),
            problems,
            fundsNotPaidOut = fund.Select(b => b.SchemeCode).ToList(), // the schemes only: the balance is read on the fund's own page, with its own right
            documents = new
            {
                statementLetterId = await SettlementLetters.LiveAsync(db, row.StatementLetterId, ct).ConfigureAwait(false), finalLetterId = await SettlementLetters.LiveAsync(db, row.FinalLetterId, ct).ConfigureAwait(false), statementDocumentId = row.StatementDocumentId, acknowledgedAt = row.AcknowledgedAt,
            },
            // G24 (R-3859, R-3860): up to which day this person's attendance is closed by the run, and whether this caller may cancel the settlement and open it again.
            attendanceClosedThrough = closed?.AttendanceClosedThrough,
            canOpenAttendance = closed is not null && drafting && run!.Status is "created" or "inputs_imported" or "calculated" or "validated"
                && await scope.AllowsActionAsync(row, FinalSettlementAccess.Scope, SettlementPermissions.Manage, Source, ct).ConfigureAwait(false)
                && await scope.AllowsActionAsync(row, FinalSettlementAccess.Scope, SettlementPermissions.Approve, Source, ct).ConfigureAwait(false)
                && !(await WorkedOnAsync(row, run, ct).ConfigureAwait(false)).Contains(actor.UserId)
                && !await closings.MonthLockedAsync(closed, ct).ConfigureAwait(false), // R-3911: the month is locked for everybody, so nothing would open
            workflowInstanceId = row.WorkflowInstanceId, calculatedAt = row.CalculatedAt, submittedAt = row.SubmittedAt, approvedAt = row.ApprovedAt, paidAt = row.PaidAt,
            cancelledAt = row.CancelledAt, cancelReason = row.CancelReason, rowVersion = row.RowVersion,
        };
    }
}
