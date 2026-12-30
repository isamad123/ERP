using System.Text.Json;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll;

/// <summary>One line of a compensation plan: a component with an amount, a percentage or units (money as an exact decimal).</summary>
public sealed record CompensationLineDto(Guid ComponentId, decimal? Amount, decimal? Percent, decimal? Units);

/// <summary>
/// A salary arrangement or revision for an employee from a date: what the service asks for, what is held for a second person while
/// <c>hrm.pay.change_approval</c> is on, and what the approval applies (slice S1.34b, FR-HRM-PAY-04, -06).
/// </summary>
public sealed record CompensationPlan(
    Guid EmploymentId,
    Guid CompanyId,
    Guid StructureId,
    DateOnly ValidFrom,
    string ReasonCode,
    string? Notes,
    string CurrencyCode,
    IReadOnlyList<CompensationLineDto> Lines,
    Guid? IncrementProposalId = null,
    bool Correction = false,
    Guid? MoveEventId = null);

/// <summary>What a backdated revision leaves for arrears (S1.39): the period and its state when the revision was recorded.</summary>
public sealed record AffectedPeriod(Guid PayPeriodId, int PeriodNo, int TaxYear, string Status);

/// <summary>
/// The rules and the writing of a salary arrangement or revision (slice S1.34b Build item 8; FR-HRM-PAY-04, -06, CMP-03), in one
/// place used by the service (to refuse early) and by the approval handler (to refuse again and apply). A revision is never an
/// edit: the row in force ends where the new one starts, and the employment event of kind <c>salary_revision</c> records the old
/// and the new structure, the date, the reason and, for a backdated one, the periods already opened that the date reaches (the
/// event raised for S1.39 carries them; arrears are not computed here). Every check is repeated when the approver agrees.
/// </summary>
internal static class CompensationPlanner
{
    public const string NotLater = "errors.hrm.pay.compensation_not_later";
    public const string BeforeJoining = "errors.hrm.pay.compensation_before_joining";
    public const string StructureUnknown = "errors.hrm.pay.compensation_structure_unknown";
    public const string StructureEmpty = "errors.hrm.pay.compensation_structure_empty";
    public const string LineComponent = "errors.hrm.pay.compensation_line_component";
    public const string LineDuplicate = "errors.hrm.pay.compensation_line_duplicate";
    public const string MandatoryMissing = "errors.hrm.pay.compensation_mandatory_missing";
    public const string CurrencyMismatch = "errors.hrm.pay.compensation_currency";
    public const string ReasonUnknown = "errors.hrm.pay.compensation_reason";
    public const string AfterEnd = "errors.hrm.pay.compensation_after_end";
    public const string IncrementProposalNotApproved = "errors.hrm.comp.increment_not_approved";
    public const string NotesTooLong = "errors.hrm.field.too_long";
    public const string MoveWaiting = "errors.hrm.pay.compensation_move_waiting";
    public const string MoveEnded = "errors.hrm.pay.compensation_move_ended";
    public const int NotesLength = 2000;

    /// <summary>G7 (R-3768): there is no salary to correct.</summary>
    public const string NothingToCorrect = "errors.hrm.pay.compensation_nothing_to_correct";

    /// <summary>G7 (R-3768): a correction starts on the first day of the newest salary; only the first salary may start earlier.</summary>
    public const string CorrectionDay = "errors.hrm.pay.compensation_correction_day";

    /// <summary>
    /// The arrangements that are or were in force on some day: one that was wrong from its first day and replaced ends on the day it began (G7, R-3768). Whoever asks for the arrangements of a span of days
    /// starts from these: its overlap condition alone would still find the replaced one.
    /// </summary>
    public static IQueryable<CompensationAssignment> Live(IQueryable<CompensationAssignment> rows) => rows.Where(a => a.ValidTo == null || a.ValidTo > a.ValidFrom);

    private static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice"];

