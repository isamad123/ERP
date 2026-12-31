using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Separations;
using Erp.Hrm.Contracts.Letters;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Contracts.Separations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Access;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Metadata;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Erp.Hrm.Infrastructure.Separations;

/// <summary>
/// Separations (slice S1.25b Build items 4, 5, 6 and 7; FR-HRM-ONB-03, -06, -13, -14, FR-XM-32). An employee submits a resignation for their own employment; HR records a resignation or another exit
/// (termination, end of contract, retirement, death, absconding, other) inside the data scope of its grant. The notice comes from the <c>notice_period</c> policy resolved on the submission date
/// (no policy and no day given by HR: refused, never a default number), the last working day is the submission plus the notice or the day asked for with the shortfall in days (ruling Q6: days
/// only, money is S1.43). The acceptance goes through the route of document type <c>hrm.separation</c> (the employee never decides it: FR-XM-32), or at once when HR records an exit and the
/// company's setting says no approval. Withdrawing while the request waits is the kernel's withdraw of the request; an accepted separation is withdrawn only through a held change a second person
/// approves (Q10). A completed separation is never reopened (database rule). Dates are the company's (injected clock, the company's time zone).
/// </summary>
internal sealed class SeparationService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IOptionListReader optionLists,
    IHeldChanges held,
    IPolicyResolver policies,
    EmploymentApplier applier,
    ISeparationClearance clearance,
    IWorkflowQueries approvals,
    IEmployeeLetters letters,
    SeparationStarter starter,
    ILeaverAccess leavers,
    IUserDisabling disabling) : ISeparationService
{
    private const int PageLimit = 200;
    private static readonly string[] Current = ["active", "on_notice"];

    private DbContextScopeSource Source => new(db);

    // ------------------------------------------------------------------ reads

    public async Task<PeopleResult> ListAsync(SeparationQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        // "Own" is every employment of the person, one without a sign-in of its own included (R-3352).
        var mine = OwnRows.OfPerson(db, actor.UserId);
        IQueryable<Separation> q;
        if (query.Mine)
        {
            if (!await permissions.HasPermissionAsync(SeparationPermissions.Submit, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden();
            }

            q = db.Set<Separation>().AsNoTracking().Where(s => mine.Any(e => e.Id == s.EmploymentId));
        }
        else
        {
            // Alumni (completed exits with their rehire eligibility) are HR's alone (FR-HRM-ONB-13).
            if (!await permissions.HasPermissionAsync(query.Alumni ? SeparationPermissions.ExitData : SeparationPermissions.Read, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden();
            }

            q = await scope.ApplyActionAsync(db.Set<Separation>().AsNoTracking(), SeparationAccess.Scope, query.Alumni ? SeparationPermissions.ExitData : SeparationPermissions.Read, Source, cancellationToken).ConfigureAwait(false);
        }

        // Nobody learns of their own recorded exit from a list before it is accepted, whatever their role (R-1748).
        var users = await OwnRows.SignInsOfAsync(db, actor.UserId, cancellationToken).ConfigureAwait(false);
        q = q.Where(s => s.Status == SeparationStatuses.Accepted || s.Status == SeparationStatuses.Completed || (s.Kind == SeparationStatuses.Resignation && users.Contains(s.CreatedBy))
            || !mine.Any(e => e.Id == s.EmploymentId));

        if (query.Alumni)
        {
            q = q.Where(s => s.Status == SeparationStatuses.Completed);
        }
        else if (!string.IsNullOrEmpty(query.Status))
        {
            q = q.Where(s => s.Status == query.Status);
        }

        if (!string.IsNullOrEmpty(query.Kind))
        {
            q = q.Where(s => s.Kind == query.Kind);
        }

        if (query.EmploymentId is { } employmentId)
        {
            q = q.Where(s => s.EmploymentId == employmentId);
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var like = global::Erp.BuildingBlocks.Infrastructure.Persistence.ListSearch.Pattern(query.Search.Trim());
            q = q.Where(s => db.Set<Employment>().Any(e => e.Id == s.EmploymentId && EF.Functions.ILike(e.EmployeeNo, like)));
        }

        var total = await q.CountAsync(cancellationToken).ConfigureAwait(false);
        var pageSize = Math.Clamp(query.PageSize <= 0 ? 50 : query.PageSize, 1, PageLimit);
        var rows = await q.OrderBy(s => s.Status == SeparationStatuses.Completed ? 1 : 0).ThenByDescending(s => s.SubmittedOn).ThenBy(s => s.Id)
            .Skip((Math.Max(1, query.Page) - 1) * pageSize).Take(pageSize).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new SeparationPage(await ViewsAsync(rows, cancellationToken).ConfigureAwait(false), total));
    }

    public async Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var row = await db.Set<Separation>().AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return PeopleResult.NotFound;
        }

        var own = await IsOwnAsync(row, cancellationToken).ConfigureAwait(false);
        var users = await OwnRows.SignInsOfAsync(db, actor.UserId, cancellationToken).ConfigureAwait(false);
        var sees = await permissions.HasPermissionAsync(SeparationPermissions.Read, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsAsync(row, SeparationAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        if (own ? !Shown(row, users) : !sees)
        {
            return PeopleResult.NotFound; // one's own exit that HR recorded does not exist for the person until it is accepted (R-1748)
        }

        var view = (await ViewsAsync([row], cancellationToken).ConfigureAwait(false))[0];
        if (own || !sees)
        {
            return new PeopleResult(PeopleOutcome.Done, Body: new SeparationDetail(view, null, []));
        }

        var open = await clearance.OpenItemsAsync(row.EmploymentId, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new SeparationDetail(view, open, await LettersAsync(row, cancellationToken).ConfigureAwait(false)) { LeaverSignIn = await SignInAsync(row, cancellationToken).ConfigureAwait(false) });
    }

    /// <summary>The limited sign-in of the person who left (G24, R-3863): the day comes from the account, which an administrator may have ended earlier.</summary>
    private async Task<LeaverSignIn?> SignInAsync(Separation row, CancellationToken ct)
    {
        if (row.AccessLimitedAt is null)
        {
            return null;
        }

        var state = await UserOfAsync(row, ct).ConfigureAwait(false) is { } user ? await leavers.StateAsync(user, ct).ConfigureAwait(false) : null;
        var open = state is { Open: true } && row.UserDisabledAt is null;
        return new LeaverSignIn(open ? state!.Until : null, open, open && await scope.AllowsActionAsync(row, SeparationAccess.Scope, SeparationPermissions.Record, Source, ct).ConfigureAwait(false));
    }

    private Task<Guid?> UserOfAsync(Separation row, CancellationToken ct) => db.Set<Employment>().AsNoTracking().Where(e => e.Id == row.EmploymentId).Select(e => e.UserRef).FirstOrDefaultAsync(ct);

    public async Task<PeopleResult> EndSignInAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(SeparationPermissions.Record, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<Separation>().AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || await IsOwnAsync(row, cancellationToken).ConfigureAwait(false) || !await scope.AllowsActionAsync(row, SeparationAccess.Scope, SeparationPermissions.Record, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (await SignInAsync(row, cancellationToken).ConfigureAwait(false) is not { Open: true } || await UserOfAsync(row, cancellationToken).ConfigureAwait(false) is not { } user)
        {
            return PeopleResult.Conflict(SeparationErrors.SignInNotOpen);
        }

        // The kernel's own transaction: what it did stands, and the date below only says so (the daily job writes it too).
        await disabling.DisableAsync(user, "leaver_sign_in_ended", cancellationToken).ConfigureAwait(false);
        var held = await db.Set<Separation>().FirstAsync(s => s.Id == id, cancellationToken).ConfigureAwait(false);
        held.UserDisabledAt ??= clock.UtcNow;
        EmploymentApplier.Bump(held, clock.UtcNow, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new LeaverSignIn(null, false, false));
    }

    public async Task<PeopleResult> MineAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(SeparationPermissions.Submit, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var mine = OwnRows.OfPerson(db, actor.UserId);
        var users = await OwnRows.SignInsOfAsync(db, actor.UserId, cancellationToken).ConfigureAwait(false);
        var row = (await db.Set<Separation>().AsNoTracking().Where(s => mine.Any(e => e.Id == s.EmploymentId)).ToListAsync(cancellationToken).ConfigureAwait(false))
            .Where(s => Shown(s, users))
            .OrderBy(s => SeparationRules.IsOpen(s.Status) ? 0 : 1).ThenByDescending(s => s.CreatedAt).ThenBy(s => s.Id).FirstOrDefault();
        return new PeopleResult(PeopleOutcome.Done, Body: new { separation = row is null ? null : (await ViewsAsync([row], cancellationToken).ConfigureAwait(false))[0] });
    }

    public async Task<PeopleResult> ClearanceAsync(Guid employmentId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(SeparationPermissions.Read, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId, cancellationToken).ConfigureAwait(false);
        var probe = employment is null ? null : new Separation { CompanyId = employment.CompanyId, EmploymentId = employment.Id };
        if (probe is null || !await scope.AllowsAsync(probe, SeparationAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var open = await clearance.OpenItemsAsync(employmentId, cancellationToken).ConfigureAwait(false);
        if (await OwnRows.OfPerson(db, actor.UserId).AnyAsync(e => e.Id == employmentId, cancellationToken).ConfigureAwait(false))
        {
            open = await SeparationClearance.ForThePersonAsync(open, db, approvals, cancellationToken).ConfigureAwait(false);
            if (open.SeparationId is { } known && !Shown(await db.Set<Separation>().AsNoTracking().FirstAsync(s => s.Id == known, cancellationToken).ConfigureAwait(false),
                    await OwnRows.SignInsOfAsync(db, actor.UserId, cancellationToken).ConfigureAwait(false)))
            {
                open = open with { SeparationId = null, LastWorkingDay = null }; // the reader's own recorded exit, not accepted yet (R-1748)
            }
        }

        return new PeopleResult(PeopleOutcome.Done, Body: open);
    }

    public async Task<PeopleResult> CatalogueAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(SeparationPermissions.Submit, cancellationToken).ConfigureAwait(false) && !await permissions.HasPermissionAsync(SeparationPermissions.Read, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var reasons = (await optionLists.ItemsAsync(SeparationEvents.ExitReasonList, true, cancellationToken).ConfigureAwait(false))
            .OrderBy(i => i.Seq).ThenBy(i => i.Code, StringComparer.Ordinal).Select(i => new { code = i.Code, label = Erp.Hrm.Infrastructure.Documents.VaultAccess.LabelOf(i.Label) }).ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new { kinds = SeparationStatuses.Kinds, exitReasons = reasons });
    }

    // ------------------------------------------------------------------ writes

    public async Task<PeopleResult> SubmitAsync(SeparationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var user = actor.UserId;
        var kind = string.IsNullOrWhiteSpace(request.Kind) ? SeparationStatuses.Resignation : request.Kind.Trim();
        if (!SeparationStatuses.Kinds.Contains(kind))
        {
            return Field("kind", SeparationErrors.KindInvalid);
        }

        // Whose exit: the caller's own employment, or another one HR records inside its data scope.
        Employment? employment;
        var byHr = false;
        if (request.EmploymentId is { } wanted && wanted != Guid.Empty)
        {
            employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == wanted, cancellationToken).ConfigureAwait(false);
            if (employment is null)
            {
                return PeopleResult.NotFound;
            }

            byHr = !await OwnEmployment.IsAsync(db, employment, user, cancellationToken).ConfigureAwait(false);
            if (!byHr && kind != SeparationStatuses.Resignation)
            {
                return PeopleResult.Forbidden(SeparationErrors.OwnSeparation); // nobody records an exit of their own but the resignation they send (R-3348)
            }
        }
        else
        {
            var own = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == user && Current.Contains(e.Status)).OrderByDescending(e => e.IsPrimary).ThenBy(e => e.EmployeeNo).Take(2).ToListAsync(cancellationToken).ConfigureAwait(false);
            if (own.Count == 0)
            {
                return Field("employmentId", SeparationErrors.EmploymentRequired);
            }

            employment = own[0];
        }

        if (kind != SeparationStatuses.Resignation)
        {
            byHr = true; // the employee submits only a resignation
        }

        if (byHr)
        {
            if (!await permissions.HasPermissionAsync(SeparationPermissions.Record, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden();
            }

            var probe = new Separation { CompanyId = employment.CompanyId, EmploymentId = employment.Id };
            if (!await scope.AllowsAsync(probe, SeparationAccess.Scope, "record", Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.NotFound; // outside the caller's scope: not shown to exist
            }
        }
        else if (!await permissions.HasPermissionAsync(SeparationPermissions.Submit, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (employment.Status != "active")
        {
            return PeopleResult.Conflict(employment.Status == "on_notice" ? SeparationErrors.AlreadyOpen : SeparationErrors.EmploymentClosed);
        }

        if (await OpenRefusalAsync(employment, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            return PeopleResult.Conflict(refusal);
        }

        var now = clock.UtcNow;
        var today = await applier.TodayAsync(employment.CompanyId, now, cancellationToken).ConfigureAwait(false);
        var submittedOn = byHr && request.SubmittedOn is { } given ? given : today;
        if (submittedOn > today)
        {
            return Field("submittedOn", SeparationErrors.RequestedDayInvalid);
        }

        if (request.Note is { Length: > SeparationRules.MostNote })
        {
            return Field("note", SeparationErrors.NoteTooLong);
        }

        if (request.ExitReasonCode is { } reason && !await IsExitReasonAsync(reason, cancellationToken).ConfigureAwait(false))
        {
            return Field("exitReasonCode", SeparationErrors.ReasonUnknown);
        }

        // The notice of the policy on the submission date; the last working day asked for (the employee's request, or HR's day).
        var resolution = await policies.ResolveAsync(employment.Id, SeparationRules.NoticePolicyType, submittedOn, cancellationToken).ConfigureAwait(false);
        var noticeDays = SeparationRules.NoticeDays(SeparationRules.FirstMatch(resolution), SeparationRules.ServiceMonths(employment.ServiceStartDate, submittedOn));
        var asked = byHr ? request.LastWorkingDay ?? request.RequestedLastDay : request.RequestedLastDay;
        if (kind == SeparationStatuses.Resignation && noticeDays is null && asked is null)
        {
            return PeopleResult.Conflict(SeparationErrors.NoNoticePolicy);
        }

        if (kind != SeparationStatuses.Resignation && asked is null)
        {
            return Field("lastWorkingDay", SeparationErrors.LastDayRequired);
        }

        if (asked is { } day && ((kind == SeparationStatuses.Resignation && day < submittedOn) || (!byHr && day < today)))
        {
            return Field(byHr ? "lastWorkingDay" : "requestedLastDay", SeparationErrors.LastDayBeforeToday);
        }

        var plan = SeparationRules.Plan(submittedOn, noticeDays ?? 0, asked);
        var shortfall = kind == SeparationStatuses.Resignation && noticeDays is not null ? plan.ShortfallDays : null;
        Separation row;
        bool pending;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            (row, pending) = await starter.StartAsync(
                new NewSeparation(employment, kind, submittedOn, plan, asked, shortfall, request.ExitReasonCode, request.Note, byHr, null, today), tx.GetDbTransaction(), now, user, cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            return PeopleResult.Conflict(await OpenRefusalAsync(employment, cancellationToken).ConfigureAwait(false) ?? SeparationErrors.AlreadyOpen); // the database's one-open-separation key
        }

        var view = (await ViewsAsync([row], cancellationToken).ConfigureAwait(false))[0];
        return new PeopleResult(pending ? PeopleOutcome.Pending : PeopleOutcome.Created, Body: view);
    }

    public async Task<PeopleResult> ReverseAsync(Guid id, SeparationDecision request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(SeparationPermissions.Reverse, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<Separation>().AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || await IsOwnAsync(row, cancellationToken).ConfigureAwait(false) || !await scope.AllowsAsync(row, SeparationAccess.Scope, "reverse", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            return Field("reason", SeparationErrors.ReasonRequired);
        }

        if (row.Status != SeparationStatuses.Accepted)
        {
            return PeopleResult.Conflict(SeparationErrors.NotAccepted);
        }

        var today = await applier.TodayAsync(row.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        if (row.LastWorkingDay is { } last && last < today)
        {
            return PeopleResult.Conflict(SeparationErrors.LastDayPassed);
        }

        if ((await held.PendingAsync(SeparationEvents.ReverseHeldKind, row.Id, cancellationToken).ConfigureAwait(false)).Count > 0)
        {
            return PeopleResult.Conflict(SeparationErrors.ReversePending);
        }

        if (request.RowVersion is { } version && version != row.RowVersion)
        {
            return PeopleResult.Conflict("errors.data.concurrency");
        }

        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var payload = JsonSerializer.Serialize(new SeparationReverseHeld(row.Id, row.RowVersion), JsonSerializerOptions.Web);
        var requestId = await held.SubmitAsync(new HeldChangeRequest(SeparationEvents.ReverseHeldKind, SeparationAccess.Scope.Resource, row.Id, payload, request.Reason.Trim()), tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Pending, Body: new { id = row.Id, requestId });
    }

    public async Task<PeopleResult> ExitDataAsync(Guid id, ExitDataWrite request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(SeparationPermissions.ExitData, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<Separation>().FirstOrDefaultAsync(s => s.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || await IsOwnAsync(row, cancellationToken).ConfigureAwait(false) || !await scope.AllowsAsync(row, SeparationAccess.Scope, "exit_data", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (row.Status is SeparationStatuses.Rejected or SeparationStatuses.Withdrawn)
        {
            return PeopleResult.Conflict(SeparationErrors.WrongStatus);
        }

        if (request.RowVersion is { } version && version != row.RowVersion)
        {
            return PeopleResult.Conflict("errors.data.concurrency");
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(request.ExitReasonCode) && !await IsExitReasonAsync(request.ExitReasonCode.Trim(), cancellationToken).ConfigureAwait(false))
        {
            errors["exitReasonCode"] = [SeparationErrors.ReasonUnknown];
        }

        if (request.RehireNote is { Length: > SeparationRules.MostNote })
        {
            errors["rehireNote"] = [SeparationErrors.NoteTooLong];
        }

        if (request.WaiveShortfallReason is not null)
        {
            if (string.IsNullOrWhiteSpace(request.WaiveShortfallReason))
            {
                errors["waiveShortfallReason"] = [SeparationErrors.ReasonRequired];
            }
            else if (row.NoticeShortfallDays is not > 0 || row.Status == SeparationStatuses.Completed)
            {
                errors["waiveShortfallReason"] = [SeparationErrors.ShortfallNone];
            }
            else if (request.WaiveShortfallReason.Length > SeparationRules.MostNote)
            {
                errors["waiveShortfallReason"] = [SeparationErrors.NoteTooLong];
            }
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        if (!string.IsNullOrWhiteSpace(request.ExitReasonCode))
        {
            row.ExitReasonCode = request.ExitReasonCode.Trim();
        }

        if (request.IsRehireEligible is { } eligible)
        {
            row.IsRehireEligible = eligible;
        }

        if (request.RehireNote is not null)
        {
            row.RehireNote = string.IsNullOrWhiteSpace(request.RehireNote) ? null : request.RehireNote.Trim();
        }

        if (request.WaiveShortfallReason is { } waive)
        {
            row.ShortfallWaivedReason = waive.Trim();
        }

        EmploymentApplier.Bump(row, clock.UtcNow, actor.UserId);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            return PeopleResult.Conflict("errors.data.concurrency");
        }

        return new PeopleResult(PeopleOutcome.Done, Body: (await ViewsAsync([row], cancellationToken).ConfigureAwait(false))[0]);
    }

    public async Task<PeopleResult> DraftLetterAsync(Guid id, string letterType, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(SeparationPermissions.Read, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<Separation>().AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || await IsOwnAsync(row, cancellationToken).ConfigureAwait(false) || !await scope.AllowsAsync(row, SeparationAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (!SeparationRules.ProposedLetters(row.Kind).Contains(letterType, StringComparer.Ordinal))
        {
            return Field("letterType", SeparationErrors.LetterUnknown);
        }

        var made = await letters.DraftAsync(new LetterDraftInput(row.EmploymentId, letterType, null, null), cancellationToken).ConfigureAwait(false);
        return made.Succeeded
            ? new PeopleResult(PeopleOutcome.Created, Body: new { letterId = made.LetterId, status = made.Status })
            : made.Error == "errors.access.forbidden" ? PeopleResult.Forbidden() : PeopleResult.Invalid(made.Error ?? "errors.data.invalid_request");
    }

    // ------------------------------------------------------------------ helpers

    private static PeopleResult Field(string name, string key) => PeopleResult.Fields(new Dictionary<string, string[]> { [name] = [key] });

    /// <summary>Whether the separation is the caller's own: nobody writes the exit data, letters or withdrawal of their own exit, whatever their role (review S1.71c L4, R-1757).</summary>
    private Task<bool> IsOwnAsync(Separation row, CancellationToken ct) => OwnRows.OfPerson(db, actor.UserId).AnyAsync(e => e.Id == row.EmploymentId, ct);

    /// <summary>Whether the signed-in person may be shown this separation of their own employment.</summary>
    private static bool Shown(Separation s, HashSet<Guid> users) => MyExitRules.Shown(MyExitRules.SentByAnyOf(s.Kind, s.CreatedBy, users), s.Status);

    /// <summary>Why no other separation can start while one is open; the person themselves is not told of one they may not see (R-1748).</summary>
    private async Task<string?> OpenRefusalAsync(Employment employment, CancellationToken ct)
    {
        var open = await db.Set<Separation>().AsNoTracking().FirstOrDefaultAsync(s => s.EmploymentId == employment.Id && (s.Status == SeparationStatuses.Submitted || s.Status == SeparationStatuses.Accepted), ct).ConfigureAwait(false);
        return open is null ? null
            : await OwnEmployment.IsAsync(db, employment, actor.UserId, ct).ConfigureAwait(false) && !Shown(open, await OwnRows.SignInsOfAsync(db, actor.UserId, ct).ConfigureAwait(false)) ? SeparationErrors.ContactHr
            : SeparationErrors.AlreadyOpen;
    }

    private async Task<bool> IsExitReasonAsync(string code, CancellationToken ct) =>
        (await optionLists.ItemsAsync(SeparationEvents.ExitReasonList, true, ct).ConfigureAwait(false)).Any(i => string.Equals(i.Code, code, StringComparison.Ordinal));

    /// <summary>The letter types proposed for the exit's kind that the company has active, with the latest letter already made for one (not cancelled).</summary>
    private async Task<IReadOnlyList<ProposedLetter>> LettersAsync(Separation row, CancellationToken ct)
    {
        var wanted = SeparationRules.ProposedLetters(row.Kind);
        if (wanted.Count == 0)
        {
            return [];
        }

        var types = (await optionLists.ItemsAsync(SeparationEvents.LetterTypeList, true, ct).ConfigureAwait(false)).Where(t => wanted.Contains(t.Code, StringComparer.Ordinal)).ToList();
        var made = await db.Set<EmployeeLetter>().AsNoTracking().Where(l => l.EmploymentId == row.EmploymentId && wanted.Contains(l.LetterType) && l.Status != "cancelled")
            .OrderByDescending(l => l.CreatedAt).Select(l => new { l.Id, l.LetterType }).ToListAsync(ct).ConfigureAwait(false);
        return [.. wanted.Select(code => (Code: code, Item: types.FirstOrDefault(t => t.Code == code))).Where(x => x.Item is not null)
            .Select(x => new ProposedLetter(x.Code, Erp.Hrm.Infrastructure.Documents.VaultAccess.LabelOf(x.Item!.Label), made.FirstOrDefault(l => l.LetterType == x.Code)?.Id))];
    }

    private async Task<IReadOnlyList<SeparationView>> ViewsAsync(IReadOnlyList<Separation> rows, CancellationToken ct)
    {
        var employmentIds = rows.Select(r => r.EmploymentId).Distinct().ToList();
        var employments = await db.Set<Employment>().AsNoTracking().Where(e => employmentIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct).ConfigureAwait(false);
        var personIds = employments.Values.Select(e => e.PersonId).Distinct().ToList();
        var names = await db.Set<Person>().AsNoTracking().Where(p => personIds.Contains(p.Id)).Select(p => new { p.Id, p.FirstName, p.MiddleName, p.LastName }).ToDictionaryAsync(p => p.Id, ct).ConfigureAwait(false);
        // Rehire data with its own right for the person who left (S1.84c, R-2600).
        var exitData = new HashSet<Guid>();
        if (await permissions.HasPermissionAsync(SeparationPermissions.ExitData, ct).ConfigureAwait(false))
        {
            foreach (var row in rows)
            {
                if (await scope.AllowsActionAsync(row, SeparationAccess.Scope, SeparationPermissions.ExitData, Source, ct).ConfigureAwait(false))
                {
                    exitData.Add(row.Id);
                }
            }
        }

        var users = await OwnRows.SignInsOfAsync(db, actor.UserId, ct).ConfigureAwait(false);
        var mine = await OwnEmployment.IdsAsync(db, actor.UserId, ct).ConfigureAwait(false);
        var pending = new HashSet<Guid>();
        foreach (var row in rows.Where(r => r.Status == SeparationStatuses.Accepted))
        {
            if ((await held.PendingAsync(SeparationEvents.ReverseHeldKind, row.Id, ct).ConfigureAwait(false)).Count > 0)
            {
                pending.Add(row.Id);
            }
        }

        return [.. rows.Select(r =>
        {
            var e = employments[r.EmploymentId];
            var name = names.TryGetValue(e.PersonId, out var n) ? string.Join(' ', new[] { n.FirstName, n.MiddleName, n.LastName }.Where(x => !string.IsNullOrWhiteSpace(x))) : null;
            // What HR wrote about the reader's own exit never reaches them (R-1748): the note is the person's only on the resignation they sent, and the reason only while nobody else has
            // changed that row (HR may correct the reason). Of anybody else's exit both are answered only to holders of the exit data right: the note is meant for HR, and no manager or payroll
            // role reads it (R-3352).
            var own = mine.Contains(r.EmploymentId);
            var sent = own && MyExitRules.SentByAnyOf(r.Kind, r.CreatedBy, users);
            var hr = !own && exitData.Contains(r.Id);
            var reason = hr || (sent && users.Contains(r.UpdatedBy)) ? r.ExitReasonCode : null;
            return new SeparationView(r.Id, r.CompanyId, r.EmploymentId, e.EmployeeNo, name, r.Kind, r.Status, r.SubmittedOn, r.NoticePeriodDays, r.RequestedLastDay, r.LastWorkingDay, r.NoticeShortfallDays,
                own ? null : r.ShortfallWaivedReason, reason, hr ? r.IsRehireEligible : null, hr ? r.RehireNote : null, hr || sent ? r.ReasonNote : null, r.WorkflowInstanceId, r.AcceptedAt, r.CompletedAt, own, pending.Contains(r.Id), r.RowVersion);
        })];
    }
}
