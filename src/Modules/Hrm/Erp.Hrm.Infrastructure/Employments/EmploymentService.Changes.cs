using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Employments;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Employments;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Access;
using Erp.Hrm.Infrastructure.Payroll;
using Erp.Hrm.Infrastructure.Positions;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Employments;

/// <summary>
/// Changes as events (slice S1.20 Build items 6 and 8, FR-HRM-EMP-03, BR-02, GHR-04, FR-XM-05, FR-XM-32; rulings Q2, Q6, Q11, Q12
/// and CR-096): one service for promotion, demotion, transfer within the company, grade change, acting, secondment,
/// confirmation and data correction.
/// </summary>
internal sealed partial class EmploymentService
{
    public const string ConfirmationOnly = "errors.hrm.employment_event.confirmation_only";
    public const string CorrectionNeedsTargetForJob = "errors.hrm.employment_event.job_details_need_target";
    public const string ConfirmationBeforeJoiningAfter = "errors.hrm.employment.confirmation_before_new_joining";
    public const string ServiceStartAfterJoining = "errors.hrm.employment.service_start_after_joining";
    public const string AfterEnd = "errors.hrm.employment.after_end";
    public const string TransferStartCorrection = "errors.hrm.employment_event.transfer_start";

    public Task<PeopleResult> CheckChangeAsync(Guid employmentId, EmploymentChangeRequest request, CancellationToken cancellationToken) =>
        ChangeAsync(employmentId, request, save: false, cancellationToken);

    public Task<PeopleResult> RecordChangeAsync(Guid employmentId, EmploymentChangeRequest request, CancellationToken cancellationToken) =>
        ChangeAsync(employmentId, request, save: true, cancellationToken);

