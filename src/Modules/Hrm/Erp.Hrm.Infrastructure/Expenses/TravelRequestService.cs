using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Expenses;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Expenses;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Numbering;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Expenses;

/// <summary>
/// Travel requests (slice S1.75d, FR-HRM-EXP-04, FR-XM-29, FR-XM-32, GHR-06, R-2052). A request is made for the caller's own employment or, inside the data scope of the grant, for another
/// person's. The route approves it (line manager, then finance when an advance is asked for); an approver may allow less of the advance. Finance records the payout and any return, never
/// for themselves; the trip's claims use the open advance when they are approved (<see cref="ExpenseSettlement"/>). A trip ends only with no advance open and no claim of it waiting.
/// Amounts are salary-class data: the traveller, the approvers of a waiting request and holders of salary-class access see them. The itinerary (where a named person is and when) is
/// for the traveller, the maker, the approvers of a waiting request and holders of <c>hrm.travel_request_legs.read</c> only (R-2060, R-2131).
/// </summary>
internal sealed class TravelRequestService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    EmploymentApplier applier,
    INumberAllocator numbers,
    IWorkflowService workflow,
    IWorkflowQueries approvals,
    ISensitiveAccessLog accessLog,
    Kernel.Contracts.Access.IHeldChanges held) : ITravelRequestService
{
    private static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice"];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> CreateAsync(TravelRequestInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(TravelPermissions.Create, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var employment = await EmploymentAsync(input.EmploymentId, cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            return input.EmploymentId is null ? PeopleResult.Fields(new Dictionary<string, string[]> { ["employmentId"] = [TravelRules.Required] }) : PeopleResult.NotFound;
        }

        if (!CurrentStatuses.Contains(employment.Status))
        {
            return PeopleResult.Conflict(ExpenseClaimService.EmploymentClosed);
        }

        if (TravelRules.Check(input) is { Count: > 0 } errors)
        {
            return PeopleResult.Fields(errors);
        }

        return await InTransactionAsync(async () =>
        {
            var now = clock.UtcNow;
            var today = await applier.TodayAsync(employment.CompanyId, now, cancellationToken).ConfigureAwait(false);
            if (await ExpenseCurrency.OfAsync(db, employment, today, cancellationToken).ConfigureAwait(false) is not { } currency)
            {
                return PeopleResult.Conflict(ExpenseClaimService.NoCurrency);
            }

            var request = new TravelRequest
            {
                Id = Guid.CreateVersion7(now), CompanyId = employment.CompanyId, EmploymentId = employment.Id, CurrencyCode = currency, Status = "draft", Purpose = input.Purpose!.Trim(),
                RequestNo = await numbers.AssignAsync(new NumberRequest(TravelEvents.NumberType, employment.CompanyId, null, today), Transaction, cancellationToken).ConfigureAwait(false),
                CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
            };
            Terms(request, input);
            db.Add(request);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            AddLegs(request, input.Legs!, now);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return input.Submit
                ? await SendAsync(request, employment, cancellationToken).ConfigureAwait(false)
                : new PeopleResult(PeopleOutcome.Created, Body: await ViewAsync(request, cancellationToken).ConfigureAwait(false));
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> UpdateAsync(Guid id, TravelRequestInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        return await WorkAsync(id, TravelPermissions.Create, "create", async request =>
        {
            if (request.Status != "draft")
            {
                return PeopleResult.Conflict(TravelRules.NotDraft);
            }

            if (input.RowVersion is { } v && v != request.RowVersion)
            {
                return PeopleResult.Conflict(PersonService.Concurrency);
            }

            if (TravelRules.Check(input) is { Count: > 0 } errors)
            {
                return PeopleResult.Fields(errors);
            }

            var now = clock.UtcNow;
            Terms(request, input);
            request.Purpose = input.Purpose!.Trim();
            EmploymentApplier.Bump(request, now, actor.UserId);
            db.RemoveRange(await db.Set<TravelRequestLeg>().Where(l => l.RequestId == id).ToListAsync(cancellationToken).ConfigureAwait(false));
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false); // the old legs first: their numbers are used again
            AddLegs(request, input.Legs!, now);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return input.Submit
                ? await SendAsync(request, await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == request.EmploymentId, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false)
                : new PeopleResult(PeopleOutcome.Done, Body: await ViewAsync(request, cancellationToken).ConfigureAwait(false));
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task<PeopleResult> SubmitAsync(Guid id, CancellationToken cancellationToken) =>
        WorkAsync(id, TravelPermissions.Create, "create", async request => request.Status != "draft"
            ? PeopleResult.Conflict(TravelRules.NotDraft)
            : await SendAsync(request, await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == request.EmploymentId, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false), cancellationToken);

    public Task<PeopleResult> CancelAsync(Guid id, CancellationToken cancellationToken) =>
        WorkAsync(id, TravelPermissions.Create, "create", async request =>
        {
            if (request.Status == "submitted" || (request.Status == "draft" && request.WorkflowInstanceId is not null))
            {
                return PeopleResult.Conflict(TravelRules.UseWithdraw);
            }

            if (request.Status is not ("draft" or "approved"))
            {
                return PeopleResult.Conflict(TravelRules.NotDraft);
            }

            return await EndAsync(request, "cancelled", cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    public async Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var request = await db.Set<TravelRequest>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
        if (request is null)
        {
            return PeopleResult.NotFound;
        }

        var seat = await SeatAsync(request, cancellationToken).ConfigureAwait(false);
        return !seat.Theirs && !seat.Approver && !seat.Reader ? PeopleResult.NotFound : new PeopleResult(PeopleOutcome.Done, Body: await ViewAsync(request, cancellationToken, seat).ConfigureAwait(false));
    }

    public async Task<PeopleResult> DecideAdvanceAsync(Guid id, TravelAdvanceDecision input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(TravelPermissions.Decide, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<TravelRequest>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
        if (peek is null)
        {
            return PeopleResult.NotFound;
        }

        var seat = await SeatAsync(peek, cancellationToken).ConfigureAwait(false);
        if (seat.Party)
        {
            return PeopleResult.Forbidden(TravelRules.OwnRequest); // FR-XM-32
        }

        if (!seat.Approver)
        {
            return PeopleResult.NotFound;
        }

        if (peek.Status == "submitted" && !await approvals.AwaitsCallerAsync(TravelEvents.DocumentType, id, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(TravelRules.NotYourStep); // R-3349, as for the amounts of a claim
        }

        return await InTransactionAsync(async () =>
        {
            var request = await HoldAsync(id, cancellationToken).ConfigureAwait(false);
            if (request.Status != "submitted")
            {
                return PeopleResult.Conflict(TravelRules.NotWaiting);
            }

            if (request.AdvanceRequested is not { } asked)
            {
                return PeopleResult.Conflict(TravelRules.NoAdvance);
            }

            if (!TravelRules.IsMoney(input.Amount) || input.Amount > asked)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["amount"] = [input.Amount is null ? TravelRules.Required : input.Amount > asked ? TravelRules.AdvanceAboveAsked : TravelRules.AmountInvalid] });
            }

            request.AdvanceApproved = input.Amount;
            request.AdvanceDecidedBy = actor.UserId;
            EmploymentApplier.Bump(request, clock.UtcNow, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: await ViewAsync(request, cancellationToken, seat).ConfigureAwait(false));
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> RecordAsync(Guid id, TravelAdvanceInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        return await WorkAsync(id, TravelPermissions.Settle, "settle", async request =>
        {
            if (await IsPartyAsync(request, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden(TravelRules.OwnRequest);
            }

            if (input.Kind == "paid" && await ApprovedByCallerAsync(request, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden(TravelRules.ApproverPays); // R-3349: who allows the money is not who says it was paid
            }

            var now = clock.UtcNow;
            var today = await applier.TodayAsync(request.CompanyId, now, cancellationToken).ConfigureAwait(false);
            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
            if (input.Kind is not ("paid" or "returned"))
            {
                errors["kind"] = [input.Kind is null ? TravelRules.Required : TravelRules.KindInvalid];
            }

            if (!TravelRules.IsMoney(input.Amount) || input.Amount == 0m)
            {
                errors["amount"] = [input.Amount is null ? TravelRules.Required : TravelRules.AmountInvalid];
            }

            if (input.Date is null || input.Date > today)
            {
                errors["date"] = [input.Date is null ? TravelRules.Required : TravelRules.DateInFuture];
            }
            else if (request.ApprovedAt is { } approved && input.Date < await applier.TodayAsync(request.CompanyId, approved, cancellationToken).ConfigureAwait(false))
            {
                errors["date"] = [TravelRules.DateBeforeApproval]; // the date goes to the journal (review S1.75d L5)
            }

            var reference = input.Reference?.Trim();
            if (string.IsNullOrEmpty(reference) || reference.Length > TravelRules.PlaceLength)
            {
                errors["reference"] = [string.IsNullOrEmpty(reference) ? TravelRules.Required : TravelRules.TextTooLong];
            }

            if (errors.Count > 0)
            {
                return PeopleResult.Fields(errors);
            }

            if (request.Status != "approved")
            {
                return PeopleResult.Conflict(TravelRules.NotApproved);
            }

            // The database rule decides the balance as well; the checks here give the person the reason.
            var entries = await db.Set<TravelAdvanceEntry>().AsNoTracking().Where(e => e.RequestId == id).ToListAsync(cancellationToken).ConfigureAwait(false);
            var paid = entries.Where(e => e.Kind == "paid").Sum(e => e.Amount);
            var open = paid - entries.Where(e => e.Kind != "paid").Sum(e => e.Amount);
            // Once a final settlement gave the advance up, nothing more is paid out on it: the decision on the settlement item is never replaced (re-review of S1.75d, N3).
            if (input.Kind == "paid" ? paid + input.Amount > (request.AdvanceApproved ?? 0m) || entries.Exists(e => e.Kind == "written_off") : input.Amount > open)
            {
                return PeopleResult.Conflict(TravelRules.AdvanceBalance);
            }

            ExpenseSettlement.AddEntry(db, request, input.Kind!, input.Amount!.Value, input.Date!.Value, reference, null, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: await ViewAsync(request, cancellationToken).ConfigureAwait(false));
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task<PeopleResult> CloseAsync(Guid id, CancellationToken cancellationToken) =>
        WorkAsync(id, TravelPermissions.Settle, "settle", async request =>
        {
            if (await IsPartyAsync(request, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden(TravelRules.OwnRequest);
            }

            return request.Status != "approved" ? PeopleResult.Conflict(TravelRules.NotApproved) : await EndAsync(request, "closed", cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>Ends a trip: refused while an advance is open or a claim of the trip is a draft or waits (its approval would look for the advance).</summary>
    private async Task<PeopleResult> EndAsync(TravelRequest request, string status, CancellationToken ct)
    {
        if (await ExpenseSettlement.OpenAdvanceAsync(db, request.Id, ct).ConfigureAwait(false) != 0m)
        {
            return PeopleResult.Conflict(TravelRules.AdvanceOpen);
        }

        if (await db.Set<ExpenseClaim>().AsNoTracking().AnyAsync(c => c.TravelRequestId == request.Id && (c.Status == "draft" || c.Status == "submitted"), ct).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(TravelRules.ClaimsWaiting);
        }

        var now = clock.UtcNow;
        request.Status = status;
        request.ClosedAt = status == "closed" ? now : null;
        EmploymentApplier.Bump(request, now, actor.UserId);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: await ViewAsync(request, ct).ConfigureAwait(false));
    }

    private static void Terms(TravelRequest request, TravelRequestInput input)
    {
        request.StartDate = input.StartDate!.Value;
        request.EndDate = input.EndDate!.Value;
        request.EstimatedCost = input.EstimatedCost!.Value;
        request.AdvanceRequested = input.AdvanceRequested;
        request.AdvanceApproved = null;
        request.AdvanceDecidedBy = null;
    }

    private void AddLegs(TravelRequest request, IReadOnlyList<TravelLegInput> legs, DateTimeOffset now)
    {
        for (var i = 0; i < legs.Count; i++)
        {
            db.Add(new TravelRequestLeg
            {
                Id = Guid.CreateVersion7(now), CompanyId = request.CompanyId, RequestId = request.Id, Seq = i + 1, FromPlace = legs[i].FromPlace!.Trim(), ToPlace = legs[i].ToPlace!.Trim(),
                TravelOn = legs[i].TravelOn!.Value, Mode = legs[i].Mode!, Notes = string.IsNullOrWhiteSpace(legs[i].Notes) ? null : legs[i].Notes!.Trim(),
                CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
            });
        }
    }

    private async Task<PeopleResult> SendAsync(TravelRequest request, Employment employment, CancellationToken ct)
    {
        var now = clock.UtcNow;
        request.Status = "submitted";
        request.SubmittedAt = now;
        EmploymentApplier.Bump(request, now, actor.UserId);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["company"] = JsonSerializer.SerializeToElement(request.CompanyId.ToString()),
            ["employment"] = JsonSerializer.SerializeToElement(employment.Id.ToString()), // the manager step follows the traveller's employment (R-305)
            ["employee_no"] = JsonSerializer.SerializeToElement(employment.EmployeeNo),
            ["request_no"] = JsonSerializer.SerializeToElement(request.RequestNo),
            ["start_date"] = JsonSerializer.SerializeToElement(request.StartDate),
            ["end_date"] = JsonSerializer.SerializeToElement(request.EndDate),
            ["advance"] = JsonSerializer.SerializeToElement(request.AdvanceRequested is not null),
        };
        if (employment.UserRef is { } traveller)
        {
            values["employee"] = JsonSerializer.SerializeToElement(traveller.ToString());
        }

        var started = request.WorkflowInstanceId is null
            ? await workflow.StartAsync(new WorkflowStartRequest(TravelEvents.DocumentType, request.Id, request.CompanyId, await OwnEmployment.UsersAsync(db, employment, ct).ConfigureAwait(false), values), Transaction, ct).ConfigureAwait(false)
            : await workflow.ResubmitAsync(TravelEvents.DocumentType, request.Id, values, Transaction, ct).ConfigureAwait(false);
        request.WorkflowInstanceId = started.InstanceId;
        request.RowVersion++;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Pending, Body: new { id = request.Id, requestNo = request.RequestNo, status = request.Status, instanceId = started.InstanceId, rowVersion = request.RowVersion });
    }

    private System.Data.Common.DbTransaction Transaction => db.Database.CurrentTransaction!.GetDbTransaction();

    /// <summary>The caller's own current employment, or the one named; null when there is none or the grant's data scope does not cover it.</summary>
    private async Task<Employment?> EmploymentAsync(Guid? id, CancellationToken ct)
    {
        var query = db.Set<Employment>().AsNoTracking();
        var found = id is { } named
            ? await query.Where(e => e.Id == named).ToListAsync(ct).ConfigureAwait(false)
            : await query.Where(e => e.UserRef == actor.UserId && CurrentStatuses.Contains(e.Status)).Take(2).ToListAsync(ct).ConfigureAwait(false);
        return found.Count == 1 && await scope.AllowsAsync(new TravelRequest { CompanyId = found[0].CompanyId, EmploymentId = found[0].Id }, TravelRequestAccess.Scope, "create", Source, ct).ConfigureAwait(false) ? found[0] : null;
    }

    /// <summary><c>Party</c>: the person or who made it, who never decide it. <c>Theirs</c>: the person, or who made it for them while it waits and they could still make one, as for a claim (R-3354).</summary>
    private sealed record Seat(bool Party, bool Approver, bool Reader, bool AmountsOpen, bool LegsOpen, bool Theirs);

    private async Task<bool> IsPartyAsync(TravelRequest request, CancellationToken ct) =>
        request.CreatedBy == actor.UserId || (await OwnEmployment.IdsAsync(db, actor.UserId, ct).ConfigureAwait(false)).Contains(request.EmploymentId);

    private async Task<bool> ApprovedByCallerAsync(TravelRequest request, CancellationToken ct) =>
        request.AdvanceDecidedBy == actor.UserId || (await approvals.ApproversOfAsync(TravelEvents.DocumentType, request.Id, ct).ConfigureAwait(false)).Contains(actor.UserId);

    private async Task<Seat> SeatAsync(TravelRequest request, CancellationToken ct)
    {
        var party = await IsPartyAsync(request, ct).ConfigureAwait(false);
        var theirs = party && (await RequestFiles.IsPersonAsync(db, actor.UserId, request.EmploymentId, ct).ConfigureAwait(false)
            || RequestFiles.IsMaker(actor.UserId, request.CreatedBy, request.Status is "draft" or "submitted",
                await permissions.HasPermissionAsync(TravelPermissions.Create, ct).ConfigureAwait(false)
                    && await scope.AllowsAsync(request, TravelRequestAccess.Scope, "create", Source, ct).ConfigureAwait(false)));
        var reader = await permissions.HasPermissionAsync(TravelPermissions.Read, ct).ConfigureAwait(false)
            && await scope.AllowsAsync(request, TravelRequestAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var approver = !party && request.Status == "submitted"
            && ((await approvals.OpenApprovalsOfAsync(actor.UserId, null, ct).ConfigureAwait(false)).TasksToDecide.Any(t => t.DocumentId == request.Id && t.DocumentType == TravelEvents.DocumentType)
                || (reader && await scope.AllowsActionAsync(request, TravelRequestAccess.Scope, TravelPermissions.Decide, Source, ct).ConfigureAwait(false)));
        var open = theirs || approver;
        if (!open && reader)
        {
            var plan = await fields.PlanAsync(TravelRequestAccess.Fields, TravelRequestAccess.Scope, "read", Source, ct).ConfigureAwait(false);
            open = (await plan.ResolveAsync([request], Source, ct).ConfigureAwait(false))[0].Of("estimated_cost") >= FieldAccessLevel.ReadOnly;
        }

        var legs = theirs || approver || (reader && await permissions.HasPermissionAsync("hrm.travel_request_legs.read", ct).ConfigureAwait(false)
            && await scope.AllowsAsync(new TravelRequestLeg { CompanyId = request.CompanyId, RequestId = request.Id, FromPlace = string.Empty, ToPlace = string.Empty, Mode = string.Empty }, TravelRequestLegAccess.Scope, "read", Source, ct).ConfigureAwait(false));
        return new Seat(party, approver, reader, open, legs, theirs);
    }

    private async Task<object> ViewAsync(TravelRequest request, CancellationToken ct, Seat? known = null)
    {
        var seat = known ?? await SeatAsync(request, ct).ConfigureAwait(false);
        var legs = !seat.LegsOpen ? [] : await db.Set<TravelRequestLeg>().AsNoTracking().Where(l => l.RequestId == request.Id).OrderBy(l => l.Seq).ToListAsync(ct).ConfigureAwait(false);
        var entries = await db.Set<TravelAdvanceEntry>().AsNoTracking().Where(e => e.RequestId == request.Id).OrderBy(e => e.EntryDate).ThenBy(e => e.Id).ToListAsync(ct).ConfigureAwait(false);
        var claims = await db.Set<ExpenseClaim>().AsNoTracking().Where(c => c.TravelRequestId == request.Id && c.Status != "cancelled").OrderBy(c => c.ClaimNo)
            .Select(c => new { c.Id, c.ClaimNo, c.Status, c.ApprovedTotal, c.AdvanceAppliedTotal }).ToListAsync(ct).ConfigureAwait(false);
        var employeeNo = await db.Set<Employment>().AsNoTracking().Where(e => e.Id == request.EmploymentId).Select(e => e.EmployeeNo).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var show = seat.AmountsOpen;
        var settle = !seat.Party && request.Status == "approved" && await permissions.HasPermissionAsync(TravelPermissions.Settle, ct).ConfigureAwait(false)
            && await scope.AllowsAsync(request, TravelRequestAccess.Scope, "settle", Source, ct).ConfigureAwait(false);
        if (show)
        {
            await accessLog.RecordAsync("hrm.travel_requests", request.Id, ["estimated_cost", "advance_requested", "advance_approved"], "view", 1, ct).ConfigureAwait(false);
        }

        return new
        {
            id = request.Id, requestNo = request.RequestNo, status = request.Status, employmentId = request.EmploymentId, employeeNo, purpose = request.Purpose, startDate = request.StartDate,
            endDate = request.EndDate, currencyCode = request.CurrencyCode.Trim(), hasAdvance = request.AdvanceRequested is not null, amountsHidden = !show,
            estimatedCost = show ? request.EstimatedCost : (decimal?)null,
            advanceRequested = show ? request.AdvanceRequested : null,
            advanceApproved = show ? request.AdvanceApproved : null,
            advanceOpen = show ? entries.Sum(e => e.Kind == "paid" ? e.Amount : -e.Amount) : (decimal?)null,
            submittedAt = request.SubmittedAt, instanceId = request.WorkflowInstanceId, returned = request.Status == "draft" && request.WorkflowInstanceId is not null,
            canEdit = request.Status == "draft" && seat.Theirs, canSettle = settle,
            canDecide = seat.Approver && request.AdvanceRequested is not null && await approvals.AwaitsCallerAsync(TravelEvents.DocumentType, request.Id, ct).ConfigureAwait(false),
            canPayOut = settle && !await ApprovedByCallerAsync(request, ct).ConfigureAwait(false), rowVersion = request.RowVersion,
            legsHidden = !seat.LegsOpen, legs = legs.Select(l => new { l.Seq, l.FromPlace, l.ToPlace, l.TravelOn, l.Mode, l.Notes }),
            entries = entries.Select(e => new { e.Kind, amount = show ? e.Amount : (decimal?)null, e.EntryDate, e.Reference, e.ClaimId }),
            // G29 (R-3936): the write-off of the rest that waits for a second person.
            writeOffWaiting = settle && (await held.PendingAsync(TravelEvents.WriteOffKind, request.Id, ct).ConfigureAwait(false)).Count > 0,
            claims = claims.Select(c => new { c.Id, c.ClaimNo, c.Status, approvedTotal = show ? c.ApprovedTotal : null, advanceApplied = show ? c.AdvanceAppliedTotal : (decimal?)null }),
        };
    }

    private async Task<TravelRequest> HoldAsync(Guid id, CancellationToken ct) =>
        (await db.Set<TravelRequest>().FromSqlInterpolated($"select * from hrm.travel_requests where id = {id} for update").ToListAsync(ct).ConfigureAwait(false)).Single();

    /// <summary>One change of a request the grant's data scope covers, with its row held.</summary>
    private async Task<PeopleResult> WorkAsync(Guid id, string permission, string action, Func<TravelRequest, Task<PeopleResult>> work, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<TravelRequest>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct).ConfigureAwait(false);
        return peek is null || !await scope.AllowsAsync(peek, TravelRequestAccess.Scope, action, Source, ct).ConfigureAwait(false)
            ? PeopleResult.NotFound
            : await InTransactionAsync(async () => await work(await HoldAsync(id, ct).ConfigureAwait(false)).ConfigureAwait(false), ct).ConfigureAwait(false);
    }

    private async Task<PeopleResult> InTransactionAsync(Func<Task<PeopleResult>> work, CancellationToken ct)
    {
        try
        {
            var result = PeopleResult.NotFound;
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                result = await work().ConfigureAwait(false);
                if (result.Outcome is PeopleOutcome.Created or PeopleOutcome.Done or PeopleOutcome.Pending)
                {
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
            return result;
        }
        catch (WorkflowException ex)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(ex.ErrorKey, ex.Details.Count == 0 ? null : new Dictionary<string, object?> { ["details"] = ex.Details });
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return pg.ConstraintName switch
            {
                "ck_travel_advance_balance" => PeopleResult.Conflict(TravelRules.AdvanceBalance),
                "ck_travel_requests_rules" => PeopleResult.Conflict(TravelRules.AdvanceOpen),
                _ => PersonService.Refusal(pg),
            };
        }
    }
}

/// <summary>
/// The end of the approval of a travel request (document type <c>hrm.travel_request</c>, slice S1.75d, FR-HRM-EXP-04, FR-XM-32: the kernel never lets the traveller or the maker decide).
/// Approved: the advance is what the approvers allowed, else what was asked for. Returned: back to draft. Nothing is paid here.
/// </summary>
internal sealed class TravelRequestHandler(IServiceProvider services, IClock clock, ICurrentActor actor) : IWorkflowOutcomeHandler
{
    public string DocumentType => TravelEvents.DocumentType;

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        await using var db = await ExpenseOnTransaction.OpenAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var request = await db.Set<TravelRequest>().FirstOrDefaultAsync(r => r.Id == outcome.DocumentId && r.CompanyId == outcome.CompanyId, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkflowException("errors.data.not_found");
        if (!ReturnedRequests.GoesOn(outcome, request.Status == "submitted", request.Status == "draft" && request.WorkflowInstanceId == outcome.InstanceId, TravelRules.NotWaiting))
        {
            return;
        }

        switch (outcome.Outcome)
        {
            case WorkflowOutcomes.Approved:
                request.Status = "approved";
                request.AdvanceApproved ??= request.AdvanceRequested;
                request.ApprovedAt = clock.UtcNow;
                break;
            case WorkflowOutcomes.Returned:
                request.Status = "draft";
                request.AdvanceApproved = null;
                request.AdvanceDecidedBy = null;
                break;
            case WorkflowOutcomes.Rejected:
                request.Status = "rejected";
                break;
            default:
                request.Status = "cancelled";
                break;
        }

        EmploymentApplier.Bump(request, clock.UtcNow, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>The trips of an employment with money still open (FR-XM-29): paid out, neither used by a claim nor returned.</summary>
internal sealed class OpenTravelAdvancesReader(HrmDbContext db) : IOpenTravelAdvances
{
    public async Task<IReadOnlyList<OpenTravelAdvance>> OpenForAsync(Guid employmentId, CancellationToken cancellationToken) =>
        await db.Set<TravelRequest>().AsNoTracking()
            .Where(r => r.EmploymentId == employmentId && db.Set<TravelAdvanceEntry>().Where(e => e.RequestId == r.Id).Sum(e => e.Kind == "paid" ? e.Amount : -e.Amount) != 0m)
            .OrderBy(r => r.RequestNo).Select(r => new OpenTravelAdvance(r.Id, r.RequestNo)).ToListAsync(cancellationToken).ConfigureAwait(false);
}

/// <summary>The currency a person's claims and trips are in: that of the pay group they are in on the day (reimbursement is paid in it), else the company's base currency.</summary>
internal static class ExpenseCurrency
{
    public static async Task<string?> OfAsync(HrmDbContext db, Employment employment, DateOnly today, CancellationToken ct)
    {
        var code = await (from a in db.Set<EmploymentAssignment>().AsNoTracking()
                          join g in db.Set<PayGroup>().AsNoTracking() on a.PayGroupId equals g.Id
                          where a.EmploymentId == employment.Id && a.ValidFrom <= today && (a.ValidTo == null || a.ValidTo > today)
                          select g.CurrencyCode).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(code))
        {
            var company = employment.CompanyId;
            code = (await db.Database.SqlQuery<string>($"select base_currency_code::text as \"Value\" from org.companies where id = {company}").ToListAsync(ct).ConfigureAwait(false)).FirstOrDefault();
        }

        return string.IsNullOrWhiteSpace(code) ? null : code.Trim();
    }
}