    /// <summary>
    /// Checks the plan against the database as it stands: field to error keys (empty when it can be applied). The pay that goes with a promotion or a transfer may be asked for while that waits, and is
    /// decided (<paramref name="deciding"/>) only once it stands: it never takes effect without it (G15, R-3572).
    /// </summary>
    public static async Task<(Dictionary<string, string[]> Errors, string? Problem)> CheckAsync(HrmDbContext db, Erp.Kernel.Contracts.Metadata.IOptionListReader optionLists, Employment employment, CompensationPlan plan, bool deciding, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        void Fail(string field, string key) => errors[field] = [.. errors.GetValueOrDefault(field, []).Append(key).Distinct(StringComparer.Ordinal)];
        if (!CurrentStatuses.Contains(employment.Status))
        {
            return (errors, EmploymentService.NotCurrent);
        }

        if (plan.MoveEventId is { } move)
        {
            var standing = await EventStandings.OfAsync(db, move, ct).ConfigureAwait(false);
            if (standing == EventStanding.Ended || (deciding && standing == EventStanding.Waiting))
            {
                return (errors, standing == EventStanding.Ended ? MoveEnded : MoveWaiting);
            }
        }

        if (plan.ValidFrom < employment.JoiningDate)
        {
            Fail("validFrom", BeforeJoining);
        }

        // Nothing starts on or after a recorded end (as the employment change service refuses, review S1.34b M6).
        if (await db.Set<EmploymentEvent>().AsNoTracking().AnyAsync(e => e.EmploymentId == employment.Id && e.Kind == EmploymentApplier.SeparationKind
                && (e.Status == "pending_approval" || e.Status == "approved" || e.Status == "effective") && e.EffectiveDate <= plan.ValidFrom, ct).ConfigureAwait(false))
        {
            Fail("validFrom", AfterEnd);
        }

        if (!await EmploymentKinds.IsReasonAsync(optionLists, "salary_revision", plan.ReasonCode, ct).ConfigureAwait(false))
        {
            Fail("reasonCode", ReasonUnknown);
        }

        if (plan.Notes is { Length: > NotesLength })
        {
            Fail("notes", NotesTooLong);
        }

        var structure = await db.Set<SalaryStructure>().AsNoTracking().FirstOrDefaultAsync(s => s.Id == plan.StructureId && s.CompanyId == plan.CompanyId && !s.IsDeleted && s.IsActive, ct).ConfigureAwait(false);
        if (structure is null)
        {
            Fail("structureId", StructureUnknown);
            return (errors, null);
        }

        var inForce = await db.Set<SalaryStructureComponent>().AsNoTracking()
            .Where(r => r.StructureId == structure.Id && r.ValidFrom <= plan.ValidFrom && (r.ValidTo == null || r.ValidTo > plan.ValidFrom)).ToListAsync(ct).ConfigureAwait(false);
        if (inForce.Count == 0)
        {
            Fail("structureId", StructureEmpty);
        }

        if (inForce.Any(r => !string.Equals(r.CurrencyCode, plan.CurrencyCode, StringComparison.Ordinal)))
        {
            Fail("structureId", CurrencyMismatch);
        }

        if (plan.Lines.Select(l => l.ComponentId).Distinct().Count() != plan.Lines.Count)
        {
            Fail("lines", LineDuplicate);
        }

        foreach (var line in plan.Lines)
        {
            if (inForce.All(r => r.ComponentId != line.ComponentId))
            {
                Fail("lines", LineComponent);
            }
            else if (ComponentRules.CheckLine(line.Amount, line.Percent, line.Units) is { } problem)
            {
                Fail("lines", problem);
            }
        }

        if (inForce.Any(r => r.IsMandatory && plan.Lines.All(l => l.ComponentId != r.ComponentId)))
        {
            Fail("lines", MandatoryMissing);
        }

        var starts = await Live(db.Set<CompensationAssignment>().AsNoTracking()).Where(a => a.EmploymentId == employment.Id).OrderByDescending(a => a.ValidFrom).Select(a => a.ValidFrom).ToListAsync(ct).ConfigureAwait(false);
        if (!plan.Correction)
        {
            if (starts.Count > 0 && plan.ValidFrom <= starts[0])
            {
                Fail("validFrom", NotLater);
            }
        }
        else if (starts.Count == 0)
        {
            return (errors, NothingToCorrect);
        }
        else if (plan.ValidFrom != starts[0] && (starts.Count > 1 || plan.ValidFrom > starts[0]))
        {
            Fail("validFrom", CorrectionDay); // an earlier salary that has ended is a record: its days are not taken from it
        }

        // A revision that applies an increment proposal needs that proposal approved for this person (slice S1.44a): a stale or foreign one is void.
        if (plan.IncrementProposalId is { } proposalId
            && !await db.Set<IncrementProposal>().AsNoTracking().AnyAsync(p => p.Id == proposalId && p.EmploymentId == employment.Id && p.Status == "approved", ct).ConfigureAwait(false))
        {
            Fail("incrementProposalId", IncrementProposalNotApproved);
        }

        return (errors, null);
    }

