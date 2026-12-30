using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Learning;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Learning;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Learning.Bonds;

/// <summary>
/// Training bonds (slice S1.50b Build item 7; FR-HRM-LND-06, FR-XM-29, FR-XM-32, CR-113 Q4). HR enters a bond (amount, obligation period, recovery rule: the customer's own
/// values); an employee who leaves during the obligation has it worked out in the final settlement (<see cref="BondRecoveryCalculator"/>, never around the engine); a waiver
/// is asked for with a reason and decided by the approval route <c>hrm.bond_waiver</c> (the kernel refuses the requester and the employee). A bond is never deleted: it ends as
/// fulfilled, recovered or waived. Reads are inside the data scope of the grant on <c>hrm.training_bonds</c>; amounts need the salary class.
/// </summary>
internal sealed class BondService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    EmploymentApplier applier,
    IWorkflowService workflow) : IBondService
{
    private static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice"];
    private static readonly string[] SettlementInPlay = [SettlementStatuses.Submitted, SettlementStatuses.Approved, SettlementStatuses.Paid];

    private DbContextScopeSource Source => new(db);

    private async Task<PeopleResult> InTransactionAsync(Func<Task<PeopleResult>> work, CancellationToken ct)
    {
        try
        {
            var strategy = db.Database.CreateExecutionStrategy();
            PeopleResult result = PeopleResult.NotFound;
            await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                result = await work().ConfigureAwait(false);
                if (result.Outcome is PeopleOutcome.Created or PeopleOutcome.Done or PeopleOutcome.Pending)
                {
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    await tx.RollbackAsync(ct).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
            return result;
        }
        catch (WorkflowException ex)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(ex.ErrorKey);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }
    }

    public async Task<PeopleResult> CreateAsync(BondInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(BondPermissions.Manage, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (input.EmploymentId is not { } employmentId || employmentId == Guid.Empty)
        {
            errors["employmentId"] = [LearningRules.Required];
        }

        if (input.Amount is not > 0m || decimal.Round(input.Amount.Value, 4) != input.Amount.Value)
        {
            errors["amount"] = [BondRules.AmountPositive];
        }

        var currency = input.CurrencyCode?.Trim().ToUpperInvariant();
        if (currency is not { Length: 3 } || !currency.All(char.IsAsciiLetterUpper))
        {
            errors["currencyCode"] = [BondRules.CurrencyInvalid];
        }

        if (input.ObligationFrom is not { } from || input.ObligationUntil is not { } until || until < from)
        {
            errors["obligationUntil"] = [BondRules.PeriodInvalid];
        }

        if (input.RecoveryRule is null || !BondRules.Rules.Contains(input.RecoveryRule, StringComparer.Ordinal))
        {
            errors["recoveryRule"] = [BondRules.RuleInvalid];
        }

        var note = string.IsNullOrWhiteSpace(input.Note) ? null : input.Note.Trim();
        if (note is { Length: > 500 })
        {
            errors["note"] = [BondRules.NoteTooLong];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == input.EmploymentId, ct).ConfigureAwait(false);
        if (employment is null || !await scope.AllowsAsync(new TrainingBond { CompanyId = employment.CompanyId, EmploymentId = employment.Id }, TrainingBondAccess.Scope, "manage", Source, ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (!CurrentStatuses.Contains(employment.Status))
        {
            return PeopleResult.Conflict(LearningRules.EmploymentClosed);
        }

        // FR-XM-32: nobody binds themselves to a bond of their own making.
        if (await OwnEmployment.IsAsync(db, employment, actor.UserId, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(BondRules.OwnBond);
        }

        if (input.EnrolmentId is { } enrolmentId
            && !await db.Set<SessionEnrollment>().AsNoTracking().AnyAsync(e => e.Id == enrolmentId && e.EmploymentId == employment.Id && e.CompanyId == employment.CompanyId, ct).ConfigureAwait(false))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["enrolmentId"] = [BondRules.EnrolmentMismatch] });
        }

        if (await db.Set<FinalSettlement>().AsNoTracking().AnyAsync(s => s.EmploymentId == employment.Id && SettlementInPlay.Contains(s.Status), ct).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(BondRules.InSettlement);
        }

        return await InTransactionAsync(async () =>
        {
            var now = clock.UtcNow;
            var row = new TrainingBond
            {
                Id = Guid.CreateVersion7(now), CompanyId = employment.CompanyId, EmploymentId = employment.Id, EnrollmentId = input.EnrolmentId,
                BondAmount = input.Amount!.Value, CurrencyCode = currency!, ObligationFrom = input.ObligationFrom, ObligationUntil = input.ObligationUntil!.Value,
                RecoveryRule = input.RecoveryRule!, Note = note, Status = BondRules.Active, CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
            };
            db.Add(row);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: new { id = row.Id, employmentId = row.EmploymentId, status = row.Status, rowVersion = row.RowVersion });
        }, ct).ConfigureAwait(false);
    }

    public async Task<PeopleResult> ListAsync(string? status, Guid? employmentId, int? limit, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(BondPermissions.Read, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var query = await scope.ApplyAsync(db.Set<TrainingBond>().AsNoTracking(), TrainingBondAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(status))
        {
            query = query.Where(b => b.Status == status);
        }

        if (employmentId is { } eid)
        {
            query = query.Where(b => b.EmploymentId == eid);
        }

        var total = await query.CountAsync(ct).ConfigureAwait(false);
        var rows = await query.OrderBy(b => b.Status == BondRules.Active ? 0 : 1).ThenBy(b => b.ObligationUntil).ThenBy(b => b.Id).Take(Math.Clamp(limit ?? 200, 1, 500)).ToListAsync(ct).ConfigureAwait(false);
        var ids = rows.Select(r => r.EmploymentId).Distinct().ToList();
        var people = (await (from e in db.Set<Employment>().AsNoTracking()
                             join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                             where ids.Contains(e.Id)
                             select new { e.Id, e.EmployeeNo, p.FirstName, p.LastName }).ToListAsync(ct).ConfigureAwait(false))
            .ToDictionary(x => x.Id, x => (x.EmployeeNo, Name: string.Join(' ', new[] { x.FirstName, x.LastName }.Where(n => !string.IsNullOrWhiteSpace(n)))));
        var maps = await (await fields.PlanAsync(TrainingBondAccess.Fields, TrainingBondAccess.Scope, "read", Source, ct).ConfigureAwait(false)).ResolveAsync(rows, Source, ct).ConfigureAwait(false);
        var seeAmounts = rows.Where((_, i) => maps[i].Shows("bond_amount")).Select(b => b.Id).ToHashSet(); // person by person (S1.84b, R-2297)

        foreach (var company in rows.Where(b => seeAmounts.Contains(b.Id)).GroupBy(b => b.CompanyId))
        {
            await accessLog.RecordAsync("hrm.training_bonds", company.Key, ["bond_amount", "recovered_amount"], "view", company.Count(), ct).ConfigureAwait(false); // GHR-06; HR reads amounts since G34 (R-3876)
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            total,
            bonds = rows.Select(b =>
            {
                var person = people.GetValueOrDefault(b.EmploymentId);
                var amounts = seeAmounts.Contains(b.Id);
                return new
                {
                    id = b.Id, employmentId = b.EmploymentId, employeeNo = person.EmployeeNo, name = person.Name, status = b.Status, currencyCode = b.CurrencyCode,
                    amount = amounts ? (decimal?)b.BondAmount : null, recoveredAmount = amounts ? b.RecoveredAmount : null, recoveryRule = b.RecoveryRule,
                    obligationFrom = b.ObligationFrom, obligationUntil = b.ObligationUntil, note = b.Note, waiverPending = b.WaiverInstanceId != null, waiverReason = b.WaiverReason,
                    waivedAt = b.WaivedAt, recoveredOn = b.RecoveredOn, rowVersion = b.RowVersion,
                };
            }).ToList(),
        });
    }

    public async Task<PeopleResult> RecoveryAsync(Guid bondId, DateOnly? lastWorkingDay, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(BondPermissions.Read, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var bond = await db.Set<TrainingBond>().AsNoTracking().FirstOrDefaultAsync(b => b.Id == bondId, ct).ConfigureAwait(false);
        if (bond is null || !await scope.AllowsAsync(bond, TrainingBondAccess.Scope, "read", Source, ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (!(await fields.LevelAsync(TrainingBondAccess.Fields, TrainingBondAccess.Scope, bond, "bond_amount", Source, ct).ConfigureAwait(false)).Shows())
        {
            return PeopleResult.Forbidden();
        }

        var day = lastWorkingDay ?? await applier.TodayAsync(bond.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
        var recovery = BondRules.Recover(Terms(bond), day);
        await accessLog.RecordAsync("hrm.training_bonds", bond.CompanyId, ["bond_amount"], "view", 1, ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            bondId = bond.Id, status = bond.Status, asOf = day, amount = recovery.Amount, currencyCode = bond.CurrencyCode, rule = recovery.Rule,
            totalMonths = recovery.TotalMonths, servedMonths = recovery.ServedMonths, steps = recovery.Steps,
        });
    }

    public async Task<PeopleResult> RequestWaiverAsync(Guid bondId, BondWaiverInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(BondPermissions.Waive, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<TrainingBond>().AsNoTracking().FirstOrDefaultAsync(b => b.Id == bondId, ct).ConfigureAwait(false);
        if (peek is null || !await scope.AllowsAsync(peek, TrainingBondAccess.Scope, "waive", Source, ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var reason = string.IsNullOrWhiteSpace(input.Reason) ? null : input.Reason.Trim();
        if (reason is null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [BondRules.ReasonRequired] });
        }

        if (reason.Length > 500)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [LearningRules.TextTooLong] });
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == peek.EmploymentId, ct).ConfigureAwait(false);
        if (await OwnEmployment.IsAsync(db, employment, actor.UserId, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(BondRules.OwnBond); // FR-XM-32
        }

        return await InTransactionAsync(async () =>
        {
            var row = await db.Set<TrainingBond>().FirstAsync(b => b.Id == bondId, ct).ConfigureAwait(false);
            if (input.RowVersion is { } version && version != row.RowVersion)
            {
                return PeopleResult.Conflict(PersonService.Concurrency);
            }

            if (row.Status != BondRules.Active)
            {
                return PeopleResult.Conflict(BondRules.NotActive);
            }

            if (row.WaiverInstanceId is not null)
            {
                return PeopleResult.Conflict(BondRules.WaiverPending);
            }

            if (await db.Set<FinalSettlement>().AsNoTracking().AnyAsync(s => s.EmploymentId == row.EmploymentId && SettlementInPlay.Contains(s.Status), ct).ConfigureAwait(false))
            {
                return PeopleResult.Conflict(BondRules.InSettlement);
            }

            var now = clock.UtcNow;
            row.WaiverReason = reason;
            row.WaiverRequestedBy = actor.UserId;
            EmploymentApplier.Bump(row, now, actor.UserId);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["company"] = JsonSerializer.SerializeToElement(row.CompanyId.ToString()),
                ["employment"] = JsonSerializer.SerializeToElement(employment.Id.ToString()),
                ["employee_no"] = JsonSerializer.SerializeToElement(employment.EmployeeNo),
                ["obligation_until"] = JsonSerializer.SerializeToElement(row.ObligationUntil.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)),
                ["reason"] = JsonSerializer.SerializeToElement(reason),
            };
            if (employment.UserRef is { } employee)
            {
                values["employee"] = JsonSerializer.SerializeToElement(employee.ToString());
            }

            var transaction = db.Database.CurrentTransaction!.GetDbTransaction();
            var started = await workflow.StartAsync(new WorkflowStartRequest(BondWaiverFlow.DocumentType, row.Id, row.CompanyId, await OwnEmployment.UsersAsync(db, employment, ct).ConfigureAwait(false), values), transaction, ct).ConfigureAwait(false);
            row.WaiverInstanceId = started.InstanceId;
            row.RowVersion++;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Pending, Body: new { id = row.Id, status = row.Status, instanceId = started.InstanceId, rowVersion = row.RowVersion });
        }, ct).ConfigureAwait(false);
    }

    internal static BondTerms Terms(TrainingBond b) =>
        new(b.Id, b.BondAmount, b.CurrencyCode, b.ObligationFrom ?? b.ObligationUntil, b.ObligationUntil, b.RecoveryRule);
}
