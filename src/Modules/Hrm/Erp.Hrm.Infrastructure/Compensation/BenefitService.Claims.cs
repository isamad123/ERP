using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Compensation;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Compensation;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Expenses;
using Erp.Hrm.Infrastructure.People;
using Erp.Hrm.Infrastructure.Policies;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Compensation;

/// <summary>
/// Claims under a benefit plan (slice S1.44a Build item 3; G8, CR-236; FR-HRM-CMP-05, GHR-06, FR-XM-05, FR-XM-27, FR-XM-32): sending, the decision with its yearly limit and its reason, the way the plan pays
/// (<see cref="BenefitClaimPayments"/>) and the person's own page. Whoever is a party (the person, or whoever sent the claim for them) never decides or pays it. A patient, a paper and the reason of a decision are
/// health data: they never reach the notice, the journal or the payment run.
/// </summary>
internal sealed partial class BenefitService
{
    public const string PaidByPayment = "errors.hrm.benefit.paid_by_payment";
    public const string NoPayGroup = "errors.hrm.benefit.no_pay_group";
    public const string NoOpenPeriod = "errors.hrm.benefit.no_open_period";
    public const string CurrencyMismatch = "errors.hrm.benefit.currency_mismatch";

    public const string DateInFuture = "errors.hrm.benefit.claim_in_future";
    public const string TooManyDecimals = "errors.hrm.benefit.amount_decimals";
    public const string NotWaitingForSalary = "errors.hrm.benefit.claim_not_with_salary";
    public const string MoveBusy = "errors.hrm.benefit.move_busy";
    public const string InARun = "errors.hrm.benefit.claim_in_a_run";
    public const string LeftBeforeNext = "errors.hrm.benefit.left_before_next_salary";

    public async Task<PeopleResult> ClaimsAsync(Guid companyId, Guid? employmentId, string? status, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CompensationPermissions.ClaimsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var enrolments = db.Set<BenefitEnrollment>().AsNoTracking().Where(e => e.CompanyId == companyId);
        if (employmentId is { } emp) { enrolments = enrolments.Where(e => e.EmploymentId == emp); }
        enrolments = await scope.ApplyActionAsync(enrolments, BenefitEnrollmentAccess.Scope, CompensationPermissions.ClaimsRead, Source, cancellationToken).ConfigureAwait(false);
        var query = db.Set<BenefitClaim>().AsNoTracking().Where(c => c.CompanyId == companyId && enrolments.Any(e => e.Id == c.EnrollmentId));
        if (!string.IsNullOrWhiteSpace(status)) { query = query.Where(c => c.Status == status); }
        var rows = await query.OrderByDescending(c => c.ClaimDate).ThenBy(c => c.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { companyId, claims = await ShapeClaimsAsync(rows, companyId, own: false, cancellationToken).ConfigureAwait(false) });
    }

