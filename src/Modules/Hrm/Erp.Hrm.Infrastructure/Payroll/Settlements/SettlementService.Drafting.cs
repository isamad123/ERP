using System.Globalization;
using System.Text.Json;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Contracts.Separations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.People;
using Erp.Hrm.Infrastructure.Separations;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Erp.Hrm.Infrastructure.Payroll.Settlements;

/// <summary>Drafting a settlement: calculation, HR's lines and assets, open items and their resolution, and sending it for approval (slice S1.43 Build items 1 to 3 and 5).</summary>
internal sealed partial class SettlementService
{
    public const string LineCalculator = "calculator";
    public const string LineResolution = "resolution";
    public const string LineManual = "manual";
    public const string AssetSource = "assets";
    public const string AssetTitleKey = "hrm.settlement.open.asset";
    public const string ExpenseSource = "expenses";
    public const string HandoverToLeaver = "errors.hrm.settlement.handover_to_leaver";
    public const string HandoverNotColleague = "errors.hrm.settlement.handover_not_colleague";

    /// <summary>Why a task cannot be handed to the person (review S1.43 finding 8), or null.</summary>
    private async Task<string?> HandoverRefusalAsync(Guid settlementId, Guid toUserId, CancellationToken ct)
    {
        var settlement = await db.Set<FinalSettlement>().AsNoTracking().FirstAsync(s => s.Id == settlementId, ct).ConfigureAwait(false);
        if (await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == settlement.EmploymentId && e.UserRef == toUserId, ct).ConfigureAwait(false))
        {
            return HandoverToLeaver;
        }