    private async Task<PeopleResult> ChangeAsync(Guid employmentId, EmploymentChangeRequest request, bool save, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await HasAsync(EmploymentPermissions.EventsCreate, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (!save)
        {
            return await PrepareAndSaveAsync(employmentId, request, save: false, ct).ConfigureAwait(false);
        }

        if (request.RowVersion is null)
        {
            return PeopleResult.Invalid(RowVersionRequired);
        }

        return await InTransactionAsync(async () =>
        {
            // One change of an employment at a time: its row is locked until commit, so two changes never plan from the same rows.
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.employments where id = {employmentId} for update", ct).ConfigureAwait(false);
            return await PrepareAndSaveAsync(employmentId, request, save: true, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    private async Task<PeopleResult> PrepareAndSaveAsync(Guid employmentId, EmploymentChangeRequest r, bool save, CancellationToken ct)
    {
        var employment = await db.Set<Employment>().FirstOrDefaultAsync(e => e.Id == employmentId, ct).ConfigureAwait(false);
        if (employment is null || !await AllowsAsync(employment, EmploymentAccess.Scope, "read", ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (!await AllowsAsync(new EmploymentEvent { CompanyId = employment.CompanyId, EmploymentId = employment.Id, Kind = string.Empty, ReasonCode = string.Empty, Status = "draft" }, EmploymentEventAccess.Scope, "create", ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
        }

        if (!CurrentStatuses.Contains(employment.Status))
        {
            return PeopleResult.Conflict(NotCurrent);
        }

        if (save && employment.RowVersion != r.RowVersion)
        {
            return PeopleResult.Conflict(Concurrency);
        }

        var now = clock.UtcNow;
        var today = await applier.TodayAsync(employment.CompanyId, now, ct).ConfigureAwait(false);
        var errors = new Errors();
        var kind = r.Kind;
        if (kind is null)
        {
            errors.Add("kind", Required);
        }
        else if (!ChangeKinds.Contains(kind, StringComparer.Ordinal))
        {
            errors.Add("kind", EmploymentCatalogue.Default.Kinds.Any(k => k.Code == kind) ? KindNotRecorded : UnknownCode);
        }

        if (kind is not null && errors.Has("kind") is false && !await EmploymentKinds.IsReasonAsync(optionLists, kind, r.ReasonCode, ct).ConfigureAwait(false))
        {
            errors.Add("reasonCode", r.ReasonCode is null ? Required : UnknownCode);
        }

        if (r.EffectiveDate is null)
        {
            errors.Add("effectiveDate", Required);
        }

        var notes = Text(r.Notes, "notes", NotesLength, errors);
        if (errors.Any)
        {
            return PeopleResult.Fields(errors.ToDictionary());
        }

        var date = r.EffectiveDate!.Value;
        var events = await applier.EventsAsync(employment.Id, ct).ConfigureAwait(false);

        // The event a correction replaces: applied, not replaced yet, no other correction of it waiting for approval.
        EmploymentEvent? target = null;
        if (r.CorrectsEventId is { } targetId)
        {
            target = events.FirstOrDefault(e => e.Id == targetId);
            if (kind == "data_correction" && target is not null && EmploymentTimeline.Replaced([.. events.Select(EmploymentApplier.ToTimeline)]).Contains(targetId))
            {
                errors.Add("correctsEventId", AlreadyCorrected);
            }
            else if (kind != "data_correction" || target is null || !EmploymentTimeline.IsApplied(target.Status) || target.Kind == "salary_revision")
            {
                // A salary revision is put right by a new revision (reason "correction"), never by this service: a correction here would
                // carry job details past the approval of promotions and grade changes (review S1.34b H1, FR-XM-32).
                errors.Add("correctsEventId", CorrectionTarget);
            }
            else if (events.Any(e => e.CorrectsEventId == targetId && e.Status is "pending_approval" or "draft"))
            {
                errors.Add("correctsEventId", CorrectionPending);
            }
        }

        // Nothing changes on or after a recorded end (a transfer's separation, S1.20c), and an end is not corrected here: it is
        // withdrawn or reversed by the separation services (S1.25).
        if (events.Any(x => x.Kind == EmploymentApplier.SeparationKind && x.Status is "pending_approval" or "approved" or "effective" && x.EffectiveDate <= date))
        {
            errors.Add("effectiveDate", AfterEnd);
        }

        if (target?.Kind == EmploymentApplier.SeparationKind)
        {
            errors.Add("correctsEventId", CorrectionTarget);
        }

        // The start of a transfer is not corrected alone either (review S1.20c finding 1, FR-XM-30, FR-XM-32): moving it would leave
        // the first company's end where it was, without the transfer permission or its approval. A wrong transfer date is put right
        // by withdrawing and recording the transfer again (S1.25); its service start follows the recorded carry-over choice.
        var transferStart = events.FirstOrDefault(x => x.Kind == "hire" && x.ReasonCode == TransferApplier.TransferInReason);
        if (target is not null && transferStart is not null && RootEvent(target, events)?.Id == transferStart.Id)
        {
            errors.Add("correctsEventId", TransferStartCorrection);
        }

        if (transferStart is not null && r.Employment?.ServiceStartDate is not null)
        {
            errors.Add("employment.serviceStartDate", TransferStartCorrection);
        }

        var delta = r.Assignment is { } input ? AssignmentDelta(input, errors, hire: false, batch: kind is not null && batchApproval.Covering(kind, employment.Id, r.CorrectsEventId) is not null) : [];
        if (kind == "acting" && !delta.ContainsKey(AssignmentKeys.IsActing))
        {
            delta[AssignmentKeys.IsActing] = true;
        }

        var employmentDelta = new JsonObject();
        if (r.Employment is { } fieldsInput)
        {
            if (kind != "data_correction")
            {
                errors.Add("employment", EmploymentFieldsCorrection);
            }
            else
            {
                EmploymentDelta(fieldsInput, employment, employmentDelta, errors, await EmploymentKinds.TypesAsync(optionLists, false, ct).ConfigureAwait(false));
            }
        }

        // What each kind may change (ruling Q2): job details through events, employment fields through a correction.
        var rootKind = target is null ? null : RootKind(target);
        if (AssignmentKinds.Contains(kind, StringComparer.Ordinal) && delta.Count == 0)
        {
            errors.Add("assignment", NoAssignmentChanges);
        }

        if (kind == "confirmation" || rootKind == "confirmation")
        {
            if (delta.Count > 0)
            {
                errors.Add("assignment", ConfirmationOnly);
            }

            if (date < employment.JoiningDate)
            {
                errors.Add("effectiveDate", ConfirmationBeforeJoining); // BR-02
            }

            if (kind == "confirmation" && employment.ConfirmationDate is not null)
            {
                errors.Add("kind", AlreadyConfirmed);
            }
            else if (kind == "confirmation" && await applier.ReviewDecidesAsync(employment.Id, today, ct).ConfigureAwait(false) is { } review)
            {
                errors.Add("kind", review); // G30: a proposal is open, or the policy asks for a review form that the manager and HR sign
            }

            if (rootKind == "confirmation")
            {
                employmentDelta["confirmation_date"] = Iso(date);
            }
        }
        else if (!StartsEmployment(rootKind) && date < employment.JoiningDate)
        {
            errors.Add("effectiveDate", BeforeJoining);
        }

        // Job details change through a kind, or through a correction of the event that set them, so the approval configured for
        // that kind always applies (review S1.20b finding 1, FR-XM-32); a correction without a target corrects employment fields only.
        if (kind == "data_correction" && r.CorrectsEventId is null && delta.Count > 0)
        {
            errors.Add("assignment", CorrectionNeedsTargetForJob);
        }

        // ... and so does a correction of such a correction: its chain set no job details, so it may not start setting them (review
        // of the S1.20b follow-up, finding 1, FR-XM-32).
        if (kind == "data_correction" && rootKind == "data_correction" && delta.Count > 0)
        {
            errors.Add("assignment", CorrectionNeedsTargetForJob);
        }

        if (kind == "data_correction" && target is null && delta.Count == 0 && employmentDelta.Count == 0)
        {
            errors.Add(r.CorrectsEventId is null ? "correctsEventId" : "assignment", r.CorrectsEventId is null ? CorrectionNeedsTarget : NothingChanges);
        }

        if (errors.Any)
        {
            return PeopleResult.Fields(errors.ToDictionary());
        }

        if (await PayGroupProblemAsync(employment.CompanyId, delta, ct).ConfigureAwait(false) is { } payGroupProblem)
        {
            return payGroupProblem;
        }

        // A correction carries the changes of the event it replaces, overridden by its own (FR-XM-05: never edited in place).
        var targetAssignment = target is null ? null : EmploymentApplier.Section(target.Changes, "assignment");
        var assignment = targetAssignment is null ? delta : EmploymentTimeline.Corrected(targetAssignment, delta);
        var changes = new JsonObject();
        if (assignment.Count > 0)
        {
            changes["assignment"] = assignment;
        }

        if (employmentDelta.Count > 0)
        {
            changes["employment"] = employmentDelta;
        }

        if (rootKind is not null)
        {
            changes["corrects_kind"] = rootKind;
        }

        var e = Stamp(new EmploymentEvent
        {
            CompanyId = employment.CompanyId,
            EmploymentId = employment.Id,
            Kind = kind!,
            ReasonCode = r.ReasonCode!,
            EffectiveDate = date,
            Notes = notes,
            CorrectsEventId = target?.Id,
            Status = "approved", // as it would count once applied; the planned rows are checked with it
            Changes = JsonSerializer.SerializeToDocument(changes),
        });

        // The rows the events call for with this one applied, checked before anything is saved.
        var planned = EmploymentTimeline.Plan([.. events.Select(EmploymentApplier.ToTimeline), EmploymentApplier.ToTimeline(e)], out var problem);
        if (problem is not null)
        {
            return Field("effectiveDate", BeforeJoining);
        }

        if (StartsEmployment(rootKind) && planned.Count > 0 && planned[0].ValidFrom > today && employment.Status != "pre_joining")
        {
            return Field("effectiveDate", JoiningAfterToday);
        }

        // A corrected rehire still joins after the former employment ended (BR-01; review S1.20c finding 7).
        if (rootKind == "rehire" && planned.Count > 0 && employment.PreviousEmploymentId is { } former
            && await db.Set<Employment>().AsNoTracking().Where(x => x.Id == former).Select(x => x.SeparationDate).FirstOrDefaultAsync(ct).ConfigureAwait(false) is { } ended
            && planned[0].ValidFrom <= ended)
        {
            return Field("effectiveDate", RehireBeforeSeparation);
        }

        if (await PlannedProblemAsync(employment, planned, assignment, ct).ConfigureAwait(false) is { } invalid)
        {
            return invalid;
        }

        // The vacancy rule (S1.22a, BR-04): a new placement beyond a budget needs an approved strength exception, named on the event.
        if (await StrengthGuard.EnforceAsync(db, settings, employment.CompanyId, employment.Id, planned, target is not null && target.EffectiveDate < date ? target.EffectiveDate : date, changes, ct).ConfigureAwait(false) is { } overBudget)
        {
            return overBudget;
        }

        // Data scope and field security of every job-details row the change touches (review S1.20b finding 3): a change carries
        // forward until a later event sets the same field, so it can rewrite later rows too. Each stored row it removes, shortens or
        // changes must be in the caller's records, with the changed fields editable; each row it puts in force must be too.
        var earliest = EmploymentApplier.EarliestAffected(date, target?.Id, events); // along the whole chain (follow-up B)
        var stored = await db.Set<EmploymentAssignment>().AsNoTracking().Where(a => a.EmploymentId == employment.Id).ToListAsync(ct).ConfigureAwait(false);
        if (await OpenRunProblemAsync(stored, planned, ct).ConfigureAwait(false) is { } openRun)
        {
            return openRun;
        }

        // Not on days another pay group's run already covers: the new group's run of those days could not be calculated for anybody (R-2632).
        if (await PaidMonths.FirstPossibleAsync(db, employment.Id, stored, planned, ct).ConfigureAwait(false) is { } possibleFrom)
        {
            return Field("assignment.payGroupId", PayGroupMoveRules.PaidElsewhere) with { Extensions = new Dictionary<string, object?> { [PayGroupMoveRules.PossibleFrom] = possibleFrom } };
        }

        // A cost split that only follows the unit is nobody's change of the split: whoever may move the person need not hold the right to edit it. Whether it follows is part of the split: naming one, also the
        // one in force, or taking one away is a change of it (R-2207). A split the caller names themselves asks for the right first, whatever its value: another answer for the
        // right guess, also one about another row the change touches, would tell it (R-2460, R-2466).
        if (delta.ContainsKey(AssignmentKeys.CostAllocation)
            && (stored.LastOrDefault(a => a.ValidFrom <= date && (a.ValidTo == null || a.ValidTo > date)) ?? stored.OrderBy(a => a.ValidFrom).FirstOrDefault()) is { } inForce)
        {
            if (!await AllowsAsync(inForce, EmploymentAssignmentAccess.Scope, "read", ct).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
            }

            if (await NotEditableAsync(EmploymentAssignmentAccess.Fields, EmploymentAssignmentAccess.Scope, inForce, [AssignmentKeys.CostAllocation], ct).ConfigureAwait(false) is { Count: > 0 } closed)
            {
                return NotEditable(closed);
            }
        }

        var before = EmploymentTimeline.Plan([.. events.Select(EmploymentApplier.ToTimeline)], out _);
        List<string> Changed(EmploymentAssignment row, PlannedRow plan)
        {
            var keys = EmploymentApplier.Differences(row, plan.Values);
            if (EmploymentTimeline.On(before, row.ValidFrom) is { } was && (was.CostFollowsUnit || plan.CostFollowsUnit))
            {
                keys.Remove(AssignmentKeys.CostAllocation);
                if (was.CostFollowsUnit != plan.CostFollowsUnit)
                {
                    keys.Add(AssignmentKeys.CostAllocation);
                }
            }

            return keys;
        }

        var denied = new List<string>();
        foreach (var row in stored)
        {
            var plan = planned.FirstOrDefault(p => p.ValidFrom == row.ValidFrom) ?? EmploymentTimeline.On(planned, row.ValidFrom);
            var changedKeys = plan is null ? [.. AssignmentKeys.All] : Changed(row, plan);
            var touched = plan is null || plan.ValidFrom != row.ValidFrom || plan.ValidTo != row.ValidTo || EmploymentApplier.Differences(row, plan.Values).Count > 0;
            if (!touched)
            {
                continue;
            }

            if (!await AllowsAsync(row, EmploymentAssignmentAccess.Scope, "read", ct).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
            }

            denied.AddRange(await NotEditableAsync(EmploymentAssignmentAccess.Fields, EmploymentAssignmentAccess.Scope, row, changedKeys, ct).ConfigureAwait(false));
        }

        foreach (var plan in planned)
        {
            var row = stored.FirstOrDefault(a => a.ValidFrom == plan.ValidFrom);
            if ((row is null || row.ValidTo != plan.ValidTo || EmploymentApplier.Differences(row, plan.Values).Count > 0)
                && !await AllowsAsync(Transient(employment, plan), EmploymentAssignmentAccess.Scope, "read", ct).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
            }

            // A new row splits the stored row in force on its date: the fields it changes there must be editable on that row.
            if (row is null && stored.LastOrDefault(a => a.ValidFrom <= plan.ValidFrom && (a.ValidTo == null || a.ValidTo > plan.ValidFrom)) is { } covering)
            {
                denied.AddRange(await NotEditableAsync(EmploymentAssignmentAccess.Fields, EmploymentAssignmentAccess.Scope, covering, Changed(covering, plan), ct).ConfigureAwait(false));
            }
        }

        denied.AddRange(await NotEditableAsync(EmploymentAccess.Fields, EmploymentAccess.Scope, employment, employmentDelta.Select(d => d.Key).Where(k => k != "confirmation_date"), ct).ConfigureAwait(false));
        if (denied.Count > 0)
        {
            return NotEditable(denied);
        }

        // The employment's dates stay consistent with a corrected joining date (review S1.20b finding 10, BR-02).
        if (DatesProblem(employment, planned, employmentDelta) is { } dates)
        {
            return dates;
        }

        // The backdated change check (GHR-04, ruling Q6, CR-096): asked before saving and kept on the event; never a refusal here.
        var report = await impact.RunAsync(new EmploymentChange(employment.Id, employment.CompanyId, kind!, date, earliest, IsTermination: false), today, ct).ConfigureAwait(false);
        changes["impact"] = JsonSerializer.SerializeToNode(report, JsonSerializerOptions.Web);
        // A correction waits when its own kind is listed or when the kind it finally replaces is (review S1.20b finding 1). A
        // correction of the start (hire or rehire, never listed) that changes job details waits when any job-change kind is listed,
        // so the start cannot be used to change a title, grade or unit without the approval those kinds need (follow-up A, FR-XM-32,
        // CR-076 S1.20b detail r). One that only moves the joining date applies as before.
        // A change written by an approved bulk update or restructure was approved with its batch by a second person who saw it in the preview (review S1.73a M1, ruling R-1350).
        // A change of one's own employment always waits for a second person, whatever the company lists (X3, R-3348; FR-XM-32).
        var own = await OwnEmployment.IsAsync(db, employment, actor.UserId, ct).ConfigureAwait(false);
        var needsApproval = batchApproval.Covering(kind!, employment.Id, target?.Id) is null && (own
            || await NeedsApprovalAsync(kind!, employment.CompanyId, ct).ConfigureAwait(false)
            || (rootKind is not null && await NeedsApprovalAsync(rootKind, employment.CompanyId, ct).ConfigureAwait(false))
            || (StartsEmployment(rootKind) && delta.Count > 0 && await NeedsApprovalAsync(AssignmentKinds, employment.CompanyId, ct).ConfigureAwait(false)));
        if (!save)
        {
            return new PeopleResult(PeopleOutcome.Done, Body: new
            {
                valid = true,
                needsApproval,
                status = needsApproval ? "pending_approval" : date <= today ? "effective" : "approved",
                impact = report,
            });
        }

        e.Changes = JsonSerializer.SerializeToDocument(changes);
        if (needsApproval)
        {
            // FR-XM-32 (ruling Q11): the change waits for the route; the requester and the employee never approve it.
            e.Status = "pending_approval";
            db.Add(e);
            await StrengthGuard.UseAsync(db, changes, e.Id, now, actor.UserId, ct).ConfigureAwait(false);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            var started = await workflow.StartAsync(new WorkflowStartRequest(DocumentType, e.Id, employment.CompanyId,
                await OwnRows.UsersOfAsync(db, employment.PersonId, ct).ConfigureAwait(false), RouteValues(employment, e, EmploymentTimeline.On(planned, date))), Transaction, ct).ConfigureAwait(false);
            if (own && started.CannotAssign == WorkflowStarted.OnlyExcluded)
            {
                return PeopleResult.Conflict(OwnEmployment.NobodyElse); // the request would only wait: nothing is saved, and the person is told who is missing (R-3903)
            }

            e.WorkflowInstanceId = started.InstanceId;
            Touch(employment, r.RowVersion!.Value);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Pending, Body: new { eventId = e.Id, status = e.Status, instanceId = started.InstanceId, rowVersion = employment.RowVersion, impact = report });
        }

        EmploymentApplier.SetApplied(e, events, today, now, actor.UserId);
        db.Add(e);
        await StrengthGuard.UseAsync(db, changes, e.Id, now, actor.UserId, ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        List<EmploymentEvent> all = [.. events, e];
        if (await applier.SyncRowsAsync(employment, all, now, actor.UserId, ct).ConfigureAwait(false) is { } refused)
        {
            return PeopleResult.Invalid(refused);
        }

        await applier.ApplyEmploymentFieldsAsync(employment, e, today, ct).ConfigureAwait(false);
        if (EmploymentApplier.Announces(e, all, today))
        {
            applier.RaiseChanged(employment, e, all, now, actor.UserId);
        }

        Touch(employment, r.RowVersion!.Value);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Created, Body: new { eventId = e.Id, status = e.Status, rowVersion = employment.RowVersion, impact = report });
    }

    /// <summary>
    /// The joining date the planned rows give (a correction of the hire moves it) checked against the employment's other dates as
    /// they will be: the confirmation not before it (BR-02), the service start not after it (an earlier one is carried over by a
    /// transfer, S1.20c), the expected end not before it.
    /// </summary>
    private static PeopleResult? DatesProblem(Employment employment, IReadOnlyList<PlannedRow> planned, JsonObject delta)
    {
        var joining = planned.Count > 0 ? planned[0].ValidFrom : employment.JoiningDate;
        static DateOnly? Date(JsonObject d, string key, DateOnly? current) =>
            d.ContainsKey(key) ? d[key] is { } v ? DateOnly.Parse(v.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture) : null : current;
        var service = Date(delta, "service_start_date", employment.ServiceStartDate == employment.JoiningDate ? joining : employment.ServiceStartDate);
        var confirmation = Date(delta, "confirmation_date", employment.ConfirmationDate);
        var end = Date(delta, "expected_end_date", employment.ExpectedEndDate);
        return confirmation < joining ? Field("effectiveDate", ConfirmationBeforeJoiningAfter)
            : service > joining ? Field("employment.serviceStartDate", ServiceStartAfterJoining)
            : end < joining ? Field("employment.expectedEndDate", DateOrder)
            : null;
    }

    /// <summary>Whether a kind starts an employment: a hire or a rehire (review S1.20c finding 7).</summary>
    private static bool StartsEmployment(string? kind) => kind is "hire" or "rehire";

    /// <summary>The event a correction finally replaces, following the chain of corrections; null when the chain is broken.</summary>
    private static EmploymentEvent? RootEvent(EmploymentEvent target, List<EmploymentEvent> events)
    {
        var current = target;
        for (var i = 0; current is not null && current.Kind == "data_correction" && i < events.Count; i++)
        {
            var next = current.CorrectsEventId;
            current = next is null ? null : events.FirstOrDefault(x => x.Id == next);
        }

        return current;
    }

    /// <summary>The kind a correction finally replaces (a correction of a correction replaces what the first one replaced).</summary>
    private static string RootKind(EmploymentEvent target) =>
        target.Kind != "data_correction" ? target.Kind
        : target.Changes?.RootElement.TryGetProperty("corrects_kind", out var k) == true && k.ValueKind == JsonValueKind.String ? k.GetString()! : "data_correction";

    /// <summary>The employment fields of a correction (ruling Q2), checked and stored as snake_case keys.</summary>
    private static void EmploymentDelta(EmploymentFieldsInput input, Employment employment, JsonObject delta, Errors errors, IReadOnlyList<CatalogueCode> types)
    {
        var clear = (input.Clear ?? []).ToHashSet(StringComparer.Ordinal);
        foreach (var name in clear.Where(n => n != "expectedEndDate"))
        {
            errors.Add("employment." + name, CannotClear);
        }

        if (input.EmployeeType is { } type)
        {
            if (!types.Any(t => t.Code == type))
            {
                errors.Add("employment.employeeType", UnknownCode);
            }

            delta["employee_type"] = type;
        }

        if (input.ServiceStartDate is { } start)
        {
            delta["service_start_date"] = Iso(start);
        }

        if (input.ExpectedEndDate is { } end)
        {
            if (end < employment.JoiningDate)
            {
                errors.Add("employment.expectedEndDate", DateOrder);
            }

            delta["expected_end_date"] = Iso(end);
        }
        else if (clear.Contains("expectedEndDate"))
        {
            delta["expected_end_date"] = null;
        }
    }

    /// <summary>
    /// The pay group an event or a hire sets (slice S1.34a, FR-HRM-PAY-01): it must be a switched-on group of the employment's company.
    /// (The composite foreign key refuses another company's group; this adds the switched-off case with a clear answer.)
    /// </summary>
    private async Task<PeopleResult?> PayGroupProblemAsync(Guid company, JsonObject delta, CancellationToken ct)
    {
        if (delta[AssignmentKeys.PayGroup] is not { } node)
        {
            return null;
        }

        var group = Guid.Parse(node.GetValue<string>());
        return await db.Set<PayGroup>().AsNoTracking().AnyAsync(g => g.Id == group && g.CompanyId == company && g.IsActive && !g.IsDeleted, ct).ConfigureAwait(false)
            ? null
            : Field("assignment.payGroupId", "errors.hrm.pay.group_not_found");
    }

    /// <summary>
    /// A move out of a pay group is refused while the group has a payroll run that has not finished (slice S1.34a, FR-HRM-PAY-01): a
    /// stored row whose group the planned rows change names the old group; a run of it in any status but closed or cancelled blocks.
    /// </summary>
    private async Task<PeopleResult?> OpenRunProblemAsync(IReadOnlyList<EmploymentAssignment> stored, IReadOnlyList<PlannedRow> planned, CancellationToken ct)
    {
        var leaving = new HashSet<Guid>();
        foreach (var plan in planned)
        {
            // The stored row in force on the planned row's first day names the group the employee is in then.
            var covering = stored.LastOrDefault(a => a.ValidFrom <= plan.ValidFrom && (a.ValidTo == null || a.ValidTo > plan.ValidFrom));
            if (covering?.PayGroupId is { } old && plan.Values[AssignmentKeys.PayGroup]?.GetValue<string>() != old.ToString())
            {
                leaving.Add(old);
            }
        }

        if (leaving.Count > 0
            && await db.Set<PayRun>().AsNoTracking().AnyAsync(r => leaving.Contains(r.PayGroupId) && r.Status != "closed" && r.Status != "cancelled", ct).ConfigureAwait(false))
        {
            return Field("assignment.payGroupId", "errors.hrm.pay.group_open_run");
        }

        return null;
    }

    /// <summary>
    /// Problems of the planned rows the database would refuse less clearly: a manager who is the employee, or an employment that is
    /// not current. The cost allocation, the company of every reference and reporting cycles are checked by the database too.
    /// </summary>
    private async Task<PeopleResult?> PlannedProblemAsync(Employment employment, IReadOnlyList<PlannedRow> planned, JsonObject changed, CancellationToken ct)
    {
        if (planned.Any(p => p.Values[AssignmentKeys.Manager] is { } m && Guid.Parse(m.GetValue<string>()) == employment.Id))
        {
            return Field("assignment.managerEmploymentId", OwnManager);
        }

        if (changed[AssignmentKeys.Manager] is { } node)
        {
            var manager = Guid.Parse(node.GetValue<string>());

            // The manager's employment is held until commit (review S1.20b finding 7): two opposite manager changes made at the same
            // moment wait for each other, so the reporting-cycle trigger of the second sees the first (or one is stopped as a deadlock).
            if (db.Database.CurrentTransaction is not null)
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.employments where id = {manager} for share", ct).ConfigureAwait(false);
            }

            if (!await db.Set<Employment>().AsNoTracking().AnyAsync(m => m.Id == manager && m.CompanyId == employment.CompanyId && CurrentStatuses.Contains(m.Status), ct).ConfigureAwait(false))
            {
                return Field("assignment.managerEmploymentId", ManagerNotCurrent);
            }
        }

        return null;
    }

    /// <summary>An assignment row as a change would put it in force, for the data-scope check (never saved).</summary>
    private static EmploymentAssignment Transient(Employment employment, PlannedRow row) => new()
    {
        CompanyId = employment.CompanyId,
        EmploymentId = employment.Id,
        EventId = row.EventId,
        OrgUnitId = Guid.Parse(row.Values[AssignmentKeys.OrgUnit]!.GetValue<string>()),
        BranchId = Guid.Parse(row.Values[AssignmentKeys.Branch]!.GetValue<string>()),
        Title = row.Values[AssignmentKeys.Title]!.GetValue<string>(),
        CostAllocation = JsonDocument.Parse("[]"),
        ValidFrom = row.ValidFrom,
        ValidTo = row.ValidTo,
    };

    /// <summary>Whether the company's setting lists the kind as needing approval (ruling Q11).</summary>
    private Task<bool> NeedsApprovalAsync(string kind, Guid companyId, CancellationToken ct) => NeedsApprovalAsync([kind], companyId, ct);

    /// <summary>Whether the company's setting lists any of the kinds as needing approval.</summary>
    private async Task<bool> NeedsApprovalAsync(IReadOnlyCollection<string> kinds, Guid companyId, CancellationToken ct)
    {
        var value = (await settings.GetAsync(ApprovalKindsSetting, new SettingContext(companyId, null), ct).ConfigureAwait(false)).Value;
        return value.ValueKind == JsonValueKind.Array && value.EnumerateArray().Any(v => v.ValueKind == JsonValueKind.String && kinds.Contains(v.GetString()!, StringComparer.Ordinal));
    }

    /// <summary>The values the route's conditions may test (document type <c>hrm.employment_event</c> in workflow.json).</summary>
    private static Dictionary<string, JsonElement> RouteValues(Employment employment, EmploymentEvent e, PlannedRow? after)
    {
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["company"] = JsonSerializer.SerializeToElement(employment.CompanyId.ToString()),
            ["kind"] = JsonSerializer.SerializeToElement(e.Kind),
            ["effective_date"] = JsonSerializer.SerializeToElement(Iso(e.EffectiveDate)),
            ["employment"] = JsonSerializer.SerializeToElement(employment.Id.ToString()), // the link of the request opens the employee's page (R-2694)
            ["employee_no"] = JsonSerializer.SerializeToElement(employment.EmployeeNo),
        };
        if (employment.UserRef is { } user)
        {
            values["employee"] = JsonSerializer.SerializeToElement(user.ToString());
        }

        if (after?.Values[AssignmentKeys.OrgUnit] is { } unit)
        {
            values["unit"] = JsonSerializer.SerializeToElement(unit.GetValue<string>());
        }

        return values;
    }
}
