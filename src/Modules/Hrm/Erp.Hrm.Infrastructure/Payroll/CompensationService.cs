using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Contracts.Recruitment;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Hrm.Infrastructure.Recruitment;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using JobApplication = Erp.Hrm.Domain.Generated.Application;

namespace Erp.Hrm.Infrastructure.Payroll;

/// <summary>
/// Salary arrangements and revisions (slice S1.34b Build item 8; FR-HRM-PAY-04, -06, FR-HRM-CMP-03): assigns a structure with the
/// amount of each component to an employee from a date, with a reason; a later one is a revision, never an edit. The employment
/// event of kind <c>salary_revision</c> records the old and new structure, the date and the reason, and for a backdated date the
/// periods already opened that it reaches (arrears are S1.39). While <c>hrm.pay.change_approval</c> is on the change is held for a
/// second person (FR-XM-32). Amounts are salary-class data (GHR-06): reading needs <c>hrm.pay.compensation.read</c> and the field
/// class; writing needs edit access to it.
/// </summary>
internal sealed class CompensationService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISettings settings,
    IHeldChanges held,
    IFieldEncryptorProvider keys,
    ISensitiveAccessLog accessLog,
    EmploymentApplier applier,
    Erp.Kernel.Contracts.Metadata.IOptionListReader optionLists) : ICompensationService
{
    private static readonly string[] AmountFields = ["amount", "percent"];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> AssignAsync(Guid employmentId, CompensationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(PayPermissions.CompensationCreate, cancellationToken).ConfigureAwait(false)
            || !await permissions.HasPermissionAsync(PayPermissions.CompensationLinesCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId, cancellationToken).ConfigureAwait(false);
        if (employment is null || !await scope.AllowsActionAsync(employment, EmploymentAccess.Scope, PayPermissions.CompensationCreate, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        // Nobody sets their own pay (FR-XM-32; the approval handler refuses it as well, review S1.34b L7).
        if (await OwnEmployment.IsAsync(db, employment, actor.UserId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(CompensationChangeHandler.OwnPay);
        }

        var probe = new CompensationAssignment { CompanyId = employment.CompanyId, EmploymentId = employment.Id, CurrencyCode = string.Empty };
        if (!await scope.AllowsAsync(probe, CompensationAssignmentAccess.Scope, "create", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (request.StructureId is null)
        {
            errors["structureId"] = [PersonService.Required];
        }

        if (request.ValidFrom is null)
        {
            errors["validFrom"] = [PayComponentService.ValidFromRequired];
        }

        if (string.IsNullOrWhiteSpace(request.ReasonCode))
        {
            errors["reasonCode"] = [PersonService.Required];
        }

        if (request.Lines is not { Count: > 0 })
        {
            errors["lines"] = [PersonService.Required];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var structureId = request.StructureId!.Value;
        var from = request.ValidFrom!.Value;

        // Amounts are salary-class data: the caller needs edit access to them (GHR-06).
        var map = await fields.ForAsync(CompensationLineAccess.Fields, "create", employment.CompanyId, cancellationToken).ConfigureAwait(false);

        // Every new row writes amount and percent (empty is a value too), so both need edit access whatever the lines carry: a revision
        // with units only would otherwise wipe the amounts of someone who cannot edit them (review S1.34b M1).
        if (AmountFields.Where(k => !map.CanEdit(k)).ToList() is { Count: > 0 } denied)
        {
            return new PeopleResult(PeopleOutcome.Invalid, FieldShaping.NotEditable, FieldErrors: denied.ToDictionary(f => f, _ => new[] { FieldShaping.NotEditable }, StringComparer.Ordinal));
        }

        // One currency per structure from the date (the structure's components say it); the company's when they disagree (then refused).
        var currencies = await db.Set<SalaryStructureComponent>().AsNoTracking()
            .Where(r => r.StructureId == structureId && r.ValidFrom <= from && (r.ValidTo == null || r.ValidTo > from)).Select(r => r.CurrencyCode).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false);
        var currency = currencies.Count == 1
            ? currencies[0]
            : (await db.Database.SqlQuery<string>($"select base_currency_code::text as \"Value\" from org.companies where id = {employment.CompanyId}").ToListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault() ?? string.Empty;
        var plan = new CompensationPlan(
            employment.Id,
            employment.CompanyId,
            structureId,
            from,
            request.ReasonCode!.Trim(),
            string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim(),
            currency,
            [.. request.Lines!.Select(l => new CompensationLineDto(l.ComponentId ?? Guid.Empty, l.Amount is { } a ? ComponentRules.Money(a) : null, l.Percent, l.Units))],
            request.IncrementProposalId,
            request.Correction == true);

        return await SaveAsync(employment, plan, request.Reason, alwaysHeld: false, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> RequestForOfferAsync(Guid offerId, Guid? structureId, string? reasonCode, DateOnly? payFrom, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.OffersHire, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var offer = await db.Set<Offer>().AsNoTracking().FirstOrDefaultAsync(o => o.Id == offerId, cancellationToken).ConfigureAwait(false);
        var application = offer is null ? null : await db.Set<JobApplication>().AsNoTracking().FirstOrDefaultAsync(a => a.Id == offer.ApplicationId, cancellationToken).ConfigureAwait(false);
        if (offer is null || application is null || !await scope.WorksOnAsync(application, RecruitmentPermissions.OffersHire, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        // Only what was approved, accepted and countersigned, and only for the employment this very offer filled.
        var employment = offer.EmploymentId is { } id ? await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == id, cancellationToken).ConfigureAwait(false) : null;
        if (employment is null || offer.Status != OfferCodes.Accepted || offer.CountersignedAt is null || employment.CompanyId != application.CompanyId)
        {
            return PeopleResult.Conflict(OfferService.NotAccepted);
        }

        if (await OwnEmployment.IsAsync(db, employment, actor.UserId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(CompensationChangeHandler.OwnPay);
        }

        if (structureId is not { } structure)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["structureId"] = [OfferService.StructureRequired] });
        }

        var lines = await db.Set<OfferLine>().AsNoTracking().Where(l => l.OfferId == offerId).ToListAsync(cancellationToken).ConfigureAwait(false);
        var components = await ComponentIdsAsync(employment.CompanyId, [.. lines.Select(l => l.ComponentCode)], cancellationToken).ConfigureAwait(false);
        if (lines.Count == 0 || lines.Any(l => !components.ContainsKey(l.ComponentCode)))
        {
            return PeopleResult.Conflict(OfferService.ComponentUnknown);
        }

        // A salary change from the offer's first day or later is recorded already: the pay of the offer then needs a day after it, which HR names and payroll approves (R-3574).
        var latest = await LatestPayAsync(db, employment.Id, offer.StartDate, cancellationToken).ConfigureAwait(false);
        if (payFrom is { } day && day != offer.StartDate && (latest is null || day <= latest))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["payFrom"] = [OfferService.PayFromRefused] });
        }

        if (latest is not null && (payFrom ?? offer.StartDate) <= latest)
        {
            return PeopleResult.Conflict(OfferService.LaterPay);
        }

        // The pay of a promotion or a transfer goes with it: it is always held while that waits for its own approval (R-3572).
        var move = offer.MoveEventId is { } eventId ? await db.Set<EmploymentEvent>().AsNoTracking().Where(e => e.Id == eventId).Select(e => e.Kind).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) : null;
        var waits = offer.MoveEventId is { } moving && await EventStandings.OfAsync(db, moving, cancellationToken).ConfigureAwait(false) == EventStanding.Waiting;
        var usual = move switch { null => OfferService.FirstPay, "promotion" => "promotion_pay", _ => "structure_change" };

        // The currency is the offer's: a structure in another currency is refused by the plan's check, its amounts are never taken for that currency.
        var plan = new CompensationPlan(
            employment.Id, employment.CompanyId, structure, payFrom ?? offer.StartDate, string.IsNullOrWhiteSpace(reasonCode) ? usual : reasonCode.Trim(), OfferService.PayNote(offer.Id), lines[0].CurrencyCode,
            [.. lines.Select(l => new CompensationLineDto(components[l.ComponentCode], ComponentRules.Money(l.Amount), null, null))], MoveEventId: offer.MoveEventId);
        var alwaysHeld = waits || !await MayChangeAsync(employment, cancellationToken).ConfigureAwait(false);
        await using var tx = await HrmTransactions.BeginAsync(db, cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.offers where id = {offerId} for update", cancellationToken).ConfigureAwait(false); // before the employment, as the hire does
        var result = await SaveAsync(employment, plan, OfferService.PayReasonKey, alwaysHeld, cancellationToken).ConfigureAwait(false);
        if (result.Outcome is not (PeopleOutcome.Pending or PeopleOutcome.Created))
        {
            return result; // nothing was written
        }

        // The offer names its own request, so its page never takes another change of this person's salary for it (R-3574).
        var asked = result.Outcome == PeopleOutcome.Pending ? JsonSerializer.SerializeToElement(result.Body, JsonSerializerOptions.Web).GetProperty("requestId").GetGuid() : (Guid?)null;
        var row = await db.Set<Offer>().FirstAsync(o => o.Id == offerId, cancellationToken).ConfigureAwait(false);
        if (row.PayRequestId != asked)
        {
            row.PayRequestId = asked;
            EmploymentApplier.Bump(row, clock.UtcNow, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <summary>The start of the latest salary arrangement of an employment that starts on a day or after it; null when there is none (R-3574).</summary>
    internal static Task<DateOnly?> LatestPayAsync(HrmDbContext db, Guid employmentId, DateOnly from, CancellationToken ct) =>
        CompensationPlanner.Live(db.Set<CompensationAssignment>().AsNoTracking()).Where(a => a.EmploymentId == employmentId && a.ValidFrom >= from).MaxAsync(a => (DateOnly?)a.ValidFrom, ct);

    public async Task<IReadOnlyList<StructureChoice>> StructureChoicesAsync(Guid companyId, DateOnly from, string? currency, IReadOnlyCollection<string> componentCodes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(componentCodes);
        var known = await ComponentIdsAsync(companyId, componentCodes, cancellationToken).ConfigureAwait(false);
        var found = await CompensationPlanner.FitAsync(db, companyId, from, currency, [.. componentCodes.Select(c => known.TryGetValue(c, out var id) ? id : (Guid?)null)], cancellationToken).ConfigureAwait(false);
        return [.. found.Select(f => new StructureChoice(f.Structure.Id, f.Structure.Code, f.Structure.NameI18n.Deserialize<Dictionary<string, string>>() ?? [], f.Problem))];
    }

    private async Task<Dictionary<string, Guid>> ComponentIdsAsync(Guid companyId, IReadOnlyCollection<string> codes, CancellationToken ct) =>
        await db.Set<PayComponent>().AsNoTracking().Where(c => c.CompanyId == companyId && !c.IsDeleted && codes.Contains(c.Code)).ToDictionaryAsync(c => c.Code, c => c.Id, StringComparer.Ordinal, ct).ConfigureAwait(false);

    /// <summary>Checks the plan under the employment's lock and applies it, or holds it for a second person: by the setting, or always for a caller who has no right over salaries.</summary>
    private async Task<PeopleResult> SaveAsync(Employment employment, CompensationPlan plan, string? reason, bool alwaysHeld, CancellationToken cancellationToken)
    {
        var employmentId = employment.Id;
        try
        {
            await using var tx = await HrmTransactions.BeginAsync(db, cancellationToken).ConfigureAwait(false);
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.employments where id = {employmentId} for update", cancellationToken).ConfigureAwait(false);
            var (problems, problem) = await CompensationPlanner.CheckAsync(db, optionLists, employment, plan, deciding: false, cancellationToken).ConfigureAwait(false);
            if (problem is not null)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return PeopleResult.Conflict(problem);
            }

            if (problems.Count > 0)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return PeopleResult.Fields(problems);
            }

            var approval = await settings.GetAsync(HrmSettingKeys.HrmPayChangeApproval, (Guid?)employment.CompanyId, cancellationToken).ConfigureAwait(false);
            if (alwaysHeld || plan.Correction || approval.Value.ValueKind != JsonValueKind.False) // a correction reaches back: always a second person (R-3768)
            {
                var payload = PayHeldChanges.Seal(await keys.GetAsync(cancellationToken).ConfigureAwait(false), plan);
                var requestId = await held.SubmitAsync(
                    new HeldChangeRequest(PayHeldChanges.CompensationKind, EmploymentAccess.Scope.Resource, employment.Id, payload, string.IsNullOrWhiteSpace(reason) ? null : reason.Trim()),
                    tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                return new PeopleResult(PeopleOutcome.Pending, Body: new { status = "pending", requestId });
            }

            var today = await applier.TodayAsync(employment.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
            var tracked = await db.Set<Employment>().FirstAsync(e => e.Id == employmentId, cancellationToken).ConfigureAwait(false);
            var (assignment, affected) = await CompensationPlanner.ApplyAsync(db, applier, tracked, plan, today, clock.UtcNow, actor.UserId, cancellationToken).ConfigureAwait(false);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: new { status = "applied", id = assignment.Id, validFrom = assignment.ValidFrom, backdated = plan.ValidFrom < today || affected.Count > 0, affectedPeriods = affected });
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return Refusal(pg);
        }
    }

    public async Task<PeopleResult> GetAsync(Guid employmentId, DateOnly? asOf, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PayPermissions.CompensationRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId, cancellationToken).ConfigureAwait(false);
        if (employment is null || !await scope.AllowsActionAsync(employment, EmploymentAccess.Scope, PayPermissions.CompensationRead, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        // The right to read salaries must cover this very employee: without this check the field plan answers for a row outside every payroll role from all the caller's roles together (review S1.86 H1).
        var salary = new CompensationAssignment { CompanyId = employment.CompanyId, EmploymentId = employment.Id, CurrencyCode = string.Empty };
        if (!await scope.AllowsAsync(salary, CompensationAssignmentAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var day = asOf ?? await applier.TodayAsync(employment.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var assignments = await db.Set<CompensationAssignment>().AsNoTracking().Where(a => a.EmploymentId == employmentId).OrderBy(a => a.ValidFrom).ThenBy(a => a.CreatedAt).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = assignments.Select(a => a.Id).ToList();
        var lines = await (from l in db.Set<CompensationLine>().AsNoTracking()
                           join c in db.Set<PayComponent>().AsNoTracking() on l.ComponentId equals c.Id
                           where ids.Contains(l.AssignmentId)
                           orderby c.PayslipOrder, c.Code
                           select new { Line = l, c.Code, c.Kind }).ToListAsync(cancellationToken).ConfigureAwait(false);

        // Salary-class fields: hidden without the field class, per row under the caller's data scope (GHR-06).
        var assignmentPlan = await fields.PlanAsync(CompensationAssignmentAccess.Fields, CompensationAssignmentAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var assignmentAccess = await assignmentPlan.ResolveAsync(assignments, Source, cancellationToken).ConfigureAwait(false);
        var linePlan = await fields.PlanAsync(CompensationLineAccess.Fields, CompensationLineAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var lineAccess = await linePlan.ResolveAsync([.. lines.Select(l => l.Line)], Source, cancellationToken).ConfigureAwait(false);

        var events = await db.Set<EmploymentEvent>().AsNoTracking().Where(e => e.EmploymentId == employmentId && e.Kind == "salary_revision").ToDictionaryAsync(e => e.Id, cancellationToken).ConfigureAwait(false);
        var views = new List<Dictionary<string, object?>>();
        for (var i = 0; i < assignments.Count; i++)
        {
            var a = assignments[i];
            var view = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = a.Id,
                ["structureId"] = a.StructureId,
                ["eventId"] = a.EventId,
                ["currencyCode"] = a.CurrencyCode,
                ["validFrom"] = a.ValidFrom,
                ["validTo"] = a.ValidTo,
                ["current"] = a.ValidFrom <= day && (a.ValidTo == null || a.ValidTo > day),
                ["replaced"] = a.ValidTo == a.ValidFrom, // G7 (R-3768): corrected from its first day, in force on no day
                ["reasonCode"] = events.GetValueOrDefault(a.EventId)?.ReasonCode,
                ["revision"] = events.GetValueOrDefault(a.EventId)?.Changes is { } changes ? JsonSerializer.Deserialize<JsonElement>(changes.RootElement.GetRawText()) : null,
            };
            if (assignmentAccess[i].Shows("gross_amount"))
            {
                view["grossAmount"] = a.GrossAmount;
            }

            view["lines"] = lines.Select((l, j) => (l, j)).Where(x => x.l.Line.AssignmentId == a.Id).Select(x =>
            {
                var line = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["id"] = x.l.Line.Id,
                    ["componentId"] = x.l.Line.ComponentId,
                    ["componentCode"] = x.l.Code,
                    ["kind"] = x.l.Kind,
                    ["units"] = x.l.Line.Units,
                };
                if (lineAccess[x.j].Shows("amount"))
                {
                    line["amount"] = x.l.Line.Amount;
                }

                if (lineAccess[x.j].Shows("percent"))
                {
                    line["percent"] = x.l.Line.Percent;
                }

                return line;
            }).ToList();
            views.Add(view);
        }

        // Reading a person's salary is written to the access log, as every other read of salary-class data is (S1.86, R-2413).
        List<string> shown = [];
        if (assignmentAccess.Any(m => m.Shows("gross_amount")))
        {
            shown.Add("gross_amount");
        }

        shown.AddRange(AmountFields.Where(f => lineAccess.Any(m => m.Shows(f))));
        if (shown.Count > 0)
        {
            await accessLog.RecordAsync("hrm.compensation_assignments", employmentId, shown, "view", assignments.Count, cancellationToken).ConfigureAwait(false);
        }

        var waiting = await held.PendingAsync(PayHeldChanges.CompensationKind, employmentId, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            employmentId,
            asOf = day,
            current = views.FirstOrDefault(v => (bool)v["current"]!),
            history = views,
            pending = waiting.Count,
            lockedUntil = await LockedMonths.WithoutResultAsync(db, employmentId, cancellationToken).ConfigureAwait(false), // a salary from this day or before is not paid for the locked months (review S1.86 M7)
            mayChange = await MayChangeAsync(employment, cancellationToken).ConfigureAwait(false),
        });
    }

    /// <summary>
    /// Whether <see cref="AssignAsync"/> would let this caller change this employee's salary at all, so a page offers the action only then (S1.86, R-2412): the two permissions,
    /// never one's own pay, the company in scope, and edit access to the amounts. The change asks all of it again.
    /// </summary>
    private async Task<bool> MayChangeAsync(Employment employment, CancellationToken ct)
    {
        if (await OwnEmployment.IsAsync(db, employment, actor.UserId, ct).ConfigureAwait(false)
            || !await permissions.HasPermissionAsync(PayPermissions.CompensationCreate, ct).ConfigureAwait(false)
            || !await permissions.HasPermissionAsync(PayPermissions.CompensationLinesCreate, ct).ConfigureAwait(false)
            || !await scope.AllowsActionAsync(employment, EmploymentAccess.Scope, PayPermissions.CompensationCreate, Source, ct).ConfigureAwait(false)) // for this employee, as the change asks (S1.84c)
        {
            return false;
        }

        var probe = new CompensationAssignment { CompanyId = employment.CompanyId, EmploymentId = employment.Id, CurrencyCode = string.Empty };
        if (!await scope.AllowsAsync(probe, CompensationAssignmentAccess.Scope, "create", Source, ct).ConfigureAwait(false))
        {
            return false;
        }

        var map = await fields.ForAsync(CompensationLineAccess.Fields, "create", employment.CompanyId, ct).ConfigureAwait(false);
        return map.CanEdit("amount") && map.CanEdit("percent");
    }

    internal static PeopleResult Refusal(PostgresException pg) => pg.ConstraintName switch
    {
        "ex_compensation_assignments_employment_id" => PeopleResult.Fields(new Dictionary<string, string[]> { ["validFrom"] = [CompensationPlanner.NotLater] }),
        "uq_compensation_lines_assignment_id_component_id" => PeopleResult.Fields(new Dictionary<string, string[]> { ["lines"] = [CompensationPlanner.LineDuplicate] }),
        _ => PersonService.Refusal(pg),
    };
}