    /// <summary>
    /// The active structures of a company and why lines for <paramref name="components"/> in <paramref name="currency"/> from a day do not fit into each: the very questions
    /// <see cref="CheckAsync"/> asks of a structure, for all of them at once (G15, R-3528). A component of null stands for a code the company does not know.
    /// </summary>
    public static async Task<IReadOnlyList<(SalaryStructure Structure, string? Problem)>> FitAsync(HrmDbContext db, Guid companyId, DateOnly from, string? currency, IReadOnlyCollection<Guid?> components, CancellationToken ct)
    {
        var structures = await db.Set<SalaryStructure>().AsNoTracking().Where(s => s.CompanyId == companyId && !s.IsDeleted && s.IsActive).OrderBy(s => s.Code).ToListAsync(ct).ConfigureAwait(false);
        var ids = structures.Select(s => s.Id).ToList();
        var rows = (await db.Set<SalaryStructureComponent>().AsNoTracking()
            .Where(r => ids.Contains(r.StructureId) && r.ValidFrom <= from && (r.ValidTo == null || r.ValidTo > from)).ToListAsync(ct).ConfigureAwait(false)).ToLookup(r => r.StructureId);
        return [.. structures.Select(s =>
        {
            var inForce = rows[s.Id].ToList();
            var problem = inForce.Count == 0 ? StructureEmpty
                : currency is not null && inForce.Any(r => !string.Equals(r.CurrencyCode, currency, StringComparison.Ordinal)) ? CurrencyMismatch
                : components.Any(c => inForce.All(r => r.ComponentId != c)) ? LineComponent
                : inForce.Any(r => r.IsMandatory && !components.Contains(r.ComponentId)) ? MandatoryMissing
                : null;
            return (s, problem);
        })];
    }

    /// <summary>
    /// Writes the event, closes the row in force, opens the new row with its lines and raises <c>hrm.compensation.changed</c>. The
    /// caller has checked the plan and saves. Returns the new assignment and what a backdated date reaches.
    /// </summary>
    public static async Task<(CompensationAssignment Assignment, IReadOnlyList<AffectedPeriod> Affected)> ApplyAsync(
        HrmDbContext db, EmploymentApplier applier, Employment employment, CompensationPlan plan, DateOnly today, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        var previous = await Live(db.Set<CompensationAssignment>()).Where(a => a.EmploymentId == employment.Id && (a.ValidTo == null || a.ValidTo > plan.ValidFrom)).OrderByDescending(a => a.ValidFrom).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var kinds = await db.Set<PayComponent>().AsNoTracking().Where(c => plan.Lines.Select(l => l.ComponentId).Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Kind, ct).ConfigureAwait(false);
        var payGroupId = await db.Set<EmploymentAssignment>().AsNoTracking()
            .Where(a => a.EmploymentId == employment.Id && a.ValidFrom <= plan.ValidFrom && (a.ValidTo == null || a.ValidTo > plan.ValidFrom)).Select(a => a.PayGroupId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var affected = payGroupId is { } group
            ? await db.Set<PayPeriod>().AsNoTracking().Where(p => p.PayGroupId == group && p.EndDate >= plan.ValidFrom && p.Status != "future").OrderBy(p => p.StartDate)
                .Select(p => new AffectedPeriod(p.Id, p.PeriodNo, p.TaxYear, p.Status)).ToListAsync(ct).ConfigureAwait(false)
            : [];

        var evt = new EmploymentEvent
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = plan.CompanyId,
            EmploymentId = employment.Id,
            Kind = "salary_revision",
            ReasonCode = plan.ReasonCode,
            EffectiveDate = plan.ValidFrom,
            Notes = plan.Notes,
            Status = plan.ValidFrom <= today ? "effective" : "approved",
            Changes = JsonSerializer.SerializeToDocument(new
            {
                compensation = new
                {
                    previousStructureId = previous?.StructureId,
                    structureId = plan.StructureId,
                    validFrom = plan.ValidFrom,
                    backdated = plan.ValidFrom < today || affected.Count > 0,
                    affectedPeriods = affected,
                    corrects = plan.Correction ? previous?.Id : null,
                },
            }, JsonSerializerOptions.Web),
            CreatedAt = now,
            CreatedBy = actor,
            UpdatedAt = now,
            UpdatedBy = actor,
            RowVersion = 1,
        };
        db.Add(evt);
        if (previous is not null)
        {
            previous.ValidTo = plan.Correction ? previous.ValidFrom : plan.ValidFrom; // a corrected row was never right on any day (R-3768); otherwise the old row ends where the new one starts (before the new row exists: the periods may not overlap)
            EmploymentApplier.Bump(previous, now, actor);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false); // the event first: the assignment refers to it

        var gross = plan.Lines.Where(l => l.Amount is not null && kinds.GetValueOrDefault(l.ComponentId) == "earning").Sum(l => l.Amount!.Value);
        var assignment = new CompensationAssignment
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = plan.CompanyId,
            EmploymentId = employment.Id,
            StructureId = plan.StructureId,
            EventId = evt.Id,
            CurrencyCode = plan.CurrencyCode,
            IncrementProposalId = plan.IncrementProposalId,
            GrossAmount = ComponentRules.Money(gross),
            ValidFrom = plan.ValidFrom,
            CreatedAt = now,
            CreatedBy = actor,
            UpdatedAt = now,
            UpdatedBy = actor,
            RowVersion = 1,
        };
        db.Add(assignment);
        await db.SaveChangesAsync(ct).ConfigureAwait(false); // the lines refer to the assignment
        foreach (var line in plan.Lines)
        {
            db.Add(new CompensationLine
            {
                Id = Guid.CreateVersion7(now),
                CompanyId = plan.CompanyId,
                AssignmentId = assignment.Id,
                ComponentId = line.ComponentId,
                Amount = line.Amount is { } a ? ComponentRules.Money(a) : null,
                Percent = line.Percent,
                Units = line.Units,
                CreatedAt = now,
                CreatedBy = actor,
                UpdatedAt = now,
                UpdatedBy = actor,
                RowVersion = 1,
            });
        }

