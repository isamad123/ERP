using System.Text.Json;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Settlements;

/// <summary>
/// The settlement's lines as payroll inputs (slice S1.43 Build items 3 and 5; the S1.39b hook): a final-settlement run pays each leaver's period in full and adds, as component
/// amounts, the payable lines of the leaver's settlement that names the run (a line with a component and an amount; a line whose rule is missing has neither). The engine's
/// result line of each is stored on the settlement line (so the settlement knows the run worked out exactly its lines) and cleared when the run's results are replaced.
/// Serves final-settlement runs only.
/// </summary>
internal sealed class SettlementInputProvider(HrmDbContext db) : IPayInputProvider, IPayResultLineRelease
{
    public const string ProviderCode = "settlement";
    public const string Source = "hrm.final_settlement_lines";

    private static readonly string[] Live = ["draft", "calculated", "blocked", "submitted", "approved"];

    public string Code => ProviderCode;

    public bool Serves(string runKind, bool full) => runKind == PayRunKinds.FinalSettlement;

    public async Task<IReadOnlyList<PayInputItem>> ForAsync(PayInputRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.RunKind != PayRunKinds.FinalSettlement)
        {
            return [];
        }

        var ids = request.EmploymentIds.ToList();
        var lines = await (from l in db.Set<FinalSettlementLine>().AsNoTracking()
                           join s in db.Set<FinalSettlement>().AsNoTracking() on l.SettlementId equals s.Id
                           where s.PayRunId == request.PayRunId && ids.Contains(s.EmploymentId) && Live.Contains(s.Status) && l.ComponentId != null && l.Amount != 0m
                           orderby l.Id
                           select new { l.Id, s.EmploymentId, l.ComponentId, l.Amount }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. lines.Select(l => new PayInputItem(l.EmploymentId, ProviderCode, Source, l.Id, ComponentId: l.ComponentId, Amount: l.Amount))];
    }

    public async Task ConsumedAsync(PayInputsConsumed consumed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(consumed);
        foreach (var item in consumed.Items.Where(i => i.Item.Provider == ProviderCode && i.Item.SourceId is not null && i.ResultLineId is not null))
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"update hrm.final_settlement_lines set result_line_id = {item.ResultLineId} where id = {item.Item.SourceId}", cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task ReleaseAsync(IReadOnlyCollection<Guid> resultLineIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resultLineIds);
        if (resultLineIds.Count == 0)
        {
            return;
        }

        var ids = resultLineIds.ToArray();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            update hrm.final_settlement_lines l set result_line_id = null
            where l.result_line_id = any({ids}) and exists (select 1 from hrm.final_settlements s where s.id = l.settlement_id and s.status not in ('paid', 'cancelled'))
            """, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// The settlement at its run's lock and payment (slice S1.43 Build item 5; FR-XM-29, FR-XM-05). Before the lock: every leaver of a final-settlement run has an approved settlement
/// whose payable lines are exactly what the run worked out. At the lock, in its transaction: each recovered loan or advance is settled in the loan ledger by the amount the
/// settlement recovered (entry <c>settlement_recovery</c>, its open installments settled early, the loan settled when nothing is left; S1.41's receipt rule, R-182), and the leave
/// the settlement paid out is posted as <c>encashment</c> entries (dated in the next open period when the last day is locked, S1.31); what was set aside for the leaver is released (S1.83b). When the run is paid, the settlement is
/// paid and final.
/// </summary>
internal static class SettlementLocking
{
    public const string NotApproved = "errors.hrm.settlement.run_settlement_not_approved";
    public const string ReopenRefused = "errors.hrm.settlement.run_reopen";
    public const string ReversalRefused = "errors.hrm.settlement.result_reversal";
    public const string RecalculationRefused = "errors.hrm.settlement.run_frozen";

    /// <summary>
    /// The employees of a final-settlement run whose settlement is not approved, or does not agree with the run's result (<see cref="SettlementReadiness"/>, including the net the
    /// approver saw), with the reason of each (empty: the run may lock).
    /// </summary>
    public static async Task<IReadOnlyList<(Guid EmploymentId, string Key, Dictionary<string, object?> Facts)>> NotReadyAsync(HrmDbContext db, PayRun run, CancellationToken ct)
    {
        if (run.Kind != PayRunKinds.FinalSettlement)
        {
            return [];
        }

        var members = await db.Set<PayRunEmployee>().AsNoTracking().Where(e => e.PayRunId == run.Id && e.Status != "excluded").Select(e => e.EmploymentId).ToListAsync(ct).ConfigureAwait(false);
        var settlements = await db.Set<FinalSettlement>().AsNoTracking().Where(s => s.PayRunId == run.Id && s.Status == SettlementStatuses.Approved).ToListAsync(ct).ConfigureAwait(false);
        var notReady = members.Where(m => settlements.All(s => s.EmploymentId != m)).Select(m => (m, NotApproved, new Dictionary<string, object?>())).ToList();
        foreach (var s in settlements.Where(s => members.Contains(s.EmploymentId)))
        {
            var result = await db.Set<PayResult>().AsNoTracking().FirstOrDefaultAsync(r => r.PayRunId == run.Id && r.EmploymentId == s.EmploymentId, ct).ConfigureAwait(false);
            if (result is null)
            {
                notReady.Add((s.EmploymentId, SettlementReadiness.RunStale, new Dictionary<string, object?>()));
            }
            else if (await SettlementReadiness.CheckAsync(db, s, result, sent: true, ct).ConfigureAwait(false) is { } refused)
            {
                notReady.Add((s.EmploymentId, refused.Key, refused.Facts));
            }
        }

        return notReady;
    }

    /// <summary>Posts what the approved settlements of a locked final-settlement run recovered and paid out (in the lock's transaction). Answers the counts for the stage log.</summary>
    public static async Task<Dictionary<string, object?>> PostAsync(HrmDbContext db, PayRun run, DateOnly paymentDate, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        var loans = 0;
        var leave = 0;
        var leaveRefused = 0;
        var bonds = 0;
        var early = 0;
        var released = 0;
        if (run.Kind != PayRunKinds.FinalSettlement)
        {
            return [];
        }

        foreach (var settlement in await db.Set<FinalSettlement>().AsNoTracking().Where(s => s.PayRunId == run.Id && s.Status == SettlementStatuses.Approved).ToListAsync(ct).ConfigureAwait(false))
        {
            var lines = await db.Set<FinalSettlementLine>().AsNoTracking().Where(l => l.SettlementId == settlement.Id && l.Amount > 0m).ToListAsync(ct).ConfigureAwait(false);
            foreach (var line in lines.Where(l => l.Kind is "loan_recovery" or "advance_recovery" && l.SourceId is not null))
            {
                await LoanLedger.LockAsync(db, line.SourceId!.Value, ct).ConfigureAwait(false);
                var loan = await db.Set<Loan>().FirstOrDefaultAsync(l => l.Id == line.SourceId, ct).ConfigureAwait(false);
                if (loan is null)
                {
                    continue;
                }

                db.Add(LoanLedger.Entry(loan, "settlement_recovery", -line.Amount, paymentDate, SettlementEvents.SourceType, settlement.Id, null, now, actor));
                var open = await db.Set<LoanInstallment>().Where(i => i.LoanId == loan.Id && (i.Status == "scheduled" || i.Status == "skipped")).OrderByDescending(i => i.Seq).ToListAsync(ct).ConfigureAwait(false);
                var left = line.Amount;
                foreach (var installment in open)
                {
                    if (left <= 0m)
                    {
                        break;
                    }

                    if (left >= installment.PrincipalAmount)
                    {
                        left -= installment.PrincipalAmount;
                        installment.InterestAmount = 0m;
                        installment.Status = "settled_early";
                    }
                    else
                    {
                        installment.PrincipalAmount -= left;
                        left = 0m;
                    }

                    EmploymentApplier.Bump(installment, now, actor);
                }

                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                var balance = await LoanLedger.BalanceAsync(db, loan.Id, ct).ConfigureAwait(false);
                if (balance == 0m && loan.Status == "active")
                {
                    loan.Status = "settled";
                    EmploymentApplier.Bump(loan, now, actor);
                }

                db.Add(LoanLedger.Event(LoanEvents.InstallmentRecovered, loan, new
                {
                    loanId = loan.Id, loanNo = loan.LoanNo, companyId = loan.CompanyId, employmentId = loan.EmploymentId, kind = "settlement", principalAmount = line.Amount, interestAmount = 0m,
                    currencyCode = loan.CurrencyCode, payRunId = run.Id, installmentId = (Guid?)null, txnDate = LoanLedger.Iso(paymentDate), settled = balance == 0m,
                }, now, actor));
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                loans++;
            }

            early += await EarlySalary.EarlySalaryLedger.SettleAsync(db, run, settlement, lines, paymentDate, now, actor, ct).ConfigureAwait(false); // S1.82a

            // The leave paid out: one encashment entry per leave type, dated in the next open period when the last day is locked (S1.31); a refusal leaves the ledger as it was
            // and is recorded in the run's stage log (the money is in the run; the payout entry is posted by hand, R-483).
            foreach (var line in lines.Where(l => l.Kind == "leave_encashment"))
            {
                if (!line.Basis.RootElement.TryGetProperty("payouts", out var payouts) || payouts.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var day = await Attendance.AttendancePeriodQueries.OpenDateAsync(db, settlement.EmploymentId, settlement.LastWorkingDay!.Value, ct).ConfigureAwait(false);
                foreach (var p in payouts.EnumerateArray())
                {
                    // S1.83b (R-2147): in the year that holds the days; what a year end already took out is not taken out again (a line made before has neither value).
                    var type = p.GetProperty("leaveTypeId").GetGuid();
                    var units = p.TryGetProperty("ledgerUnits", out var held) ? held.GetDecimal() : p.GetProperty("units").GetDecimal();
                    var year = p.TryGetProperty("ledgerYear", out var holds) ? holds.GetInt32() : p.GetProperty("leaveYear").GetInt32();
                    if (units <= 0m)
                    {
                        continue;
                    }

                    var tx = db.Database.CurrentTransaction!;
                    await tx.CreateSavepointAsync("settlement_leave", ct).ConfigureAwait(false);
                    try
                    {
                        leave += await db.Database.ExecuteSqlInterpolatedAsync($"""
                            insert into hrm.leave_ledger (id, company_id, employment_id, leave_type_id, leave_year, entry_date, kind, quantity, expires_on, source_type, source_id,
                                                          policy_version_id, reverses_entry_id, reason, created_at, created_by)
                            values ({Guid.CreateVersion7(now)}, {settlement.CompanyId}, {settlement.EmploymentId}, {type}, {year}, {day}, 'encashment',
                                    {-units}, null, {SettlementEvents.SourceType}, {settlement.Id}, null, null, {"final settlement " + run.RunNo}, {now}, {actor})
                            on conflict (source_type, source_id, kind, leave_type_id) where source_id is not null do nothing
                            """, ct).ConfigureAwait(false);
                        await Leave.LeaveExpiries.TakeBackAsync(db, settlement.EmploymentId, type, year, settlement.LastWorkingDay!.Value, onlyWhileNegative: true, now, actor, ct).ConfigureAwait(false); // R-3234
                        await tx.ReleaseSavepointAsync("settlement_leave", ct).ConfigureAwait(false);
                    }
                    catch (Npgsql.PostgresException)
                    {
                        await tx.RollbackToSavepointAsync("settlement_leave", ct).ConfigureAwait(false);
                        leaveRefused++;
                    }
                }
            }

            // What was set aside month by month for the gratuity and the leave this settlement pays is released (S1.83b, R-2145; FR-HRM-CMP-07): the payment is the run's own cost.
            released += await Compensation.LiabilityRows.ReleaseSettledAsync(db, run, settlement, now, actor, ct).ConfigureAwait(false);

            // Training bonds (S1.50b item 7, LND-06): the bonds the settlement's bond_recovery line was worked out from are closed by the lock, as recovered (the amount they
            // recovered) or fulfilled (nothing to recover). A waiver or a new bond cannot happen once the settlement is sent, so the figures are the ones the approver saw.
            if (await db.Set<FinalSettlementLine>().AsNoTracking().AnyAsync(l => l.SettlementId == settlement.Id && l.Kind == "bond_recovery" && (l.LineStatus == "calculated" || l.LineStatus == "not_applicable"), ct).ConfigureAwait(false)
                && settlement.LastWorkingDay is { } lastDay)
            {
                foreach (var bond in await db.Set<TrainingBond>().Where(b => b.EmploymentId == settlement.EmploymentId && b.Status == "active" && b.ObligationUntil > lastDay).ToListAsync(ct).ConfigureAwait(false))
                {
                    var recovery = Erp.Hrm.Application.Learning.BondRules.Recover(Learning.Bonds.BondService.Terms(bond), lastDay);
                    bond.Status = recovery.Amount > 0m ? "recovered" : "fulfilled";
                    bond.RecoveredAmount = recovery.Amount;
                    bond.RecoveredOn = paymentDate;
                    EmploymentApplier.Bump(bond, now, actor);
                    bonds++;
                }

                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }
        }

        return new Dictionary<string, object?> { ["loansSettled"] = loans, ["leavePosted"] = leave, ["leaveRefused"] = leaveRefused, ["bondsClosed"] = bonds, ["earlyReleasesSettled"] = early, ["liabilitiesReleased"] = released };
    }

    /// <summary>The run was paid: its approved settlements are paid and from now on never change (FR-XM-05); the event says so without an amount.</summary>
    public static async Task<int> PaidAsync(HrmDbContext db, PayRun run, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        if (run.Kind != PayRunKinds.FinalSettlement)
        {
            return 0;
        }

        var rows = await db.Set<FinalSettlement>().Where(s => s.PayRunId == run.Id && s.Status == SettlementStatuses.Approved).ToListAsync(ct).ConfigureAwait(false);
        foreach (var row in rows)
        {
            row.Status = SettlementStatuses.Paid;
            row.PaidAt = now;
            EmploymentApplier.Bump(row, now, actor);
            db.Add(new OutboxMessage
            {
                Id = Guid.CreateVersion7(now), OccurredAt = now, EventType = SettlementEvents.Paid, AggregateType = SettlementEvents.AggregateType, AggregateId = row.Id,
                Payload = JsonSerializer.SerializeToDocument(new { settlementId = row.Id, employmentId = row.EmploymentId, companyId = row.CompanyId, payRunId = run.Id }, JsonSerializerOptions.Web),
                Headers = JsonSerializer.SerializeToDocument(new { actor }, JsonSerializerOptions.Web),
            });
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return rows.Count;
    }
}