    public async Task<PeopleResult> SubmitClaimAsync(BenefitClaimRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(CompensationPermissions.ClaimsCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (request.EnrollmentId is null) { errors["enrollmentId"] = [PersonService.Required]; }
        if (request.ClaimDate is null) { errors["claimDate"] = [PersonService.Required]; }
        if (request.AmountClaimed is null) { errors["amountClaimed"] = [PersonService.Required]; }
        else if (request.AmountClaimed <= 0m) { errors["amountClaimed"] = [BenefitRules.AmountInvalid]; }
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        // A claim has only the company as its own scope: who may act on it is decided by the data scope of the employee's enrolment, also for the right to submit (S1.84b, R-2288): an employee,
        // who submits their own, submits nothing for the people another role lets them read.
        var enrolment = await db.Set<BenefitEnrollment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == request.EnrollmentId, cancellationToken).ConfigureAwait(false);
        if (enrolment is null || !await scope.AllowsActionAsync(enrolment, BenefitEnrollmentAccess.Scope, CompensationPermissions.ClaimsCreate, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound; // another person's enrolment is not described
        }

        var date = request.ClaimDate!.Value;
        if (enrolment.ValidFrom > date || (enrolment.ValidTo is { } to && date >= to))
        {
            return PeopleResult.Conflict(NotInForce);
        }

        if (request.PatientRelationId is { } patient && !enrolment.CoveredRelationIds.Contains(patient))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["patientRelationId"] = [PatientNotCovered] });
        }

        var now = clock.UtcNow;
        if (date > await applier.TodayAsync(enrolment.CompanyId, now, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["claimDate"] = [DateInFuture] }); // the date decides which year's limit it uses
        }

        if (!BenefitRules.Payable(request.AmountClaimed!.Value, await DecimalsAsync(enrolment.PlanId, cancellationToken).ConfigureAwait(false)))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["amountClaimed"] = [TooManyDecimals] });
        }

        var row = new BenefitClaim
        {
            Id = Guid.CreateVersion7(now), CompanyId = enrolment.CompanyId, EnrollmentId = enrolment.Id, ClaimDate = date, PatientRelationId = request.PatientRelationId,
            AmountClaimed = Money(request.AmountClaimed)!.Value, FileIds = [], Status = BenefitRules.Submitted, PaymentStatus = "none",
            CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
        };
        db.Set<BenefitClaim>().Add(row);
        var person = await db.Set<Employment>().AsNoTracking().Where(e => e.Id == enrolment.EmploymentId).Select(e => e.UserRef).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        db.Add(Event(BenefitClaimEvents.Submitted, row.Id, new Dictionary<string, object?>
        {
            ["company_id"] = row.CompanyId, ["claim_no"] = BenefitRules.ClaimNo(row.Id), ["link"] = "/payroll/benefits", ["entered_by"] = actor.UserId, ["claimant"] = person ?? actor.UserId,
        }, now));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Created, Body: new { id = row.Id, claimNo = BenefitRules.ClaimNo(row.Id), status = row.Status });
    }

    public async Task<PeopleResult> DecideClaimAsync(Guid id, BenefitClaimDecision request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(CompensationPermissions.ClaimsDecide, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var claim = await db.Set<BenefitClaim>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, cancellationToken).ConfigureAwait(false);
        var enrolment = claim is null ? null : await db.Set<BenefitEnrollment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == claim.EnrollmentId, cancellationToken).ConfigureAwait(false);
        if (claim is null || enrolment is null || !await scope.AllowsAsync(enrolment, BenefitEnrollmentAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        // The right must be held for the claim's company: the records may come from another role (review S1.84 O1, R-2287).
        if (!await caller.CoversCompanyAsync(CompensationPermissions.ClaimsDecide, claim.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (await IsPartyAsync(claim, enrolment, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(SelfDecision); // nobody decides their own claim (FR-XM-32)
        }

        if (claim.Status != BenefitRules.Submitted)
        {
            return PeopleResult.Conflict(ClaimNotWaiting);
        }

        var decision = request.Decision ?? string.Empty;
        var approve = decision == "approve";
        var amount = approve ? Money(request.AmountApproved) : null;
        if (BenefitRules.CheckDecision(decision, claim.AmountClaimed, amount) is { } bad)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { [approve ? "amountApproved" : "decision"] = [bad] });
        }

        if (approve && !BenefitRules.Payable(request.AmountApproved!.Value, await DecimalsAsync(enrolment.PlanId, cancellationToken).ConfigureAwait(false)))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["amountApproved"] = [TooManyDecimals] }); // it would be booked with them and paid without
        }

        if (approve && !(await fields.ForAsync(BenefitClaimAccess.Fields, "update", claim.CompanyId, cancellationToken).ConfigureAwait(false)).CanEdit("amount_approved"))
        {
            return PeopleResult.Forbidden(NoSalaryAccess);
        }

        var reason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim();
        if (reason is null ? BenefitRules.NeedsReason(decision, claim.AmountClaimed, amount) : reason.Length > BenefitClaimDecision.MaxReason)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [reason is null ? BenefitRules.ReasonRequired : BenefitRules.ReasonTooLong] });
        }

        var proof = await files.CurrentAsync(BenefitClaimEvents.OwnerType, claim.Id, null, cancellationToken).ConfigureAwait(false); // the proof as it stood when decided
        var now = clock.UtcNow;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (await DecideAsync(claim.Id, enrolment, approve, amount, reason, [.. proof], now, cancellationToken).ConfigureAwait(false) is { } refused)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                db.ChangeTracker.Clear();
                return refused;
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.CheckViolation or PostgresErrorCodes.UniqueViolation })
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(ClaimNotWaiting);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { id = claim.Id, status = approve ? BenefitRules.Approved : BenefitRules.Rejected });
    }

    /// <summary>
    /// The decision itself, in its transaction. The decisions of one person in one plan follow each other under a lock, so two approvals never use the same rest of the yearly limit (R-3312). An approval keeps the way the
    /// plan pays on that day (R-3310); a claim paid with the salary gets its payroll input here, a refusal of which (no pay group, no open period) leaves the claim waiting and says why.
    /// </summary>
    private async Task<PeopleResult?> DecideAsync(Guid claimId, BenefitEnrollment enrolment, bool approve, decimal? amount, string? reason, Guid[] proof, DateTimeOffset now, CancellationToken ct)
    {
        var personId = await db.Set<Employment>().AsNoTracking().Where(e => e.Id == enrolment.EmploymentId).Select(e => e.PersonId).FirstAsync(ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({"hrm.benefit_claims:" + personId + enrolment.PlanId}, 0))", ct).ConfigureAwait(false);
        var claim = (await db.Set<BenefitClaim>().FromSqlInterpolated($"select * from hrm.benefit_claims where id = {claimId} for update").ToListAsync(ct).ConfigureAwait(false)).Single();
        if (claim.Status != BenefitRules.Submitted)
        {
            return PeopleResult.Conflict(ClaimNotWaiting);
        }

        var plan = await db.Set<BenefitPlan>().AsNoTracking().FirstAsync(p => p.Id == enrolment.PlanId, ct).ConfigureAwait(false);
        var byCompany = approve && BenefitClaimPayment.ByCompany(plan.ClaimsPaidVia);
        if (approve && await LimitAsync(claim.ClaimDate, enrolment, plan, ct).ConfigureAwait(false) is { } limit && amount > limit.Left)
        {
            return PeopleResult.Conflict(BenefitLimits.OverLimit, new Dictionary<string, object?> { ["limit"] = LimitBody(limit), ["currencyCode"] = plan.CurrencyCode });
        }

        if (byCompany)
        {
            var today = await applier.TodayAsync(claim.CompanyId, now, ct).ConfigureAwait(false);
            if (await ClaimComponentProblemAsync(claim.CompanyId, plan.ClaimsPaidVia, plan.ClaimComponentId, today, ct).ConfigureAwait(false) is { } unusable)
            {
                return PeopleResult.Conflict(unusable);
            }

            if (plan.ClaimsPaidVia == BenefitClaimPayment.Payroll)
            {
                var (period, problem) = await ExpensePayrollInputs.NextPeriodAsync(db, enrolment.EmploymentId, plan.CurrencyCode, today, ct).ConfigureAwait(false);
                if (period is not { } periodId)
                {
                    return PeopleResult.Conflict(PeriodProblem(problem));
                }

                var input = ExpensePayrollInputs.New(claim.CompanyId, enrolment.EmploymentId, plan.CurrencyCode, BenefitClaimEvents.PayInputSource, claim.Id, plan.ClaimComponentId!.Value, periodId,
                    BenefitClaimPayment.StillPays(BenefitRules.Approved, plan.ClaimsPaidVia, "pending", amount), null, now, actor.UserId);
                db.Add(input);
                await db.SaveChangesAsync(ct).ConfigureAwait(false); // the input first: the claim refers to it
                claim.PayInputId = input.Id;
                claim.PayPeriodId = periodId;
            }

            db.Add(Event(BenefitClaimEvents.Approved, claim.Id, new
            {
                claimId = claim.Id, claimNo = BenefitRules.ClaimNo(claim.Id), companyId = claim.CompanyId, currencyCode = plan.CurrencyCode.Trim(), planCode = plan.Code, amount,
                date = today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            }, now));
        }

        claim.FileIds = proof;
        claim.DecisionReason = reason;
        claim.DecidedBy = actor.UserId;
        claim.DecidedAt = now;
        claim.Status = approve ? BenefitRules.Approved : BenefitRules.Rejected;
        claim.AmountApproved = amount;
        claim.PaidVia = approve ? plan.ClaimsPaidVia : null;
        claim.PaymentStatus = byCompany ? "pending" : "none";
        if (await db.Set<Employment>().AsNoTracking().Where(e => e.Id == enrolment.EmploymentId).Select(e => e.UserRef).FirstOrDefaultAsync(ct).ConfigureAwait(false) is { } person)
        {
            db.Add(Event(BenefitClaimEvents.Decided, claim.Id, new Dictionary<string, object?> { ["user_id"] = person, ["company_id"] = claim.CompanyId, ["claim_no"] = BenefitRules.ClaimNo(claim.Id), ["link"] = "/me/benefits" }, now));
        }

        EmploymentApplier.Bump(claim, now, actor.UserId);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return null;
    }

    private OutboxMessage Event(string type, Guid claimId, object payload, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now), OccurredAt = now, EventType = type, AggregateType = BenefitClaimEvents.AggregateType, AggregateId = claimId,
        Payload = JsonSerializer.SerializeToDocument(payload, JsonSerializerOptions.Web), Headers = JsonSerializer.SerializeToDocument(new { actor = actor.UserId }, JsonSerializerOptions.Web),
    };

    public async Task<PeopleResult> MarkClaimPaidAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CompensationPermissions.ClaimsUpdate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var claim = await db.Set<BenefitClaim>().FirstOrDefaultAsync(c => c.Id == id, cancellationToken).ConfigureAwait(false);
        var enrolment = claim is null ? null : await db.Set<BenefitEnrollment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == claim.EnrollmentId, cancellationToken).ConfigureAwait(false);
        if (claim is null || enrolment is null || !await scope.AllowsAsync(enrolment, BenefitEnrollmentAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        // The right must be held for the claim's company: the records may come from another role (review S1.84 O1, R-2287).
        if (!await caller.CoversCompanyAsync(CompensationPermissions.ClaimsUpdate, claim.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (await IsOwnerAsync(enrolment, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(SelfDecision);
        }

        if (claim.Status != BenefitRules.Approved)
        {
            return PeopleResult.Conflict(ClaimNotApproved);
        }

        if (BenefitClaimPayment.ByCompany(claim.PaidVia))
        {
            return PeopleResult.Conflict(PaidByPayment); // only the payment that carries it says that it is paid (G8)
        }

        var now = clock.UtcNow;
        claim.Status = BenefitRules.Paid;
        claim.PaidAt = now;
        EmploymentApplier.Bump(claim, now, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { id = claim.Id, status = claim.Status });
    }

    public async Task<PeopleResult> MoveClaimAsync(Guid id, BenefitClaimMove request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(CompensationPermissions.ClaimsUpdate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var reason = request.Reason?.Trim();
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (request.Way is null || !BenefitClaimMove.Ways.Contains(request.Way)) { errors["way"] = [request.Way is null ? PersonService.Required : BenefitClaimPayment.WayUnknown]; }
        if (string.IsNullOrEmpty(reason)) { errors["reason"] = [PersonService.Required]; }
        else if (reason.Length > BenefitClaimMove.MaxReason) { errors["reason"] = [BenefitRules.ReasonTooLong]; }
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var probe = await db.Set<BenefitClaim>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, cancellationToken).ConfigureAwait(false);
        var enrolment = probe is null ? null : await db.Set<BenefitEnrollment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == probe.EnrollmentId, cancellationToken).ConfigureAwait(false);
        if (probe is null || enrolment is null || !await scope.AllowsAsync(enrolment, BenefitEnrollmentAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (!await caller.CoversCompanyAsync(CompensationPermissions.ClaimsUpdate, probe.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (await IsOwnerAsync(enrolment, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(SelfDecision);
        }

        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var refused = await MoveAsync(id, enrolment, request.Way!, reason!, cancellationToken).ConfigureAwait(false);
            if (refused is not null)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                db.ChangeTracker.Clear();
                return refused;
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when ((ex as PostgresException ?? ex.InnerException as PostgresException) is { SqlState: PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure })
        {
            // Payroll is working out the salary that would have taken the claim and holds the change log while it waits for the claim's input (re-check N2). Nothing was changed: the caller tries again.
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(MoveBusy);
        }

        var moved = await db.Set<BenefitClaim>().AsNoTracking().FirstAsync(c => c.Id == id, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { id, paidVia = moved.PaidVia, payPeriodId = moved.PayPeriodId });
    }

    /// <summary>
    /// The move itself, in its transaction (R-3539): the waiting payroll input is held and cancelled, never edited (as <c>ExpenseSettlement</c> does, so a calculation that already read it starts over), and a new one
    /// is written for the next open month, or the claim waits for a payment run. An input a run has used stays: that run pays the claim.
    /// </summary>
    private async Task<PeopleResult?> MoveAsync(Guid id, BenefitEnrollment enrolment, string way, string reason, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var claim = (await db.Set<BenefitClaim>().FromSqlInterpolated($"select * from hrm.benefit_claims where id = {id} for update").ToListAsync(ct).ConfigureAwait(false)).Single();
        if (claim.Status != BenefitRules.Approved || claim.PaidVia != BenefitClaimPayment.Payroll)
        {
            return PeopleResult.Conflict(NotWaitingForSalary);
        }

        var inputId = claim.PayInputId;
        var input = (await db.Set<PayInput>().FromSqlInterpolated($"select * from hrm.pay_inputs where id = {inputId} for update").ToListAsync(ct).ConfigureAwait(false)).SingleOrDefault();
        if (claim.PaymentStatus != "pending" || input is not { Status: "pending" })
        {
            return PeopleResult.Conflict(InARun, new Dictionary<string, object?> { ["runId"] = input?.ConsumedByRunId });
        }

        var plan = await db.Set<BenefitPlan>().AsNoTracking().FirstAsync(p => p.Id == enrolment.PlanId, ct).ConfigureAwait(false);
        var today = await applier.TodayAsync(claim.CompanyId, now, ct).ConfigureAwait(false);
        PayInput? next = null;
        if (way == BenefitClaimMove.NextSalary)
        {
            var (period, problem) = await ExpensePayrollInputs.NextPeriodAsync(db, enrolment.EmploymentId, plan.CurrencyCode, today, ct, after: await ExpensePayrollInputs.StartOfAsync(db, input.PayPeriodId, ct).ConfigureAwait(false)).ConfigureAwait(false);
            if (period is not { } periodId)
            {
                return PeopleResult.Conflict(PeriodProblem(problem));
            }

            if (await LeftBeforeAsync(enrolment.EmploymentId, periodId, ct).ConfigureAwait(false))
            {
                return PeopleResult.Conflict(LeftBeforeNext); // the next salary would never come either
            }

            next = ExpensePayrollInputs.New(claim.CompanyId, enrolment.EmploymentId, plan.CurrencyCode, BenefitClaimEvents.PayInputSource, claim.Id, input.ComponentId, periodId,
                BenefitClaimPayments.StillPays(claim), null, now, actor.UserId);
        }
        else if (await ClaimComponentProblemAsync(claim.CompanyId, BenefitClaimPayment.PaymentRun, plan.ClaimComponentId, today, ct).ConfigureAwait(false) is { } unusable)
        {
            return PeopleResult.Conflict(unusable);
        }

        input.Status = "cancelled";
        EmploymentApplier.Bump(input, now, actor.UserId);
        await db.SaveChangesAsync(ct).ConfigureAwait(false); // the cancelled one first: one live input per claim and component
        if (next is not null)
        {
            db.Add(next);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        claim.PaidVia = next is null ? BenefitClaimPayment.PaymentRun : BenefitClaimPayment.Payroll;
        claim.PayInputId = next?.Id;
        claim.PayPeriodId = next?.PayPeriodId;
        claim.PaymentMovedAt = now;
        claim.PaymentMovedBy = actor.UserId;
        claim.PaymentMovedReason = reason;
        EmploymentApplier.Bump(claim, now, actor.UserId);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return null;
    }

    /// <summary>Whether the person's last working day, of the employment or of an accepted separation, lies before a pay period.</summary>
    private async Task<bool> LeftBeforeAsync(Guid employmentId, Guid periodId, CancellationToken ct)
    {
        var start = await db.Set<PayPeriod>().AsNoTracking().Where(p => p.Id == periodId).Select(p => p.StartDate).FirstAsync(ct).ConfigureAwait(false);
        return await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == employmentId && (e.SeparationDate < start
            || db.Set<Separation>().Any(s => s.EmploymentId == e.Id && (s.Status == "accepted" || s.Status == "completed") && s.LastWorkingDay < start)), ct).ConfigureAwait(false);
    }

    /// <summary>The refusals of <see cref="ExpensePayrollInputs.NextPeriodAsync"/> in words that fit a benefit claim.</summary>
    private static string PeriodProblem(string? problem) => problem switch
    {
        ExpenseClaimHandler.NoPayGroup => NoPayGroup, ExpenseClaimHandler.CurrencyMismatch => CurrencyMismatch, _ => NoOpenPeriod,
    };

    public async Task<PeopleResult> MineAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CompensationPermissions.EnrollmentsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var own = db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId).Select(e => e.Id);
        var enrolments = await scope.ApplyAsync(db.Set<BenefitEnrollment>().AsNoTracking().Where(e => own.Contains(e.EmploymentId)), BenefitEnrollmentAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var rows = await enrolments.OrderBy(e => e.PlanId).ThenBy(e => e.ValidFrom).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = rows.Select(e => e.Id).ToList();
        var claims = await permissions.HasPermissionAsync(CompensationPermissions.ClaimsRead, cancellationToken).ConfigureAwait(false)
            ? await db.Set<BenefitClaim>().AsNoTracking().Where(c => ids.Contains(c.EnrollmentId)).OrderByDescending(c => c.ClaimDate).ToListAsync(cancellationToken).ConfigureAwait(false)
            : null;
        var companyId = rows.Select(r => r.CompanyId).FirstOrDefault();
        DateOnly? today = claims is null || rows.Count == 0 ? null : await applier.TodayAsync(companyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            enrollments = await ShapeEnrollmentsAsync(rows, cancellationToken, today).ConfigureAwait(false),
            claims = await ShapeClaimsAsync(claims ?? [], companyId, own: true, cancellationToken).ConfigureAwait(false),
        });
    }

    // ----- the yearly limit -----

    /// <summary>
    /// What the plan allows and what is approved in the benefit year of a day, over every enrolment of the person in the plan, those of an earlier employment included (R-3312, R-3545: somebody hired again in the
    /// same year does not start with a whole limit); null when the plan sets no limit.
    /// </summary>
    private async Task<BenefitYearLimit?> LimitAsync(DateOnly day, BenefitEnrollment enrolment, BenefitPlan plan, CancellationToken ct) =>
        BenefitLimits.On(plan.Coverage.RootElement, enrolment.CoverageLevel, day,
            (await CountedAsync([enrolment.EmploymentId], [enrolment.PlanId], ct).ConfigureAwait(false)).Select(c => (c.Claim.ClaimDate, c.Claim.AmountApproved ?? 0m)));

    /// <summary>A counted claim beside the employment asked about (<c>EmploymentId</c>): the claim may be one of another employment of the same person.</summary>
    private sealed record Counted(Guid EmploymentId, BenefitEnrollment Enrolment, BenefitClaim Claim)
    {
        public Guid PlanId => Enrolment.PlanId;
    }

    /// <summary>
    /// The fields of claims as the caller sees them, by enrolment. A claim names no person, the enrolment does: asked on the claim's own table, whoever reads only their own records (every employee) was shown no amount of
    /// their own claims (found with G8).
    /// </summary>
    internal static async Task<Dictionary<Guid, FieldAccessMap>> ClaimAccessAsync(IFieldAccess fields, IReadOnlyCollection<BenefitEnrollment> enrolments, IScopeQuerySource source, CancellationToken ct)
    {
        var rows = enrolments.DistinctBy(e => e.Id).ToList();
        var plan = await fields.PlanAsync(BenefitClaimAccess.Fields, BenefitEnrollmentAccess.Scope, "read", source, ct).ConfigureAwait(false);
        return rows.Zip(await plan.ResolveAsync(rows, source, ct).ConfigureAwait(false)).ToDictionary(x => x.First.Id, x => x.Second);
    }

    /// <summary>The approved and paid claims of these people in these plans (a plan is one company's), by the employment asked about.</summary>
    private async Task<List<Counted>> CountedAsync(List<Guid> employmentIds, List<Guid> planIds, CancellationToken ct) =>
        [.. (await (from asked in db.Set<Employment>().AsNoTracking()
                    join any in db.Set<Employment>().AsNoTracking() on asked.PersonId equals any.PersonId
                    join e in db.Set<BenefitEnrollment>().AsNoTracking() on any.Id equals e.EmploymentId
                    join c in db.Set<BenefitClaim>().AsNoTracking() on e.Id equals c.EnrollmentId
                    where employmentIds.Contains(asked.Id) && planIds.Contains(e.PlanId) && (c.Status == BenefitRules.Approved || c.Status == BenefitRules.Paid)
                    select new { AskedId = asked.Id, Enrolment = e, Claim = c }).ToListAsync(ct).ConfigureAwait(false)).Select(x => new Counted(x.AskedId, x.Enrolment, x.Claim))];

    /// <summary>The decimals of the plan's currency, as the payment batches read them (two for a currency that is not on the list).</summary>
    private async Task<int> DecimalsAsync(Guid planId, CancellationToken ct) =>
        (await db.Database.SqlQuery<int>($"select c.decimals::int as \"Value\" from hrm.benefit_plans p join ref.currencies c on c.code = p.currency_code where p.id = {planId}").ToListAsync(ct).ConfigureAwait(false)).FirstOrDefault(2);

    /// <summary>
    /// The limit to show beside an enrolment on a day (<paramref name="asks"/>: a key, the enrolment and the day). It is worked out from approved amounts, so it is left out as soon as one of the counted amounts is
    /// not the reader's to see.
    /// </summary>
    private async Task<Dictionary<Guid, BenefitYearLimit>> LimitsAsync(IReadOnlyList<(Guid Key, BenefitEnrollment Enrolment, DateOnly Day)> asks, CancellationToken ct)
    {
        var planIds = asks.Select(a => a.Enrolment.PlanId).Distinct().ToList();
        var plans = asks.Count == 0 ? [] : (await db.Set<BenefitPlan>().AsNoTracking().Where(p => planIds.Contains(p.Id)).ToListAsync(ct).ConfigureAwait(false))
            .Where(p => BenefitLimits.Limited(p.Coverage.RootElement)).ToDictionary(p => p.Id);
        var asked = asks.Where(a => plans.ContainsKey(a.Enrolment.PlanId)).ToList();
        var result = new Dictionary<Guid, BenefitYearLimit>();
        if (asked.Count == 0)
        {
            return result;
        }

        var counted = await CountedAsync([.. asked.Select(a => a.Enrolment.EmploymentId).Distinct()], [.. plans.Keys], ct).ConfigureAwait(false);
        var access = await ClaimAccessAsync(fields, [.. counted.Select(c => c.Enrolment)], Source, ct).ConfigureAwait(false);
        var hidden = counted.Where(c => !access[c.Enrolment.Id].Shows("amount_approved")).Select(c => (c.EmploymentId, c.PlanId)).ToHashSet();
        foreach (var (key, enrolment, day) in asked.Where(a => !hidden.Contains((a.Enrolment.EmploymentId, a.Enrolment.PlanId))))
        {
            if (BenefitLimits.On(plans[enrolment.PlanId].Coverage.RootElement, enrolment.CoverageLevel, day,
                    counted.Where(c => c.EmploymentId == enrolment.EmploymentId && c.PlanId == enrolment.PlanId).Select(c => (c.Claim.ClaimDate, c.Claim.AmountApproved ?? 0m))) is { } limit)
            {
                result[key] = limit;
            }
        }

        return result;
    }

    /// <summary>The limits of a person's own enrolments in force today (none when <paramref name="today"/> is null).</summary>
    private Task<Dictionary<Guid, BenefitYearLimit>> LimitsAsync(List<BenefitEnrollment> rows, DateOnly? today, CancellationToken ct) =>
        LimitsAsync(today is { } day ? [.. rows.Where(r => r.ValidFrom <= day && (r.ValidTo is null || r.ValidTo > day)).Select(r => (r.Id, r, day))] : [], ct);

    private static object LimitBody(BenefitYearLimit l) => new { amount = l.Amount, approved = l.Approved, left = l.Left, from = l.From, to = l.To.AddDays(-1) };

    // ----- shaping -----

    private async Task<List<Dictionary<string, object?>>> ShapeClaimsAsync(List<BenefitClaim> rows, Guid companyId, bool own, CancellationToken ct)
    {
        // One's own claims, and whoever decides claims of the company: they open the files. Everybody else by the rule of the files (S1.84a, R-2280).
        var decides = own || await caller.CoversCompanyAsync(CompensationPermissions.ClaimsDecide, companyId, ct).ConfigureAwait(false);
        var files = decides ? null : await fields.PlanAsync(Documents.RecordFileRules.BenefitClaims, BenefitEnrollmentAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var enrolIds = rows.Select(r => r.EnrollmentId).Distinct().ToList();
        var enrolments = await db.Set<BenefitEnrollment>().AsNoTracking().Where(e => enrolIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct).ConfigureAwait(false);
        var access = await ClaimAccessAsync(fields, enrolments.Values, Source, ct).ConfigureAwait(false);
        var planIds = enrolments.Values.Select(e => e.PlanId).Distinct().ToList();
        var plans = await db.Set<BenefitPlan>().AsNoTracking().Where(p => planIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct).ConfigureAwait(false);
        var empIds = enrolments.Values.Select(e => e.EmploymentId).Distinct().ToList();
        var people = await (from e in db.Set<Employment>().AsNoTracking()
                            join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                            where empIds.Contains(e.Id)
                            select new { e.Id, e.EmployeeNo, Person = p }).ToDictionaryAsync(x => x.Id, ct).ConfigureAwait(false);
        var relations = await ReadableRelationsAsync(rows.Where(r => r.PatientRelationId is not null).Select(r => r.PatientRelationId!.Value).Distinct().ToList(), ct).ConfigureAwait(false);
        // What is left of the yearly limit helps whoever decides a claim that waits (G8).
        var limits = await LimitsAsync(decides ? [.. rows.Where(r => r.Status == BenefitRules.Submitted && enrolments.ContainsKey(r.EnrollmentId)).Select(r => (r.Id, enrolments[r.EnrollmentId], r.ClaimDate))] : [], ct).ConfigureAwait(false);
        var list = new List<Dictionary<string, object?>>();
        var shown = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in rows)
        {
            enrolments.TryGetValue(c.EnrollmentId, out var e);
            var who = e is null ? null : people.GetValueOrDefault(e.EmploymentId);
            var p = e is null ? null : plans.GetValueOrDefault(e.PlanId);
            var row = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = c.Id, ["claimNo"] = BenefitRules.ClaimNo(c.Id), ["enrollmentId"] = c.EnrollmentId, ["employmentId"] = e?.EmploymentId, ["employeeNo"] = who?.EmployeeNo, ["name"] = who is null ? null : PersonService.DisplayName(who.Person),
                ["planCode"] = p?.Code, ["planName"] = p is null ? null : PolicyAttributeReader.Names(p.NameI18n), ["currencyCode"] = p?.CurrencyCode, ["claimDate"] = c.ClaimDate, ["patientRelationId"] = c.PatientRelationId,
                ["patient"] = c.PatientRelationId is { } pid && relations.TryGetValue(pid, out var rel) ? rel.Name : null, ["status"] = c.Status, ["decidedAt"] = c.DecidedAt,
                ["paidVia"] = c.PaidVia, ["paymentStatus"] = c.PaymentStatus, ["paymentReference"] = c.PaymentReference, ["paidAt"] = c.PaidAt, ["rowVersion"] = c.RowVersion,
            };
            if (files is null || (e is not null && files.OfCovered(e).Of("file_ids") >= FieldAccessLevel.ReadOnly)) // that a medical paper exists is itself told only to who may open it (review S1.84 M2)
            {
                row["fileIds"] = c.FileIds;
                row["decisionReason"] = c.DecisionReason; // as the papers it is about (R-3315)
                row["movedReason"] = c.PaymentMovedReason;
                if (c.DecisionReason is not null) { shown.Add("decision_reason"); }
                if (c.PaymentMovedReason is not null) { shown.Add("payment_moved_reason"); }
            }

            if (limits.GetValueOrDefault(c.Id) is { } limit) { row["limit"] = LimitBody(limit); }
            if (access[c.EnrollmentId].Shows("amount_claimed")) { row["amountClaimed"] = c.AmountClaimed; shown.Add("amount_claimed"); }
            if (access[c.EnrollmentId].Shows("amount_approved")) { row["amountApproved"] = c.AmountApproved; shown.Add("amount_approved"); }
            list.Add(row);
        }

        if (shown.Count > 0)
        {
            await accessLog.RecordAsync("hrm.benefit_claims", companyId, [.. shown.Order(StringComparer.Ordinal)], "view", list.Count, ct).ConfigureAwait(false);
        }

        return list;
    }

    /// <summary>Whether an employment is the caller's own: theirs by its user, or another employment of the same person.</summary>
    private async Task<bool> IsSelfAsync(Guid employmentId, CancellationToken ct) =>
        await (from e in db.Set<Employment>().AsNoTracking()
               join mine in db.Set<Employment>().AsNoTracking() on e.PersonId equals mine.PersonId
               where e.Id == employmentId && mine.UserRef == actor.UserId
               select e.Id).AnyAsync(ct).ConfigureAwait(false);

    private Task<bool> IsOwnerAsync(BenefitEnrollment enrolment, CancellationToken ct) => IsSelfAsync(enrolment.EmploymentId, ct);

    private async Task<bool> IsPartyAsync(BenefitClaim claim, BenefitEnrollment enrolment, CancellationToken ct) =>
        claim.CreatedBy == actor.UserId || await IsOwnerAsync(enrolment, ct).ConfigureAwait(false);
}