        if (plan.IncrementProposalId is { } incrementId)
        {
            await MarkIncrementAppliedAsync(db, applier, employment, plan, incrementId, assignment, today, affected.Count > 0, now, actor, ct).ConfigureAwait(false);
        }

        applier.RaiseFor(PayEvents.CompensationChanged, "hrm.employment", employment.Id, now, actor, new
        {
            employmentId = employment.Id,
            companyId = plan.CompanyId,
            eventId = evt.Id,
            assignmentId = assignment.Id,
            previousAssignmentId = previous?.Id,
            structureId = plan.StructureId,
            previousStructureId = previous?.StructureId,
            validFrom = plan.ValidFrom,
            reasonCode = plan.ReasonCode,
            backdated = plan.ValidFrom < today || affected.Count > 0,
            earliestDate = plan.ValidFrom,
            affectedPeriodIds = affected.Select(p => p.PayPeriodId).ToList(),
        });
        return (assignment, affected);
    }

    /// <summary>
    /// The proposal the revision applies becomes applied with the new row named (same transaction), the cycle becomes applied when none of its proposals is left to apply, and
    /// <c>hrm.increment.applied</c> is raised for the person (slice S1.44a). A backdated date reaches S1.39a through <c>hrm.compensation.changed</c>; no arrears are written here.
    /// </summary>
    private static async Task MarkIncrementAppliedAsync(
        HrmDbContext db, EmploymentApplier applier, Employment employment, CompensationPlan plan, Guid proposalId, CompensationAssignment assignment, DateOnly today, bool reachesOpenPeriods, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        var proposal = await db.Set<IncrementProposal>().FirstAsync(p => p.Id == proposalId, ct).ConfigureAwait(false);
        proposal.Status = "applied";
        proposal.AppliedAssignmentId = assignment.Id;
        proposal.AppliedAt = now;
        EmploymentApplier.Bump(proposal, now, actor);
        var remaining = await db.Set<IncrementProposal>().AsNoTracking().AnyAsync(p => p.CycleId == proposal.CycleId && p.Status == "approved" && p.Id != proposal.Id, ct).ConfigureAwait(false);
        if (!remaining && await db.Set<IncrementCycle>().FirstOrDefaultAsync(c => c.Id == proposal.CycleId && c.Status == "approved", ct).ConfigureAwait(false) is { } cycle)
        {
            cycle.Status = "applied";
            EmploymentApplier.Bump(cycle, now, actor);
        }

        applier.RaiseFor(Contracts.Compensation.IncrementEvents.Applied, Contracts.Compensation.IncrementEvents.AggregateType, proposal.Id, now, actor, new
        {
            employmentId = employment.Id,
            companyId = plan.CompanyId,
            cycleId = proposal.CycleId,
            proposalId = proposal.Id,
            assignmentId = assignment.Id,
            validFrom = plan.ValidFrom,
            backdated = plan.ValidFrom < today || reachesOpenPeriods,
        });
    }
}