        var colleague = await db.Set<Employment>().AsNoTracking()
            .AnyAsync(e => e.UserRef == toUserId && e.CompanyId == settlement.CompanyId && (e.Status == "active" || e.Status == "on_notice"), ct).ConfigureAwait(false);
        return colleague && await users.IsLinkableAsync(toUserId, null, ct).ConfigureAwait(false) ? null : HandoverNotColleague;
    }

    /// <summary>
    /// Build item 3 (FR-HRM-PAY-26): every registered settlement calculator answers for the last working day (gratuity S1.37b, notice pay and recovery, leave encashment;
    /// a later module adds its own), the recovered open items become recovery lines (a loan's or advance's outstanding principal, an asset's value), HR's own lines stay, the
    /// open items are read again from the clearance contract and the status says whether the settlement may be sent. A missing rule is a line "rule not configured" that
    /// blocks completion, never zero (ruling Q1).
    /// </summary>
    public Task<PeopleResult> CalculateAsync(Guid id, SettlementAction request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return WriteAsync(id, request.RowVersion, SettlementPermissions.Manage, async (row, now, user, ct) =>
        {
            if (!SettlementStatuses.Drafting.Contains(row.Status))
            {
                return PeopleResult.Conflict(NotDrafting, new Dictionary<string, object?> { ["status"] = row.Status });
            }

            var separation = await db.Set<Separation>().AsNoTracking().FirstAsync(s => s.Id == row.SeparationId, ct).ConfigureAwait(false);
            if (separation.Status is not (SeparationStatuses.Accepted or SeparationStatuses.Completed) || separation.LastWorkingDay is not { } lastDay)
            {
                return PeopleResult.Conflict(SeparationNotAccepted, new Dictionary<string, object?> { ["status"] = separation.Status });
            }

            row.LastWorkingDay = lastDay;
            row.SeparationKind = separation.Kind;
            var policy = await facts.PolicyAsync(row.EmploymentId, lastDay, ct).ConfigureAwait(false);
            var periodEnd = await db.Set<PayPeriod>().AsNoTracking().Where(p => p.Id == row.PayPeriodId).Select(p => p.EndDate).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            db.RemoveRange(await db.Set<FinalSettlementLine>().Where(l => l.SettlementId == row.Id && l.Source != LineManual).ToListAsync(ct).ConfigureAwait(false));
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            foreach (var calculator in calculators.OrderBy(c => c.Code, StringComparer.Ordinal))
            {
                if (await calculator.CalculateAsync(new SettlementCalculationRequest(row.EmploymentId, lastDay, separation.Kind), ct).ConfigureAwait(false) is not { } outcome)
                {
                    continue;
                }

                var basis = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["ruleCode"] = outcome.RuleCode, ["ruleVersionId"] = outcome.RuleVersionId, ["currencyCode"] = outcome.CurrencyCode, ["lastWorkingDay"] = lastDay,
                };
                if (calculator is LeaveEncashmentCalculator leave && outcome.Status is SettlementLineOutcome.Calculated or SettlementLineOutcome.NotApplicable)
                {
                    var employment = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == row.EmploymentId, ct).ConfigureAwait(false);
                    var payouts = await leave.PayoutsAsync(employment, lastDay, ct).ConfigureAwait(false);
                    if (outcome.Status == SettlementLineOutcome.Calculated)
                    {
                        basis["payouts"] = payouts.Where(p => p.Units > 0m).Select(p => new
                        {
                            leaveTypeId = p.LeaveTypeId, code = p.LeaveTypeCode, unit = p.Unit, leaveYear = p.LeaveYear, units = p.Units, ledgerYear = p.LedgerYear, ledgerUnits = p.LedgerUnits,
                        }).ToList();
                    }

                    if (payouts.Any(p => p.Undecided))
                    {
                        basis[Compensation.LiabilityRows.UndecidedLeave] = payouts.Where(p => p.Undecided).Select(p => p.LeaveTypeCode).ToList();
                    }
                }

                await AddComputedLineAsync(row, outcome.Kind, LineCalculator, outcome.Status, outcome.ReasonKey, outcome.Amount, outcome.CurrencyCode, policy, periodEnd, basis, outcome.Steps,
                    null, null, now, user, ct).ConfigureAwait(false);
            }

            // The recovered open items (Build item 2): their line follows the facts of today.
            var items = await db.Set<FinalSettlementItem>().Where(i => i.SettlementId == row.Id).ToListAsync(ct).ConfigureAwait(false);
            var outstanding = (await loans.ForAsync([row.EmploymentId], ct).ConfigureAwait(false)).ToDictionary(l => l.LoanId.ToString());
            foreach (var item in items.Where(i => i.Resolution == SettlementStatuses.Recovered && i.Status == "resolved"))
            {
                item.LineId = await RecoveryLineAsync(row, item, outstanding, policy, periodEnd, now, user, ct).ConfigureAwait(false);
                EmploymentApplier.Bump(item, now, user);
            }

            var open = await clearance.OpenItemsAsync(row.EmploymentId, ct).ConfigureAwait(false);
            await SyncItemsAsync(row, open, now, user, ct).ConfigureAwait(false);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            row.OpenItems = OpenItemsJson(open);
            row.CalculatedAt = now;
            await RestatusAsync(row, now, user, ct).ConfigureAwait(false);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: await DetailAsync(row, (await SalaryOfAsync([row], ct).ConfigureAwait(false)).Contains(row.Id), ct).ConfigureAwait(false));
        }, cancellationToken);
    }

    /// <summary>Ruling Q4 and Build item 3: a line HR adds by hand (an asset recovery, a bonus, a tax adjustment, a provident fund payout or another amount) with a note.</summary>
    public Task<PeopleResult> AddLineAsync(Guid id, SettlementLineInput request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var note = request.Note?.Trim();
        if (request.Kind is null || !SettlementStatuses.ManualKinds.Contains(request.Kind, StringComparer.Ordinal))
        {
            errors["kind"] = [KindNotManual];
        }

        if (request.Amount is not > 0m || decimal.Round(request.Amount.Value, 4) != request.Amount.Value)
        {
            errors["amount"] = [AmountPositive];
        }

        if (string.IsNullOrEmpty(note))
        {
            errors["note"] = [NoteRequired];
        }
        else if (note.Length > SettlementLineInput.MaxNote)
        {
            errors["note"] = [TooLong];
        }

        if (errors.Count > 0)
        {
            return Task.FromResult(PeopleResult.Fields(errors));
        }

        return WriteAsync(id, request.RowVersion, SettlementPermissions.Manage, async (row, now, user, ct) =>
        {
            if (!SettlementStatuses.Drafting.Contains(row.Status))
            {
                return PeopleResult.Conflict(NotDrafting, new Dictionary<string, object?> { ["status"] = row.Status });
            }

            var periodEnd = await db.Set<PayPeriod>().AsNoTracking().Where(p => p.Id == row.PayPeriodId).Select(p => p.EndDate).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            Guid? component = request.ComponentId;
            if (component is null)
            {
                var policy = await facts.PolicyAsync(row.EmploymentId, row.LastWorkingDay ?? periodEnd, ct).ConfigureAwait(false);
                component = policy.Rule?.Components.TryGetValue(request.Kind!, out var code) == true ? await ComponentIdAsync(row.CompanyId, code, ct).ConfigureAwait(false) : null;
                if (component is null)
                {
                    return PeopleResult.Fields(new Dictionary<string, string[]> { ["componentId"] = [ComponentMissing] });
                }
            }

            if (await ComponentProblemAsync(row.CompanyId, component.Value, request.Kind switch { "asset_recovery" => true, "bonus" or "pf_payout" => false, _ => (bool?)null }, periodEnd, ct).ConfigureAwait(false) is { } problem)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["componentId"] = [problem] });
            }

            db.Add(new FinalSettlementLine
            {
                Id = Guid.CreateVersion7(now), CompanyId = row.CompanyId, SettlementId = row.Id, Kind = request.Kind!, ComponentId = component, Amount = request.Amount!.Value,
                Basis = JsonSerializer.SerializeToDocument(new { enteredBy = user, currencyCode = row.CurrencyCode }, JsonSerializerOptions.Web), Source = LineManual,
                LineStatus = SettlementLineOutcome.Calculated, Note = note, CreatedAt = now, CreatedBy = user, UpdatedAt = now, UpdatedBy = user, RowVersion = 1,
            });
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await RestatusAsync(row, now, user, ct).ConfigureAwait(false);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: await DetailAsync(row, (await SalaryOfAsync([row], ct).ConfigureAwait(false)).Contains(row.Id), ct).ConfigureAwait(false));
        }, cancellationToken);
    }

    public Task<PeopleResult> RemoveLineAsync(Guid id, Guid lineId, SettlementAction request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return WriteAsync(id, request.RowVersion, SettlementPermissions.Manage, async (row, now, user, ct) =>
        {
            if (!SettlementStatuses.Drafting.Contains(row.Status))
            {
                return PeopleResult.Conflict(NotDrafting, new Dictionary<string, object?> { ["status"] = row.Status });
            }

            var line = await db.Set<FinalSettlementLine>().FirstOrDefaultAsync(l => l.Id == lineId && l.SettlementId == row.Id, ct).ConfigureAwait(false);
            if (line is null)
            {
                return PeopleResult.NotFound;
            }

            if (line.Source != LineManual)
            {
                return PeopleResult.Conflict(NotManualLine); // calculated and recovery lines follow the calculation
            }

            db.Remove(line);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await RestatusAsync(row, now, user, ct).ConfigureAwait(false);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { id = row.Id, status = row.Status, rowVersion = row.RowVersion });
        }, cancellationToken);
    }

    /// <summary>Ruling Q4 (FR-XM-29 "unreturned assets"): HR records an asset the leaver still holds as an open item, with its value; it blocks completion until resolved.</summary>
    public Task<PeopleResult> AddAssetAsync(Guid id, SettlementAssetInput request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var title = request.Title?.Trim();
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(title))
        {
            errors["title"] = [PersonService.Required];
        }
        else if (title.Length > SettlementAssetInput.MaxTitle)
        {
            errors["title"] = [TooLong];
        }

        if (request.Amount is { } amount && (amount < 0m || decimal.Round(amount, 4) != amount))
        {
            errors["amount"] = [AmountPositive];
        }

        if (errors.Count > 0)
        {
            return Task.FromResult(PeopleResult.Fields(errors));
        }

        return WriteAsync(id, request.RowVersion, SettlementPermissions.Manage, async (row, now, user, ct) =>
        {
            if (!SettlementStatuses.Drafting.Contains(row.Status))
            {
                return PeopleResult.Conflict(NotDrafting, new Dictionary<string, object?> { ["status"] = row.Status });
            }

            var item = new FinalSettlementItem
            {
                Id = Guid.CreateVersion7(now), CompanyId = row.CompanyId, SettlementId = row.Id, Source = AssetSource, TitleKey = AssetTitleKey,
                Title = JsonSerializer.SerializeToDocument(new Dictionary<string, string> { ["en"] = title!, ["ur"] = title! }), Manual = true, Amount = request.Amount,
                CurrencyCode = row.CurrencyCode, Status = "open", CreatedAt = now, CreatedBy = user, UpdatedAt = now, UpdatedBy = user, RowVersion = 1,
            };
            item.ItemKey = item.Id.ToString();
            db.Add(item);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await RestatusAsync(row, now, user, ct).ConfigureAwait(false);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: new { id = item.Id, settlementId = row.Id, status = row.Status, rowVersion = row.RowVersion });
        }, cancellationToken);
    }

    /// <summary>
    /// Build item 2 (FR-XM-29): one open item is closed in one of three recorded ways. Recovered: a loan, advance or asset becomes a recovery line (an expense claim is settled
    /// with the leaver); written off: a reason and an approval (document type <c>hrm.settlement_writeoff</c>, a second step from the threshold setting, ruling Q2) by someone
    /// other than the asker and the leaver; reassigned: a clearance task or an approval task is handed to a named person (the task itself moves, in the approval engine for
    /// an approval task). Each is recorded with who, when and why, and never replaced (rules.yaml S1.43).
    /// </summary>
    public async Task<PeopleResult> ResolveAsync(Guid id, Guid itemId, SettlementResolve request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var ct = cancellationToken;
        var reason = request.Reason?.Trim();
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (request.Resolution is null || !SettlementStatuses.Resolutions.Contains(request.Resolution, StringComparer.Ordinal))
        {
            errors["resolution"] = [ResolutionUnknown];
        }

        if (request.Resolution is SettlementStatuses.WrittenOff or SettlementStatuses.Reassigned && string.IsNullOrEmpty(reason))
        {
            errors["reason"] = [ReasonRequired];
        }

        if (reason is { Length: > SettlementResolve.MaxReason })
        {
            errors["reason"] = [TooLong];
        }

        if (request.Resolution == SettlementStatuses.Reassigned && request.ToUserId is null)
        {
            errors["toUserId"] = [PersonRequired];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var permission = request.Resolution == SettlementStatuses.WrittenOff ? SettlementPermissions.WriteOff : SettlementPermissions.Manage;
        var probe = await db.Set<FinalSettlementItem>().AsNoTracking().FirstOrDefaultAsync(i => i.Id == itemId && i.SettlementId == id, ct).ConfigureAwait(false);
        if (probe is null)
        {
            return await WriteAsync(id, null, permission, (_, _, _, _) => Task.FromResult(PeopleResult.NotFound), ct).ConfigureAwait(false);
        }

        // An approval task is handed over in the approval engine first (its own transaction and checks); only a handed-over task is recorded as reassigned.
        if (request.Resolution == SettlementStatuses.Reassigned && probe.Source == SeparationClearance.ApprovalSource && probe.TitleKey == SeparationClearance.TaskTitleKey
            && probe.Status == "open")
        {
            var gate = await WriteAsync(id, request.RowVersion, permission, (row, _, _, _) =>
                Task.FromResult(SettlementStatuses.Drafting.Contains(row.Status) ? new PeopleResult(PeopleOutcome.Done) : PeopleResult.Conflict(NotDrafting)), ct).ConfigureAwait(false);
            if (gate.Outcome != PeopleOutcome.Done)
            {
                return gate;
            }

            if (await HandoverRefusalAsync(id, request.ToUserId!.Value, ct).ConfigureAwait(false) is { } refusal)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["toUserId"] = [refusal] });
            }

            if (!Guid.TryParse(probe.ItemKey, out var taskId))
            {
                return PeopleResult.Conflict(ResolutionNotAllowedKey);
            }

            if (await handover.ReassignAsync(taskId, request.ToUserId!.Value, reason!, ct).ConfigureAwait(false) is { } refused)
            {
                return PeopleResult.Conflict(ReassignFailed, new Dictionary<string, object?> { ["reason"] = refused });
            }
        }

        return await WriteAsync(id, request.RowVersion, permission, async (row, now, user, ct2) =>
        {
            if (!SettlementStatuses.Drafting.Contains(row.Status))
            {
                return PeopleResult.Conflict(NotDrafting, new Dictionary<string, object?> { ["status"] = row.Status });
            }

            var item = await db.Set<FinalSettlementItem>().FirstAsync(i => i.Id == itemId, ct2).ConfigureAwait(false);
            if (item.Status is "resolved" or "pending")
            {
                return PeopleResult.Conflict(ItemResolved, new Dictionary<string, object?> { ["status"] = item.Status, ["resolution"] = item.Resolution });
            }

            var isRequest = item.Source == SeparationClearance.ApprovalSource && item.TitleKey == SeparationClearance.RequestTitleKey;
            if (!SettlementRules.Allows(item.Source, request.Resolution!, isRequest))
            {
                return PeopleResult.Conflict(ResolutionNotAllowedKey, new Dictionary<string, object?> { ["source"] = item.Source, ["resolution"] = request.Resolution });
            }

            var policy = await facts.PolicyAsync(row.EmploymentId, row.LastWorkingDay ?? DateOnly.FromDateTime(now.UtcDateTime), ct2).ConfigureAwait(false);
            var periodEnd = await db.Set<PayPeriod>().AsNoTracking().Where(p => p.Id == row.PayPeriodId).Select(p => p.EndDate).FirstOrDefaultAsync(ct2).ConfigureAwait(false);
            var outstanding = (await loans.ForAsync([row.EmploymentId], ct2).ConfigureAwait(false)).ToDictionary(l => l.LoanId.ToString());
            var early = item.Source == EarlySalary.EarlySalaryCodes.OpenItemSource && Guid.TryParse(item.ItemKey, out var releaseId)
                ? await EarlySalary.EarlySalaryLedger.BalanceAsync(db, releaseId, ct2).ConfigureAwait(false) : (decimal?)null;
            item.Resolution = request.Resolution;
            item.Reason = reason;
            item.ResolvedBy = user;
            item.ResolvedAt = now;
            switch (request.Resolution)
            {
                case SettlementStatuses.Recovered:
                    if (item.Source == "loans" && (!outstanding.TryGetValue(item.ItemKey, out var loan) || loan.PrincipalOutstanding <= 0m))
                    {
                        return PeopleResult.Conflict(NothingToRecover); // nothing paid out yet (or settled meanwhile): the loan is cancelled or written off instead
                    }

                    if (early is <= 0m)
                    {
                        return PeopleResult.Conflict(NothingToRecover); // S1.82a: balanced meanwhile by a regular run
                    }

                    if (item.Source == AssetSource && item.Amount is not > 0m)
                    {
                        return PeopleResult.Fields(new Dictionary<string, string[]> { ["amount"] = [ValueRequired] });
                    }

                    // Review S1.43 finding 3 (FR-XM-29): a claim is "recovered" only when the settlement's run pays it (approved, its payroll input in the run's period); any
                    // other claim is finished at its source (submitted and decided, or cancelled) or written off with approval.
                    if (item.Source is ExpenseSource or Compensation.BenefitClaimOpenItemSource.SourceCode && (!Guid.TryParse(item.ItemKey, out var claimId) || row.PayRunId is not { } claimRun
                        || !await SettlementReadiness.ClaimInRunAsync(db, claimId, row, claimRun, consumed: false, ct2).ConfigureAwait(false)))
                    {
                        return PeopleResult.Conflict(SettlementReadiness.ClaimNotInRun, new Dictionary<string, object?> { ["claimIds"] = new[] { item.ItemKey } });
                    }

                    item.Status = "resolved";
                    item.LineId = await RecoveryLineAsync(row, item, outstanding, policy, periodEnd, now, user, ct2).ConfigureAwait(false);
                    break;
                case SettlementStatuses.Reassigned:
                    // Review S1.43 finding 8: never the leaver; a user who exists and is not a system user, with a live employment in the company.
                    if (await HandoverRefusalAsync(row.Id, request.ToUserId!.Value, ct2).ConfigureAwait(false) is { } handoverRefusal)
                    {
                        return PeopleResult.Fields(new Dictionary<string, string[]> { ["toUserId"] = [handoverRefusal] });
                    }

                    if (item.Source == ComplianceOpenItemSource.SourceCode && Guid.TryParse(item.ItemKey, out var complianceTaskId))
                    {
                        var compliance = await db.Set<ComplianceTask>().FirstOrDefaultAsync(c => c.Id == complianceTaskId, ct2).ConfigureAwait(false);
                        if (compliance is not null)
                        {
                            compliance.OwnerUserId = request.ToUserId;
                            EmploymentApplier.Bump(compliance, now, user);
                        }
                    }

                    if (item.Source is SeparationClearance.ClearanceSource or TaskOpenItemSource.SourceCode && Guid.TryParse(item.ItemKey, out var checklistItemId))
                    {
                        var task = await db.Set<ChecklistItem>().FirstOrDefaultAsync(c => c.Id == checklistItemId, ct2).ConfigureAwait(false);
                        if (task is not null)
                        {
                            task.OwnerUserId = request.ToUserId;
                            task.ClaimedAt = now;
                            EmploymentApplier.Bump(task, now, user);
                        }
                    }

                    item.ReassignedTo = request.ToUserId;
                    item.Status = "resolved";
                    break;
                default:
                    if (item.Source == ExpenseSource && Guid.TryParse(item.ItemKey, out var expenseId) && await SettlementReadiness.ClaimStillOpenAsync(db, expenseId, ct2).ConfigureAwait(false))
                    {
                        return PeopleResult.Conflict(SettlementReadiness.ClaimStillPaid); // R-3540: it would be written off and paid all the same
                    }

                    var amount = item.Source == "loans" && outstanding.TryGetValue(item.ItemKey, out var owed) ? owed.PrincipalOutstanding : early ?? item.Amount;
                    if (item.Source == TravelAdvanceOpenItemSource.SourceCode && Guid.TryParse(item.ItemKey, out var tripId))
                    {
                        // Review S1.75d M3: the approvers see what is really given up, in the trip's own currency.
                        amount = await Expenses.ExpenseSettlement.OpenAdvanceAsync(db, tripId, ct2).ConfigureAwait(false);
                        item.CurrencyCode = await db.Set<TravelRequest>().AsNoTracking().Where(r => r.Id == tripId).Select(r => r.CurrencyCode).FirstOrDefaultAsync(ct2).ConfigureAwait(false);
                    }

                    item.Amount = amount;
                    item.CurrencyCode ??= row.CurrencyCode;
                    item.Status = "pending";
                    var threshold = await ThresholdAsync(row.CompanyId, ct2).ConfigureAwait(false);
                    var employment = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == row.EmploymentId, ct2).ConfigureAwait(false);
                    var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                    {
                        ["company"] = Json(row.CompanyId.ToString()),
                        ["employee_no"] = Json(employment.EmployeeNo),
                        ["source"] = Json(item.Source),
                        ["detail"] = Json(item.Detail ?? item.Title?.RootElement.GetPropertyOrNull("en") ?? item.ItemKey),
                        ["amount"] = Json(amount ?? 0m),
                        ["currency"] = Json(item.CurrencyCode),
                        ["above_threshold"] = Json(threshold > 0m && ((amount ?? 0m) >= threshold || !string.Equals(item.CurrencyCode?.Trim(), row.CurrencyCode?.Trim(), StringComparison.Ordinal))), // another currency is never compared: the second approver looks
                    };
                    if (employment.UserRef is { } leaver)
                    {
                        values["employee"] = Json(leaver.ToString());
                    }

                    var started = await workflow.StartAsync(new WorkflowStartRequest(SettlementEvents.WriteOffDocumentType, item.Id, row.CompanyId,
                        employment.UserRef is { } subject ? [subject] : [], values), db.Database.CurrentTransaction!.GetDbTransaction(), ct2).ConfigureAwait(false);
                    item.WorkflowInstanceId = started.InstanceId;
                    break;
            }

            EmploymentApplier.Bump(item, now, user);
            await db.SaveChangesAsync(ct2).ConfigureAwait(false);
            await RestatusAsync(row, now, user, ct2).ConfigureAwait(false);
            await db.SaveChangesAsync(ct2).ConfigureAwait(false);
            return new PeopleResult(item.Status == "pending" ? PeopleOutcome.Pending : PeopleOutcome.Done,
                Body: new { id = item.Id, settlementId = row.Id, status = item.Status, resolution = item.Resolution, instanceId = item.WorkflowInstanceId, settlementStatus = row.Status, rowVersion = row.RowVersion });
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Build items 1 and 5 (FR-XM-29, FR-XM-32): the settlement goes for approval only when the open items read again now are each resolved, no write-off waits, every line can
    /// complete and its run has worked out exactly these lines (each payable line names a result line of the run's current result). The request's subjects are the leaver,
    /// the person who opened it, everybody who resolved an item or added a line, so none of them approves it; the asker is the requester.
    /// </summary>
    public Task<PeopleResult> SubmitAsync(Guid id, SettlementAction request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return WriteAsync(id, request.RowVersion, SettlementPermissions.Manage, async (row, now, user, ct) =>
        {
            if (!SettlementStatuses.Drafting.Contains(row.Status))
            {
                return PeopleResult.Conflict(NotDrafting, new Dictionary<string, object?> { ["status"] = row.Status });
            }

            var open = await clearance.OpenItemsAsync(row.EmploymentId, ct).ConfigureAwait(false);
            await SyncItemsAsync(row, open, now, user, ct).ConfigureAwait(false);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            row.OpenItems = OpenItemsJson(open);
            var (problems, items, lines) = await ProblemsAsync(row, ct).ConfigureAwait(false);
            if (problems.Count > 0)
            {
                await RestatusAsync(row, now, user, ct).ConfigureAwait(false);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await db.Database.CurrentTransaction!.CommitAsync(ct).ConfigureAwait(false);
                return PeopleResult.Conflict(problems[0], new Dictionary<string, object?> { ["problems"] = problems });
            }

            var (result, runProblem, runFacts) = await RunResultAsync(row, ct).ConfigureAwait(false);
            if (runProblem is not null)
            {
                return PeopleResult.Conflict(runProblem, runFacts);
            }

            var employment = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == row.EmploymentId, ct).ConfigureAwait(false);
            var run = await db.Set<PayRun>().AsNoTracking().FirstAsync(r => r.Id == row.PayRunId, ct).ConfigureAwait(false);
            var subjects = await SubjectsAsync(row, ct).ConfigureAwait(false);

            subjects.Remove(user); // the asker is the requester (never an approver of their own request)
            row.ClearanceStatus = SettlementRules.Clearance(items.Select(State).ToList());
            row.NetAmount = result!.Net;
            row.Status = SettlementStatuses.Submitted;
            row.SubmittedAt = now;
            row.SubmittedBy = user;
            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["company"] = Json(row.CompanyId.ToString()),
                ["employee_no"] = Json(employment.EmployeeNo),
                ["run_no"] = Json(run.RunNo),
                ["last_working_day"] = Json(row.LastWorkingDay!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                ["clearance"] = Json(row.ClearanceStatus),
            };
            if (employment.UserRef is { } employee)
            {
                values["employee"] = Json(employee.ToString());
            }

            var started = await workflow.StartAsync(new WorkflowStartRequest(SettlementEvents.DocumentType, row.Id, row.CompanyId, [.. subjects], values),
                db.Database.CurrentTransaction!.GetDbTransaction(), ct).ConfigureAwait(false);
            row.WorkflowInstanceId = started.InstanceId;
            EmploymentApplier.Bump(row, now, user);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Pending, Body: new { id = row.Id, status = row.Status, instanceId = started.InstanceId, rowVersion = row.RowVersion });
        }, cancellationToken);
    }

    public const string ResolutionNotAllowedKey = SettlementRules.ResolutionNotAllowed;

    /// <summary>
    /// Everyone who shaped the settlement (FR-XM-32; review S1.43 finding 14): the person who opened it, whoever resolved an item, recorded an asset, added or calculated a line,
    /// and the leaver. None of them approves it or undoes its approval.
    /// </summary>
    internal async Task<HashSet<Guid>> SubjectsAsync(FinalSettlement row, CancellationToken ct)
    {
        var subjects = new HashSet<Guid> { row.CreatedBy };
        subjects.UnionWith(await db.Set<FinalSettlementItem>().AsNoTracking().Where(i => i.SettlementId == row.Id && i.ResolvedBy != null).Select(i => i.ResolvedBy!.Value).ToListAsync(ct).ConfigureAwait(false));
        subjects.UnionWith(await db.Set<FinalSettlementItem>().AsNoTracking().Where(i => i.SettlementId == row.Id && i.Manual).Select(i => i.CreatedBy).ToListAsync(ct).ConfigureAwait(false));
        subjects.UnionWith(await db.Set<FinalSettlementLine>().AsNoTracking().Where(l => l.SettlementId == row.Id).Select(l => l.CreatedBy).ToListAsync(ct).ConfigureAwait(false));
        if (await db.Set<Employment>().AsNoTracking().Where(e => e.Id == row.EmploymentId).Select(e => e.UserRef).FirstOrDefaultAsync(ct).ConfigureAwait(false) is { } leaver)
        {
            subjects.Add(leaver);
        }

        return subjects;
    }

    /// <summary>
    /// Whoever had a hand in the settlement or its run (R-3860, FR-XM-32): the people of <see cref="SubjectsAsync"/>, everybody the run's stage log names (calculated it, accepted what was open) and
    /// whoever closed the attendance. None of them opens it again.
    /// </summary>
    internal async Task<HashSet<Guid>> WorkedOnAsync(FinalSettlement row, PayRun? run, CancellationToken ct)
    {
        var people = await SubjectsAsync(row, ct).ConfigureAwait(false);
        if (run is not null)
        {
            people.Add(run.CreatedBy);
            people.UnionWith(Engine.PayCalculator.Entries(run.StageLog).Select(e => Guid.TryParse(e["by"]?.GetValue<string>(), out var by) ? by : run.CreatedBy));
            people.UnionWith(await db.Set<PayRunEmployee>().AsNoTracking().Where(e => e.PayRunId == run.Id && e.AttendanceClosedBy != null).Select(e => e.AttendanceClosedBy!.Value).ToListAsync(ct).ConfigureAwait(false));
        }

        return people;
    }

    /// <summary>The problems that stop completion now, with the items and lines read.</summary>
    internal async Task<(List<string> Problems, List<FinalSettlementItem> Items, List<FinalSettlementLine> Lines)> ProblemsAsync(FinalSettlement row, CancellationToken ct)
    {
        var items = await db.Set<FinalSettlementItem>().AsNoTracking().Where(i => i.SettlementId == row.Id).ToListAsync(ct).ConfigureAwait(false);
        var lines = await db.Set<FinalSettlementLine>().AsNoTracking().Where(l => l.SettlementId == row.Id).ToListAsync(ct).ConfigureAwait(false);
        var problems = SettlementRules.Problems([.. lines.Select(l => new SettlementLineState(l.Id, l.Kind, l.LineStatus, l.ComponentId, l.Amount))], [.. items.Select(State)], row.CalculatedAt is not null).ToList();
        if (await SettlementReadiness.BondMissingAsync(db, row, ct).ConfigureAwait(false))
        {
            problems.Add(SettlementReadiness.BondMissing);
        }

        return (problems, items, lines);
    }

    internal static SettlementItemState State(FinalSettlementItem i) => new(i.Source, i.ItemKey, true, i.Resolution, i.Status);

    /// <summary>
    /// The run's current result of the leaver when it agrees with the settlement (<see cref="SettlementReadiness"/>: exactly the payable lines both ways, loans unchanged, claims in
    /// the run, net not negative), or why not with its facts.
    /// </summary>
    internal async Task<(PayResult? Result, string? Problem, Dictionary<string, object?>? Facts)> RunResultAsync(FinalSettlement row, CancellationToken ct)
    {
        var run = row.PayRunId is { } r ? await db.Set<PayRun>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == r, ct).ConfigureAwait(false) : null;
        if (run is null || !CalculatedRun.Contains(run.Status))
        {
            return (null, run is not null && FinalRun.Contains(run.Status) ? RunLocked : RunNotCalculated, null);
        }

        var result = await db.Set<PayResult>().AsNoTracking().FirstOrDefaultAsync(x => x.PayRunId == run.Id && x.EmploymentId == row.EmploymentId, ct).ConfigureAwait(false);
        if (result is null)
        {
            return (null, RunNotCalculated, null);
        }

        return await SettlementReadiness.CheckAsync(db, row, result, sent: false, ct).ConfigureAwait(false) is { } refused ? (null, refused.Key, refused.Facts) : (result, null, null);
    }

    /// <summary>The status a drafted settlement shows: draft until calculated, then calculated when nothing stops completion, blocked otherwise.</summary>
    private async Task RestatusAsync(FinalSettlement row, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        var (problems, _, _) = await ProblemsAsync(row, ct).ConfigureAwait(false);
        row.Status = row.CalculatedAt is null ? SettlementStatuses.Draft : problems.Count == 0 ? SettlementStatuses.Calculated : SettlementStatuses.Blocked;
        EmploymentApplier.Bump(row, now, user);
    }

    /// <summary>
    /// The open items as the settlement keeps them: an item the clearance contract reports and the settlement has not seen is added as open; one it no longer reports (closed
    /// at its source: a task done, a claim paid) is closed unless it was resolved or waits for a write-off; a manual asset stays until resolved. The settlement's own approval
    /// requests are not open items of the leaver.
    /// </summary>
    private async Task SyncItemsAsync(FinalSettlement row, SeparationOpenItems open, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        var known = await db.Set<FinalSettlementItem>().Where(i => i.SettlementId == row.Id).ToListAsync(ct).ConfigureAwait(false);
        var reported = open.Items.Where(i => i.Blocking).GroupBy(i => (i.Source, i.Key)).Select(g => g.First()).ToList();
        foreach (var r in reported)
        {
            var item = known.FirstOrDefault(k => k.Source == r.Source && k.ItemKey == r.Key);
            if (item is null)
            {
                db.Add(new FinalSettlementItem
                {
                    Id = Guid.CreateVersion7(now), CompanyId = row.CompanyId, SettlementId = row.Id, Source = r.Source, ItemKey = r.Key, TitleKey = r.TitleKey,
                    Title = r.Title is null ? null : JsonSerializer.SerializeToDocument(r.Title), Detail = r.Detail, Manual = false, Status = "open",
                    CreatedAt = now, CreatedBy = user, UpdatedAt = now, UpdatedBy = user, RowVersion = 1,
                });
            }
            else if (item.Status == "closed")
            {
                item.Status = "open";
                EmploymentApplier.Bump(item, now, user);
            }
        }

        foreach (var item in known.Where(k => !k.Manual && k.Status == "open" && !reported.Any(r => r.Source == k.Source && r.Key == k.ItemKey)))
        {
            item.Status = "closed";
            EmploymentApplier.Bump(item, now, user);
        }
    }

    /// <summary>Unreturned assets recorded on the employment's last cancelled settlement and still open are carried to the new one (ruling Q6: cancel and redo).</summary>
    private async Task CarryAssetsAsync(FinalSettlement row, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        var previous = await db.Set<FinalSettlement>().AsNoTracking().Where(s => s.EmploymentId == row.EmploymentId && s.Status == SettlementStatuses.Cancelled)
            .OrderByDescending(s => s.CancelledAt).Select(s => (Guid?)s.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (previous is not { } from)
        {
            return;
        }

        foreach (var asset in await db.Set<FinalSettlementItem>().AsNoTracking().Where(i => i.SettlementId == from && i.Manual && (i.Status == "open" || i.Resolution == SettlementStatuses.Recovered)).ToListAsync(ct).ConfigureAwait(false))
        {
            var id = Guid.CreateVersion7(now);
            db.Add(new FinalSettlementItem
            {
                Id = id, CompanyId = row.CompanyId, SettlementId = row.Id, Source = AssetSource, ItemKey = id.ToString(), TitleKey = asset.TitleKey, Title = asset.Title, Detail = asset.Detail,
                Manual = true, Amount = asset.Amount, CurrencyCode = asset.CurrencyCode, Status = "open", CreatedAt = now, CreatedBy = user, UpdatedAt = now, UpdatedBy = user, RowVersion = 1,
            });
        }
    }

    /// <summary>The recovery line of a recovered item: a loan's or advance's outstanding principal (the early-settlement rule of S1.41, R-182), an asset's value, or what is left of a salary paid early (S1.82a).</summary>
    private async Task<Guid?> RecoveryLineAsync(FinalSettlement row, FinalSettlementItem item, Dictionary<string, OutstandingLoan> outstanding, SettlementPolicyAt policy,
        DateOnly periodEnd, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        string kind;
        decimal amount;
        Guid? sourceId = null;
        Guid? own = null;
        var currency = row.CurrencyCode;
        var basis = new Dictionary<string, object?>(StringComparer.Ordinal) { ["itemId"] = item.Id, ["source"] = item.Source };
        if (item.Source == "loans")
        {
            if (!outstanding.TryGetValue(item.ItemKey, out var loan))
            {
                return await AddComputedLineAsync(row, "loan_recovery", LineResolution, SettlementLineOutcome.NotApplicable, SettlementRules.NothingLeftKey, 0m, row.CurrencyCode, policy, periodEnd,
                    basis, ["the loan has nothing outstanding any more"], item.Id, Guid.TryParse(item.ItemKey, out var gone) ? gone : null, now, user, ct).ConfigureAwait(false);
            }

            kind = loan.Kind == "advance" ? "advance_recovery" : "loan_recovery";
            amount = loan.PrincipalOutstanding;
            sourceId = loan.LoanId;
            basis["loanNo"] = loan.LoanNo;
            basis["principalOutstanding"] = loan.PrincipalOutstanding;
            basis["installmentsLeft"] = loan.InstallmentsLeft;
        }
        else if (item.Source == EarlySalary.EarlySalaryCodes.OpenItemSource && Guid.TryParse(item.ItemKey, out var releaseId)
            && await db.Set<EarlySalaryRelease>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == releaseId && r.EmploymentId == row.EmploymentId, ct).ConfigureAwait(false) is { } release)
        {
            // S1.82a (R-2106): the whole balance, on the deduction component the release itself names.
            kind = EarlySalary.EarlySalaryCodes.SettlementLine;
            amount = await EarlySalary.EarlySalaryLedger.BalanceAsync(db, release.Id, ct).ConfigureAwait(false);
            sourceId = release.Id;
            own = release.RecoveryComponentId;
            currency = release.CurrencyCode; // R-2171: in another currency the line is incomplete and the item is written off, never taken as if it were the settlement's currency
            basis["releaseDate"] = release.ReleaseDate;
            basis["paidEarly"] = release.PaidAmount;
            basis["balance"] = amount;
        }
        else if (item.Source == AssetSource)
        {
            kind = "asset_recovery";
            amount = item.Amount ?? 0m;
            basis["title"] = item.Title?.RootElement.GetPropertyOrNull("en");
        }
        else
        {
            return null; // an expense claim recovered with the leaver: the settlement run pays a claim approved for payroll; no line of its own
        }

        var steps = new List<string> { string.Create(CultureInfo.InvariantCulture, $"{item.Source} {item.Detail ?? item.ItemKey}: {amount} {currency} recovered in the settlement") };
        return await AddComputedLineAsync(row, kind, LineResolution, SettlementLineOutcome.Calculated, null, amount, currency, policy, periodEnd, basis, steps, item.Id, sourceId, now, user, ct, own).ConfigureAwait(false);
    }

    /// <summary>Adds a calculated or recovery line, with the component the policy names for its kind (checked: in force, not statutory, of the right direction).</summary>
    private async Task<Guid> AddComputedLineAsync(FinalSettlement row, string kind, string source, string status, string? reasonKey, decimal? amount, string? currency, SettlementPolicyAt policy,
        DateOnly periodEnd, Dictionary<string, object?> basis, IReadOnlyList<string> steps, Guid? itemId, Guid? sourceId, DateTimeOffset now, Guid user, CancellationToken ct,
        Guid? own = null)
    {
        Guid? component = null;
        if (status == SettlementLineOutcome.Calculated && amount is > 0m)
        {
            if (currency is not null && currency != row.CurrencyCode)
            {
                (status, reasonKey) = (SettlementLineOutcome.Incomplete, SettlementRules.CurrencyKey);
            }
            else if (own is { } fixedComponent)
            {
                // S1.82a: the component was chosen when the salary was paid early, so the policy need not name one.
                if (await ComponentProblemAsync(row.CompanyId, fixedComponent, SettlementRules.Recovers(kind), periodEnd, ct).ConfigureAwait(false) is { } refused)
                {
                    (status, reasonKey) = (SettlementLineOutcome.Incomplete, refused);
                }
                else
                {
                    component = fixedComponent;
                }
            }
            else if (policy.Rule is null)
            {
                (status, reasonKey) = (policy.VersionId is null ? SettlementLineOutcome.RuleMissing : SettlementLineOutcome.Incomplete, policy.Problem ?? SettlementCalculation.NoRule);
            }
            else if (!policy.Rule.Components.TryGetValue(kind, out var code) || await ComponentIdAsync(row.CompanyId, code, ct).ConfigureAwait(false) is not { } found)
            {
                (status, reasonKey) = (SettlementLineOutcome.Incomplete, ComponentMissing);
            }
            else if (await ComponentProblemAsync(row.CompanyId, found, SettlementRules.Recovers(kind), periodEnd, ct).ConfigureAwait(false) is { } problem)
            {
                (status, reasonKey) = (SettlementLineOutcome.Incomplete, problem);
            }
            else
            {
                component = found;
            }
        }

        var line = new FinalSettlementLine
        {
            Id = Guid.CreateVersion7(now), CompanyId = row.CompanyId, SettlementId = row.Id, Kind = kind, ComponentId = component,
            Amount = status == SettlementLineOutcome.Calculated ? amount ?? 0m : 0m, Basis = JsonSerializer.SerializeToDocument(basis, JsonSerializerOptions.Web), Source = source,
            LineStatus = status, ReasonKey = reasonKey, ItemId = itemId, SourceId = sourceId, Steps = JsonSerializer.SerializeToDocument(steps, JsonSerializerOptions.Web),
            CreatedAt = now, CreatedBy = user, UpdatedAt = now, UpdatedBy = user, RowVersion = 1,
        };
        db.Add(line);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return line.Id;
    }

    private Task<Guid?> ComponentIdAsync(Guid companyId, string code, CancellationToken ct) =>
        db.Set<PayComponent>().AsNoTracking().Where(c => c.CompanyId == companyId && c.Code == code && !c.IsDeleted && c.IsActive).Select(c => (Guid?)c.Id).FirstOrDefaultAsync(ct);

    /// <summary>Why a component cannot carry a settlement line: unknown, without a version in force at the period's end, statutory, or of the wrong direction (null: any).</summary>
    private async Task<string?> ComponentProblemAsync(Guid companyId, Guid componentId, bool? recovers, DateOnly periodEnd, CancellationToken ct)
    {
        var component = await db.Set<PayComponent>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == componentId && c.CompanyId == companyId && !c.IsDeleted && c.IsActive, ct).ConfigureAwait(false);
        if (component is null)
        {
            return ComponentUnknown;
        }

        var flags = await db.Set<PayComponentVersion>().AsNoTracking().Where(v => v.ComponentId == componentId && v.ValidFrom <= periodEnd && (v.ValidTo == null || v.ValidTo > periodEnd))
            .Select(v => v.StatutoryFlags).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (flags is null || (flags.RootElement.ValueKind == JsonValueKind.Object && flags.RootElement.TryGetProperty("statutory", out var s) && s.ValueKind == JsonValueKind.True))
        {
            return ComponentUnknown;
        }

        return recovers switch
        {
            true when component.Kind != "deduction" => ComponentKind,
            false when component.Kind is not ("earning" or "reimbursement") => ComponentKind,
            null when component.Kind is not ("earning" or "reimbursement" or "deduction") => ComponentKind,
            _ => null,
        };
    }

    private async Task<decimal> ThresholdAsync(Guid companyId, CancellationToken ct)
    {
        var value = (await settings.GetAsync(SettlementEvents.WriteOffThresholdSetting, new SettingContext(companyId, null), ct).ConfigureAwait(false)).Value;
        return value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var d) ? d : 0m;
    }

    private static JsonElement Json<T>(T value) => JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web);
}

/// <summary>Small JSON helpers of the settlement.</summary>
internal static class SettlementJson
{
    public static string? GetPropertyOrNull(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
