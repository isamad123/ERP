using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Contracts.SelfService;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Audit;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Numbering;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Relations;

/// <summary>
/// Employee-relations cases (slice S1.72a Build items 1 to 6; FR-HRM-ERL-01 to -03, BR-14, FR-XM-05, FR-XM-28 to -32; R-1190 to R-1209).
/// <para><b>Who sees a case (BR-14, R-1192):</b> its active members who declared no conflict of interest; a designated auditor (<c>hrm.cases.audit</c> whose scope
/// covers the case's company), read only and with a purpose; for a standard case whose type says so, the raiser's line manager, read only. A party to the case is
/// never let in by any of these. No role and no data scope opens a case: an HR administrator who is not a member gets "not found", as everybody else does, so a
/// case's existence is never revealed. Every read of case content writes the access log with the case, the fields shown and the purpose.</para>
/// <para><b>What members may do:</b> any reading member except the auditor adds notes; only an owner manages the team, moves the stage, proposes a decision,
/// withdraws or closes. Decisions are made only through the workflow (<see cref="CaseDecisionHandler"/>), never here.</para>
/// </summary>
internal sealed partial class CaseService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    INumberAllocator numbers,
    IWorkflowService workflow,
    IWorkflowRestart restart,
    IApproverDirectory directory,
    IRecordFiles files,
    IFieldEncryptorProvider keys,
    ISensitiveAccessLog accessLog,
    IAuditEvents auditEvents,
    EmploymentApplier applier,
    CaseCalendar calendar,
    CaseConflicts conflicts,
    ITemplateDocuments templates,
    IAttachmentUploader uploader,
    ISettings settings,
    IRoleDirectory roles) : ICaseService
{
    public const string Stale = "errors.data.concurrency";
    public const string TypeInvalid = "errors.hrm.case.type_invalid";
    public const string PartyInvalid = "errors.hrm.case.party_invalid";
    public const string SummaryInvalid = "errors.hrm.case.summary_invalid";
    public const string NoIntake = "errors.hrm.case.no_intake";
    public const string OwnerInvalid = "errors.hrm.case.owner_invalid";
    public const string PartyMember = "errors.hrm.case.party_member";
    public const string PurposeRequired = "errors.hrm.case.purpose_required";
    public const string NotOpen = "errors.hrm.case.not_open";
    public const string OwnerOnly = "errors.hrm.case.owner_only";
    public const string ReadOnly = "errors.hrm.case.read_only";
    public const string EmploymentRequired = "errors.hrm.case.employment_required";

    public const string PurposeInvalid = "errors.hrm.case.purpose_invalid";

    public const int MaxText = 20000;

    /// <summary>The longest purpose a reader may give (it is kept in the access log).</summary>
    public const int MaxPurpose = 500;

    private static readonly string[] Current = ["active", "on_notice"];

    private DbContextScopeSource Source => new(db);

    /// <summary>What the caller is to a case: their declared member roles, whether they read it as auditor or as line manager, and whether they are a party.</summary>
    internal sealed record CaseAccessFacts(Case Case, IReadOnlySet<string> Roles, bool Auditor, bool LineManager, bool Party)
    {
        public bool MayRead => !Party && (Roles.Count > 0 || Auditor || LineManager);

        public bool IsOwner => !Party && Roles.Contains(CaseRoles.Owner);

        public bool MayWrite => !Party && Roles.Any(r => CaseRoles.Writers.Contains(r));

        /// <summary>How the caller sees the case, for the access log and the answer.</summary>
        public string ViewAs => Roles.Count > 0 ? "member:" + string.Join('+', Roles.Order(StringComparer.Ordinal)) : Auditor ? "auditor" : "line_manager";
    }

    // ================================================================== access

    /// <summary>The caller's standing on a case (BR-14). Never consults a role's data scope except for the designated auditor's company.</summary>
    internal async Task<CaseAccessFacts> AccessAsync(Case c, CancellationToken ct)
    {
        // A membership counts only while its user has a current employment (review M5); a party is recognised by the person (review M4).
        var roles = (await CaseParties.Live(db, db.Set<CaseMember>().AsNoTracking().Where(m => m.CaseId == c.Id && m.UserId == actor.UserId))
            .Select(m => m.Role).ToListAsync(ct).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
        var party = (await CaseParties.UsersAsync(db, c.ComplainantEmploymentId, c.RespondentEmploymentId, ct).ConfigureAwait(false)).Contains(actor.UserId);
        if (party)
        {
            return new CaseAccessFacts(c, roles, false, false, true);
        }

        var auditor = await permissions.HasPermissionAsync(CasePermissions.Audit, ct).ConfigureAwait(false)
            && await scope.AllowsAsync(c, CaseAccess.Scope, "audit", Source, ct).ConfigureAwait(false);
        var manager = roles.Count == 0 && !auditor && await IsLineManagerViewerAsync(c, ct).ConfigureAwait(false);
        return new CaseAccessFacts(c, roles, auditor, manager, false);
    }

    /// <summary>A standard case whose type lets the raiser's line manager see it (finding 3): the line manager of the complainant's employment today.</summary>
    private async Task<bool> IsLineManagerViewerAsync(Case c, CancellationToken ct)
    {
        if (c.Confidentiality != CaseLevels.Standard || c.ComplainantEmploymentId is not { } complainant)
        {
            return false;
        }

        var type = await db.Set<CaseType>().AsNoTracking().FirstAsync(t => t.Id == c.TypeId, ct).ConfigureAwait(false);
        if (!CaseTypeRows.Config(type).Routing.LineManagerSees)
        {
            return false;
        }

        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.UtcNow, await applier.ZoneAsync(c.CompanyId, ct).ConfigureAwait(false)).DateTime);
        var managers = await directory.ManagersOfSubjectAsync(complainant.ToString("D"), 1, today, ct).ConfigureAwait(false);
        return managers.Contains(actor.UserId);
    }

    /// <summary>The case and the caller's standing, or null when the caller may not read it (the endpoint answers "not found").</summary>
    private async Task<CaseAccessFacts?> ReadableAsync(Guid id, CancellationToken ct, bool track = false)
    {
        var query = track ? db.Set<Case>() : db.Set<Case>().AsNoTracking();
        var c = await query.FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
        if (c is null)
        {
            return null;
        }

        var access = await AccessAsync(c, ct).ConfigureAwait(false);
        return access.MayRead ? access : null;
    }

    /// <summary>Locks the case row (the order every write uses: case first, then its notes and members) and works out the caller's standing.</summary>
    private async Task<CaseAccessFacts?> LockAsync(Guid id, CancellationToken ct)
    {
        var c = await db.Set<Case>().FromSqlInterpolated($"select * from hrm.cases where id = {id} for update").FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (c is null)
        {
            return null;
        }

        var access = await AccessAsync(c, ct).ConfigureAwait(false);
        return access.MayRead ? access : null;
    }

    /// <summary>Writes the access-log row of a read of case content (Build item 2: the case, the fields, the purpose and how the caller sees it).</summary>
    private Task LogReadAsync(CaseAccessFacts access, IReadOnlyList<string> fields, int rows, string? purpose, CancellationToken ct) =>
        accessLog.RecordAsync(CaseNames.Resource, access.Case.Id, fields, "view", rows, string.IsNullOrWhiteSpace(purpose) ? access.ViewAs : purpose.Trim(),
            "case:" + access.Case.Id.ToString("D") + ";as:" + access.ViewAs, ct);

    /// <summary>A designated auditor gives a purpose for every read (R-1192); a member's purpose is their role.</summary>
    private static PeopleResult? PurposeCheck(CaseAccessFacts access, string? purpose) =>
        purpose is { Length: > MaxPurpose } ? PeopleResult.Fields(new Dictionary<string, string[]> { ["purpose"] = [PurposeInvalid] })
        : access.Roles.Count == 0 && access.Auditor && string.IsNullOrWhiteSpace(purpose) ? PeopleResult.Invalid(PurposeRequired) : null;

    // ================================================================== open and raise

    public async Task<PeopleResult> OpenAsync(CaseOpen open, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(open);
        if (open.CompanyId is not { } company)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["companyId"] = ["errors.data.required"] });
        }

        if (!await permissions.HasPermissionAsync(CasePermissions.Create, cancellationToken).ConfigureAwait(false)
            || !await scope.AllowsAsync(new Case { CompanyId = company }, CaseAccess.Scope, "create", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var owner = open.OwnerUserId ?? actor.UserId;
        return await StartCaseAsync(company, open.TypeId, open.ComplainantEmploymentId, open.RespondentEmploymentId, open.Summary, "hr", owner,
            declareOwner: open.DeclareNoConflict == true && owner == actor.UserId, raisedBy: null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> RaiseAsync(CaseRaise raise, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(raise);
        if (!await permissions.HasPermissionAsync(CasePermissions.Raise, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var mine = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId && Current.Contains(e.Status)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var employment = raise.EmploymentId is { } chosen ? mine.FirstOrDefault(e => e.Id == chosen) : mine.Count == 1 ? mine[0] : null;
        if (employment is null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["employmentId"] = [EmploymentRequired] });
        }

        var type = raise.TypeId is { } t ? await db.Set<CaseType>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == t, cancellationToken).ConfigureAwait(false) : null;
        if (type is null || type.CompanyId != employment.CompanyId || type.Status != "active" || !type.EmployeeMayRaise || !CaseKinds.RaisedByEmployees.Contains(type.Kind))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["typeId"] = [TypeInvalid] });
        }

        // The type's intake takes the case in: the first person who is not a party runs it (R-1191); when everybody of the intake is kept out, a designated auditor of cases (R-3480).
        var owner = await IntakeOwnerAsync(type, employment.CompanyId, employment.Id, raise.RespondentEmploymentId, cancellationToken).ConfigureAwait(false)
            ?? await AuditorOwnerAsync(type, employment.CompanyId, employment.Id, raise.RespondentEmploymentId, cancellationToken).ConfigureAwait(false);
        if (owner is null)
        {
            return PeopleResult.Invalid(NoIntake);
        }

        return await StartCaseAsync(employment.CompanyId, type.Id, employment.Id, raise.RespondentEmploymentId, raise.Summary, "employee", owner.Value, declareOwner: false,
            raisedBy: actor.UserId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The person of the type's intake who takes a new case in (R-1191): the first who is known, not the caller, not a party and (S1.72b, R-1293) not otherwise in
    /// conflict, so a sensitive case never lands with a party's own manager.
    /// </summary>
    internal async Task<Guid?> IntakeOwnerAsync(CaseType type, Guid company, Guid? complainant, Guid? respondent, CancellationToken ct)
    {
        return await FirstFreeAsync(type, CaseTypeRows.Config(type).Routing.Intake, company, complainant, respondent, ct).ConfigureAwait(false);
    }

    /// <summary>The designated auditor who takes a case in when the type has an intake and nobody of it may (R-3480); null for a type without an intake.</summary>
    private async Task<Guid?> AuditorOwnerAsync(CaseType type, Guid company, Guid complainant, Guid? respondent, CancellationToken ct) =>
        CaseTypeRows.Config(type).Routing.Intake.Count == 0 ? null
            : await FirstFreeAsync(type, await roles.HoldersOfPermissionsAsync([CasePermissions.Audit], company, clock.UtcNow, ct).ConfigureAwait(false), company, complainant, respondent, ct).ConfigureAwait(false);

    private async Task<Guid?> FirstFreeAsync(CaseType type, IReadOnlyCollection<Guid> users, Guid company, Guid? complainant, Guid? respondent, CancellationToken ct)
    {
        var probe = new Case { Id = Guid.Empty, CompanyId = company, Confidentiality = type.Confidentiality, ComplainantEmploymentId = complainant, RespondentEmploymentId = respondent };
        var known = await KnownUsersAsync(users, ct).ConfigureAwait(false);
        foreach (var u in users.Where(u => known.Contains(u) && u != actor.UserId))
        {
            if (await conflicts.RefusalAsync(probe, u, ct).ConfigureAwait(false) is null)
            {
                return u;
            }
        }

        return null;
    }

    internal async Task<PeopleResult> StartCaseAsync(Guid company, Guid? typeId, Guid? complainant, Guid? respondent, string? summary, string source, Guid owner, bool declareOwner,
        Guid? raisedBy, CancellationToken ct, Action<Case>? alsoInTransaction = null, DateTimeOffset? at = null)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var type = typeId is { } t ? await db.Set<CaseType>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == t, ct).ConfigureAwait(false) : null;
        if (type is null || type.CompanyId != company || type.Status != "active")
        {
            errors["typeId"] = [TypeInvalid];
        }

        foreach (var (field, party) in new[] { ("complainantEmploymentId", complainant), ("respondentEmploymentId", respondent) })
        {
            if (party is { } p && !await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == p && e.CompanyId == company, ct).ConfigureAwait(false))
            {
                errors[field] = [PartyInvalid];
            }
        }

        if (complainant is not null && complainant == respondent)
        {
            errors["respondentEmploymentId"] = [PartyInvalid];
        }

        var text = summary?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > MaxText)
        {
            errors["summary"] = [SummaryInvalid];
        }

        var partyUsers = await PartyUsersAsync(complainant, respondent, ct).ConfigureAwait(false);
        var probe = new Case { Id = Guid.Empty, CompanyId = company, Confidentiality = type?.Confidentiality ?? CaseLevels.Standard, ComplainantEmploymentId = complainant, RespondentEmploymentId = respondent };
        if (partyUsers.Contains(owner))
        {
            errors["ownerUserId"] = [PartyMember];
        }
        else if (!(await KnownUsersAsync([owner], ct).ConfigureAwait(false)).Contains(owner))
        {
            errors["ownerUserId"] = [OwnerInvalid];
        }
        else if (await conflicts.RefusalAsync(probe, owner, ct).ConfigureAwait(false) is { } conflict)
        {
            errors["ownerUserId"] = [conflict]; // S1.72b (R-1293): a party's own manager never runs a sensitive case
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var config = CaseTypeRows.Config(type!);
        var managers = await conflicts.ManagersOfPartiesAsync(probe, ct).ConfigureAwait(false);
        var intake = config.Routing.Intake.Where(u => u != owner && !partyUsers.Contains(u) && !managers.Contains(u)).ToList();
        var known = await KnownUsersAsync(intake, ct).ConfigureAwait(false);
        intake = [.. intake.Where(known.Contains)];

        // S1.72b (Build item 9, ERL-03): the type's named committee is invited to every new case of the type (each declares before reading); a party, a party's own
        // manager on a sensitive case and the owner are left out.
        var committee = config.Routing.CommitteeUsers.Where(u => u != owner && !partyUsers.Contains(u) && !managers.Contains(u)).ToList();
        var knownCommittee = await KnownUsersAsync(committee, ct).ConfigureAwait(false);
        committee = [.. committee.Where(knownCommittee.Contains)];
        var enc = await keys.GetAsync(ct).ConfigureAwait(false);
        Case? created = null;
        PeopleResult? refusal = null;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await HrmTransactions.BeginAsync(db, ct).ConfigureAwait(false);
            var now = at ?? CaseChain.Micro(clock.UtcNow); // an anonymous report is written at the start of its UTC day (review R-1309, M4)
            var zone = await applier.ZoneAsync(company, ct).ConfigureAwait(false);
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
            var first = config.Stages[0];
            var c = new Case
            {
                Id = Guid.CreateVersion7(now),
                CompanyId = company,
                CaseNo = await numbers.AssignAsync(new NumberRequest(CaseNames.NumberType, company, null, today), tx.GetDbTransaction(), ct).ConfigureAwait(false),
                TypeId = type!.Id,
                Kind = type.Kind,
                Confidentiality = type.Confidentiality,
                Source = source,
                OpenedAt = now,
                OpenedBy = source == "anonymous" ? null : actor.UserId,
                ComplainantEmploymentId = complainant,
                RespondentEmploymentId = respondent,
                Summary = CaseSeal.Seal(enc, text!, CaseNames.SummaryPurpose),
                OwnerUserId = owner,
                Stage = first.Code,
                StageEnteredAt = now,
                StageDueAt = await calendar.DueAtAsync(company, now, first, ct).ConfigureAwait(false),
                NotesCount = 0,
                Status = CaseStatuses.Open,
                CreatedAt = now,
                CreatedBy = actor.UserId,
                UpdatedAt = now,
                UpdatedBy = actor.UserId,
            };
            db.Add(c);
            await db.SaveChangesAsync(ct).ConfigureAwait(false); // the case first: its rows point at it (no navigation orders the inserts)
            db.Add(StageRow(c, null, first.Code, null, c.StageDueAt, now));
            db.Add(await MemberAsync(c, owner, CaseRoles.Owner, now, declareOwner ? now : null, ct).ConfigureAwait(false));
            foreach (var user in intake)
            {
                db.Add(await MemberAsync(c, user, CaseRoles.HrSupport, now, null, ct).ConfigureAwait(false));
            }

            foreach (var user in committee)
            {
                db.Add(await MemberAsync(c, user, CaseRoles.Committee, now, null, ct).ConfigureAwait(false));
            }

            alsoInTransaction?.Invoke(c); // S1.72b: an anonymous report's follow-up row is written with its case or not at all
            if (source != "anonymous")
            {
                CaseEvents.Raise(db, CaseNames.OpenedEvent, c, now, actor.UserId); // ids, number and status only (review L7)
                CaseEvents.Notify(db, CaseNames.AttentionEvent, c, [owner, .. intake, .. committee], now, actor.UserId);
            }

            // An anonymous report raises nothing at once: the daily job hrm.case_anonymous_notices tells the team, so no notice or event carries its time (R-1309, M4).
            try
            {
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }
            catch (DbUpdateException e) when (e.InnerException is PostgresException { ConstraintName: "ck_case_members_party" })
            {
                await tx.RollbackAsync(ct).ConfigureAwait(false);
                refusal = PeopleResult.Fields(new Dictionary<string, string[]> { ["ownerUserId"] = [PartyMember] });
                return;
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            created = c;
        }).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        // The person who raised a grievance sees what they raised, never the team's work (R-1199).
        return raisedBy is not null
            ? new PeopleResult(PeopleOutcome.Created, Body: RaisedBody(created!, type!, config))
            : new PeopleResult(PeopleOutcome.Created, Body: new { id = created!.Id, caseNo = created.CaseNo, status = created.Status, stage = created.Stage, rowVersion = created.RowVersion });
    }

    // ================================================================== the raiser's and the invited member's views

    public async Task<PeopleResult> RaisedAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CasePermissions.Raise, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var rows = await db.Set<Case>().AsNoTracking().Where(c => c.OpenedBy == actor.UserId && c.Source == "employee").OrderByDescending(c => c.OpenedAt).Take(200)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var typeIds = rows.Select(r => r.TypeId).Distinct().ToList();
        var types = await db.Set<CaseType>().AsNoTracking().Where(t => typeIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { items = rows.Select(c => RaisedBody(c, types[c.TypeId], CaseTypeRows.Config(types[c.TypeId]))).ToList() });
    }

    public async Task<PeopleResult> HrPeopleAsync(Guid? employmentId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CasePermissions.Raise, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var mine = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId && Current.Contains(e.Status)).Select(e => new { e.Id, e.CompanyId, e.PersonId }).ToListAsync(cancellationToken).ConfigureAwait(false);
        if ((employmentId is { } chosen ? mine.FirstOrDefault(e => e.Id == chosen) : mine.Count == 1 ? mine[0] : null) is not { } own)
        {
            return employmentId is null ? PeopleResult.Fields(new Dictionary<string, string[]> { ["employmentId"] = [EmploymentRequired] }) : PeopleResult.NotFound; // not one of one's own
        }

        // Everybody who may come to read or run such a case by their work: HR, the designated auditors, and who the types an employee may raise name.
        var users = (await roles.HoldersOfPermissionsAsync([SelfServicePermissions.WorkspaceHr, CasePermissions.Create, CasePermissions.Audit], own.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false)).ToHashSet();
        var types = await db.Set<CaseType>().AsNoTracking().Where(t => t.CompanyId == own.CompanyId && t.Status == "active" && t.EmployeeMayRaise).ToListAsync(cancellationToken).ConfigureAwait(false);
        users.UnionWith(types.SelectMany(t => CaseTypeRows.Config(t).Routing is var r ? r.Intake.Concat(r.CommitteeUsers) : []));
        var people = await (from e in db.Set<Employment>().AsNoTracking()
                            join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                            where e.CompanyId == own.CompanyId && Current.Contains(e.Status) && e.UserRef != null && users.Contains(e.UserRef.Value) && e.PersonId != own.PersonId
                            orderby p.FirstName, p.LastName, e.EmployeeNo
                            select new { e.Id, e.EmployeeNo, p.FirstName, p.LastName }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            items = people.Select(p => new { employmentId = p.Id, employeeNo = p.EmployeeNo, name = string.Join(' ', new[] { p.FirstName, p.LastName }.Where(n => !string.IsNullOrEmpty(n))) }).ToList(),
        });
    }

    private static object RaisedBody(Case c, CaseType type, CaseTypeConfig config) => new
    {
        id = c.Id,
        caseNo = c.CaseNo,
        type = new { id = type.Id, code = type.Code, name = type.NameI18n.RootElement },
        kind = c.Kind,
        status = c.Status,
        stage = new { code = c.Stage, name = config.Stage(c.Stage)?.Name },
        openedAt = c.OpenedAt,
        closedAt = c.ClosedAt,
    };

    public async Task<PeopleResult> InvitationsAsync(CancellationToken cancellationToken)
    {
        var pending = await db.Set<CaseMember>().AsNoTracking().Where(m => m.UserId == actor.UserId && m.RemovedAt == null && m.DeclaredNoConflictAt == null)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var caseIds = pending.Select(p => p.CaseId).Distinct().ToList();
        var cases = await db.Set<Case>().AsNoTracking().Where(c => caseIds.Contains(c.Id) && c.Status != CaseStatuses.Closed && c.Status != CaseStatuses.Withdrawn)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var typeIds = cases.Select(c => c.TypeId).Distinct().ToList();
        var types = await db.Set<CaseType>().AsNoTracking().Where(t => typeIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, cancellationToken).ConfigureAwait(false);
        var items = new List<object>();
        foreach (var c in cases.OrderBy(c => c.OpenedAt))
        {
            var parties = await PartiesAsync(c, cancellationToken).ConfigureAwait(false);
            items.Add(new
            {
                caseId = c.Id,
                caseNo = c.CaseNo,
                type = new { id = c.TypeId, name = types[c.TypeId].NameI18n.RootElement },
                kind = c.Kind,
                confidentiality = c.Confidentiality,
                roles = pending.Where(p => p.CaseId == c.Id).Select(p => p.Role).Order(StringComparer.Ordinal).ToList(),
                parties,
            });

            // The invited member sees who the parties are, so a conflict can be recognised; the summary and the notes stay closed until they declare (R-1193).
            await accessLog.RecordAsync(CaseNames.Resource, c.Id, ["parties"], "view", 1, "conflict_declaration", "case:" + c.Id.ToString("D") + ";as:invited", cancellationToken).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { items });
    }

    public async Task<PeopleResult> DeclareAsync(Guid caseId, CaseDeclaration declaration, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        if (declaration.NoConflict is not { } noConflict)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["noConflict"] = ["errors.data.required"] });
        }

        if (!noConflict && string.IsNullOrWhiteSpace(declaration.Reason))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = ["errors.data.required"] });
        }

        PeopleResult? answer = null;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await HrmTransactions.BeginAsync(db, cancellationToken).ConfigureAwait(false);
            var c = await db.Set<Case>().FromSqlInterpolated($"select * from hrm.cases where id = {caseId} for update").FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            var rows = c is null || c.Status is CaseStatuses.Closed or CaseStatuses.Withdrawn
                ? []
                : await db.Set<CaseMember>().Where(m => m.CaseId == caseId && m.UserId == actor.UserId && m.RemovedAt == null && m.DeclaredNoConflictAt == null)
                    .ToListAsync(cancellationToken).ConfigureAwait(false);
            if (rows.Count == 0)
            {
                answer = PeopleResult.NotFound;
                return;
            }

            if (noConflict && await conflicts.RefusalAsync(c!, actor.UserId, cancellationToken).ConfigureAwait(false) is { } conflict)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                answer = PeopleResult.Invalid(conflict); // S1.72b (R-1293): a party's own manager on a sensitive case declares a conflict instead
                return;
            }

            var now = CaseChain.Micro(clock.UtcNow);
            foreach (var m in rows)
            {
                if (noConflict)
                {
                    m.DeclaredNoConflictAt = now;
                }
                else
                {
                    m.RemovedAt = now;
                    m.RemovedBy = actor.UserId;
                    m.RemovedReason = "declared_conflict: " + declaration.Reason!.Trim();
                }

                EmploymentApplier.Bump(m, now, actor.UserId);
            }

            if (!noConflict)
            {
                // A case always keeps an owner (R-1193, review M2): when the last owner declares a conflict, ownership is offered to the next person of the
                // type's intake, the case's HR support or the HR person who opened it; with nobody, the declaration is refused and the owner stays named.
                if (rows.Any(r => r.Role == CaseRoles.Owner)
                    && !await db.Set<CaseMember>().AnyAsync(m => m.CaseId == caseId && m.Role == CaseRoles.Owner && m.RemovedAt == null && m.UserId != actor.UserId, cancellationToken)
                        .ConfigureAwait(false))
                {
                    if (await NextOwnerAsync(c!, cancellationToken).ConfigureAwait(false) is not { } next)
                    {
                        await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                        answer = PeopleResult.Conflict(LastOwner);
                        return;
                    }

                    db.Add(await MemberAsync(c!, next, CaseRoles.Owner, now, null, cancellationToken).ConfigureAwait(false));
                    CaseEvents.Notify(db, CaseNames.AttentionEvent, c!, [next], now, actor.UserId);
                }

                var owners = await CaseEvents.MembersAsync(db, caseId, [CaseRoles.Owner], cancellationToken).ConfigureAwait(false);
                CaseEvents.Notify(db, CaseNames.AttentionEvent, c!, owners, now, actor.UserId);
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            answer = new PeopleResult(PeopleOutcome.Done, Body: new { caseId, declared = noConflict, roles = rows.Select(r => r.Role).ToList() });
        }).ConfigureAwait(false);
        return answer!;
    }

    /// <summary>
    /// Who takes over a case whose last owner declared a conflict (review M2): the intake of the case's type version, then of the type's active version, then
    /// the case's live HR support members, then the HR person who opened it; never the caller, a party, someone who already declared a conflict on this case, or
    /// a user without a current employment.
    /// </summary>
    private async Task<Guid?> NextOwnerAsync(Case c, CancellationToken ct)
    {
        var type = await db.Set<CaseType>().AsNoTracking().FirstAsync(t => t.Id == c.TypeId, ct).ConfigureAwait(false);
        var active = await db.Set<CaseType>().AsNoTracking().FirstOrDefaultAsync(t => t.CompanyId == type.CompanyId && t.Code == type.Code && t.Status == "active", ct).ConfigureAwait(false);
        var support = await CaseEvents.MembersAsync(db, c.Id, [CaseRoles.HrSupport], ct).ConfigureAwait(false);
        var candidates = CaseTypeRows.Config(type).Routing.Intake
            .Concat(active is null ? [] : CaseTypeRows.Config(active).Routing.Intake)
            .Concat(support)
            .Concat(c.Source == "hr" && c.OpenedBy is { } opener ? [opener] : [])
            .Where(u => u != actor.UserId).Distinct().ToList();
        var parties = await PartyUsersAsync(c.ComplainantEmploymentId, c.RespondentEmploymentId, ct).ConfigureAwait(false);
        var conflicted = (await db.Set<CaseMember>().AsNoTracking().Where(m => m.CaseId == c.Id && m.RemovedReason != null && m.RemovedReason.StartsWith("declared_conflict"))
            .Select(m => m.UserId).ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
        var known = await KnownUsersAsync(candidates, ct).ConfigureAwait(false);
        return candidates.Where(u => !parties.Contains(u) && !conflicted.Contains(u) && known.Contains(u)).Select(u => (Guid?)u).FirstOrDefault();
    }

    // ================================================================== reads

    public async Task<PeopleResult> ListAsync(CaseQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var limit = Math.Clamp(query.Limit ?? 50, 1, 200);
        var offset = Math.Max(query.Offset ?? 0, 0);
        IQueryable<Case> rows;
        if (query.AsLineManager == true)
        {
            // S1.72b (review S1.72 L5): the standard cases whose type lets the complainant's line manager see them, where the caller is that manager today.
            var ids = await LineManagerCasesAsync(cancellationToken).ConfigureAwait(false);
            rows = db.Set<Case>().AsNoTracking().Where(c => ids.Contains(c.Id));
        }
        else if (query.AsAuditor == true)
        {
            if (!await permissions.HasPermissionAsync(CasePermissions.Audit, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden();
            }

            rows = await scope.ApplyAsync(db.Set<Case>().AsNoTracking(), CaseAccess.Scope, "audit", Source, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var live = CaseParties.Live(db, db.Set<CaseMember>().Where(m => m.UserId == actor.UserId));
            rows = db.Set<Case>().AsNoTracking().Where(c => live.Any(m => m.CaseId == c.Id));
        }

        // A party never sees the case through any door (R-1192), whichever of the person's users asks (review M4).
        rows = CaseParties.NotPartyTo(db, rows, actor.UserId);
        if (query.CompanyId is { } company)
        {
            rows = rows.Where(c => c.CompanyId == company);
        }

        if (!string.IsNullOrWhiteSpace(query.Status))
        {
            rows = rows.Where(c => c.Status == query.Status);
        }

        var total = await rows.CountAsync(cancellationToken).ConfigureAwait(false);
        var page = await rows.OrderByDescending(c => c.OpenedAt).ThenBy(c => c.Id).Skip(offset).Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false);
        var typeIds = page.Select(r => r.TypeId).Distinct().ToList();
        var types = await db.Set<CaseType>().AsNoTracking().Where(t => typeIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, cancellationToken).ConfigureAwait(false);

        // The list shows numbers, types, stages and dates only: no summary, party or note, so it needs no access-log row of content.
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            total,
            items = page.Select(c => new
            {
                id = c.Id,
                caseNo = c.CaseNo,
                companyId = c.CompanyId,
                type = new { id = c.TypeId, code = types[c.TypeId].Code, name = types[c.TypeId].NameI18n.RootElement },
                kind = c.Kind,
                confidentiality = c.Confidentiality,
                status = c.Status,
                stage = c.Stage,
                stageDueAt = c.StageDueAt,
                openedAt = c.OpenedAt,
            }).ToList(),
        });
    }

    public async Task<PeopleResult> GetAsync(Guid id, string? purpose, CancellationToken cancellationToken)
    {
        if (await ReadableAsync(id, cancellationToken).ConfigureAwait(false) is not { } access)
        {
            return PeopleResult.NotFound;
        }

        if (PurposeCheck(access, purpose) is { } refusal)
        {
            return refusal;
        }

        var c = access.Case;
        var type = await db.Set<CaseType>().AsNoTracking().FirstAsync(t => t.Id == c.TypeId, cancellationToken).ConfigureAwait(false);
        var config = CaseTypeRows.Config(type);
        var enc = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
        var parties = await PartiesAsync(c, cancellationToken).ConfigureAwait(false);
        await LogReadAsync(access, ["summary", "parties"], 1, purpose, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            id = c.Id,
            caseNo = c.CaseNo,
            companyId = c.CompanyId,
            type = new { id = type.Id, code = type.Code, versionNo = type.VersionNo, name = type.NameI18n.RootElement },
            kind = c.Kind,
            confidentiality = c.Confidentiality,
            source = c.Source,
            status = c.Status,
            stage = new { code = c.Stage, name = config.Stage(c.Stage)?.Name, enteredAt = c.StageEnteredAt, dueAt = c.StageDueAt, overdue = c.StageDueAt is { } due && due <= clock.UtcNow },
            stages = config.Stages.Select(s => new { code = s.Code, name = s.Name, deadlineDays = s.DeadlineDays, deadlineBasis = s.DeadlineBasis, decision = s.Decision, appeal = s.Appeal }).ToList(),
            outcomes = config.Outcomes.Select(o => new { code = o.Code, name = o.Name, action = o.Action }).ToList(),
            secondStep = config.Routing.SecondStep,
            openedAt = c.OpenedAt,
            parties,
            summary = c.PurgedAt is null ? CaseSeal.Open(enc, c.Summary, CaseNames.SummaryPurpose) : null,
            appealStage = config.AppealStage?.Code,
            appealedAt = c.AppealedAt,
            legalHold = c.LegalHoldAt is null ? null : new
            {
                at = c.LegalHoldAt,
                by = c.LegalHoldBy,
                reason = c.LegalHoldReason,

                // S1.72e (R-1683): a lift one person asked for and another must decide (FR-XM-32); without it nobody could see that it waits.
                release = c.HoldReleaseRequestedAt is null ? null : new { at = c.HoldReleaseRequestedAt, by = c.HoldReleaseRequestedBy, reason = c.HoldReleaseReason },
            },
            purgedAt = c.PurgedAt,
            templates = CaseTypeRows.Templates(type),
            ownerUserId = c.OwnerUserId,
            proposedOutcome = c.ProposedOutcome,
            deciderUserId = c.DeciderUserId,
            secondDeciderUserId = c.SecondDeciderUserId,
            workflowInstanceId = c.WorkflowInstanceId,
            outcome = c.Outcome,
            decidedAt = c.DecidedAt,
            closedAt = c.ClosedAt,
            closeReason = c.CloseReason,
            notesCount = c.NotesCount,
            myRoles = access.Roles.Order(StringComparer.Ordinal).ToList(),
            viewAs = access.ViewAs,
            rowVersion = c.RowVersion,
        });
    }

    public async Task<PeopleResult> NotesAsync(Guid id, string? purpose, CancellationToken cancellationToken)
    {
        if (await ReadableAsync(id, cancellationToken).ConfigureAwait(false) is not { } access)
        {
            return PeopleResult.NotFound;
        }

        if (PurposeCheck(access, purpose) is { } refusal)
        {
            return refusal;
        }

        var notes = await db.Set<CaseNote>().AsNoTracking().Where(n => n.CaseId == id).OrderBy(n => n.Seq).ToListAsync(cancellationToken).ConfigureAwait(false);
        var enc = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
        await LogReadAsync(access, ["notes"], notes.Count, purpose, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            items = notes.Select(n => new
            {
                id = n.Id,
                seq = n.Seq,
                kind = n.Kind,
                capturedAt = n.CapturedAt,
                authorUserId = n.AuthorUserId,
                correctsNoteId = n.CorrectsNoteId,
                text = n.PurgedAt is null ? CaseSeal.Open(enc, n.Body, CaseNames.NoteBodyPurpose) : null,
                purged = n.PurgedAt is not null,
                fileIds = CaseNoteRows.FileIds(n),
                hash = Convert.ToHexStringLower(n.Hash),
            }).ToList(),
        });
    }

    public async Task<PeopleResult> MembersAsync(Guid id, string? purpose, CancellationToken cancellationToken)
    {
        if (await ReadableAsync(id, cancellationToken).ConfigureAwait(false) is not { } access)
        {
            return PeopleResult.NotFound;
        }

        if (PurposeCheck(access, purpose) is { } refusal)
        {
            return refusal; // review L1: a designated auditor gives a purpose for the team and the stage log too
        }

        var rows = await db.Set<CaseMember>().AsNoTracking().Where(m => m.CaseId == id).OrderBy(m => m.AddedAt).ThenBy(m => m.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var users = rows.Select(r => r.UserId).Distinct().ToList();
        var people = await (from e in db.Set<Employment>().AsNoTracking()
                            join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                            where e.UserRef != null && users.Contains(e.UserRef.Value) && e.CompanyId == access.Case.CompanyId
                            select new { User = e.UserRef!.Value, e.EmployeeNo, p.FirstName, p.LastName }).ToListAsync(cancellationToken).ConfigureAwait(false);
        await LogReadAsync(access, ["members"], rows.Count, purpose, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            items = rows.Select(m =>
            {
                var who = people.FirstOrDefault(p => p.User == m.UserId);
                return new
                {
                    id = m.Id,
                    userId = m.UserId,
                    employmentId = m.EmploymentId,
                    employeeNo = who?.EmployeeNo,
                    name = who is null ? null : Display(who.FirstName, who.LastName),
                    role = m.Role,
                    addedAt = m.AddedAt,
                    declaredAt = m.DeclaredNoConflictAt,
                    removedAt = m.RemovedAt,
                    removedReason = m.RemovedReason,
                    rowVersion = m.RowVersion,
                };
            }).ToList(),
        });
    }

    public async Task<PeopleResult> StageLogAsync(Guid id, string? purpose, CancellationToken cancellationToken)
    {
        if (await ReadableAsync(id, cancellationToken).ConfigureAwait(false) is not { } access)
        {
            return PeopleResult.NotFound;
        }

        if (PurposeCheck(access, purpose) is { } refusal)
        {
            return refusal; // review L1: a designated auditor gives a purpose for the team and the stage log too
        }

        var rows = await db.Set<CaseStageLog>().AsNoTracking().Where(s => s.CaseId == id).OrderBy(s => s.At).ThenBy(s => s.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        await LogReadAsync(access, ["stage_log"], rows.Count, purpose, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            items = rows.Select(s => new { id = s.Id, from = s.FromStage, to = s.ToStage, at = s.At, byUserId = s.ByUserId, reason = s.Reason, deadlineAt = s.DeadlineAt }).ToList(),
        });
    }

    /// <summary>The cases the caller sees today as a complainant's line manager (at most the 500 newest candidates are checked).</summary>
    private async Task<List<Guid>> LineManagerCasesAsync(CancellationToken ct)
    {
        // Only the cases of the caller's direct reports are candidates (review S1.72 part b L5: no cap that hides older cases); the access check below still decides.
        var today = DateOnly.FromDateTime(clock.UtcNow.UtcDateTime);
        var mine = db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId).Select(e => e.Id);
        var reports = db.Set<EmploymentAssignment>().AsNoTracking()
            .Where(a => a.ManagerEmploymentId != null && mine.Contains(a.ManagerEmploymentId.Value) && a.ValidFrom <= today.AddDays(1) && (a.ValidTo == null || a.ValidTo >= today.AddDays(-1)))
            .Select(a => a.EmploymentId);
        var candidates = await db.Set<Case>().AsNoTracking()
            .Where(c => c.Confidentiality == CaseLevels.Standard && c.ComplainantEmploymentId != null && c.PurgedAt == null && reports.Contains(c.ComplainantEmploymentId.Value))
            .OrderByDescending(c => c.OpenedAt).ToListAsync(ct).ConfigureAwait(false);
        var ids = new List<Guid>();
        foreach (var c in candidates)
        {
            if ((await AccessAsync(c, ct).ConfigureAwait(false)) is { LineManager: true, Party: false })
            {
                ids.Add(c.Id);
            }
        }

        return ids;
    }

    // ================================================================== helpers

    /// <summary>The parties of a case as its members see them: the employment, the employee number and the name (R-1193).</summary>
    private async Task<List<object>> PartiesAsync(Case c, CancellationToken ct)
    {
        var list = new List<object>();
        foreach (var (role, id) in new[] { ("complainant", c.ComplainantEmploymentId), ("respondent", c.RespondentEmploymentId) })
        {
            if (id is not { } employment)
            {
                continue;
            }

            var who = await (from e in db.Set<Employment>().AsNoTracking()
                             join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                             where e.Id == employment
                             select new { e.EmployeeNo, p.FirstName, p.LastName, p.AnonymisedAt }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            list.Add(new { role, employmentId = employment, employeeNo = who?.EmployeeNo, name = who is null ? null : Display(who.FirstName, who.LastName), anonymised = who?.AnonymisedAt is not null });
        }

        return list;
    }

    private static string Display(string first, string? last) => string.IsNullOrWhiteSpace(last) ? first : first + " " + last;

    /// <summary>The users of the case's parties: every user linked to an employment of the complainant's or respondent's person (review M4).</summary>
    private Task<HashSet<Guid>> PartyUsersAsync(Guid? complainant, Guid? respondent, CancellationToken ct) =>
        CaseParties.UsersAsync(db, complainant, respondent, ct);

    /// <summary>The users HR knows (a linked user of a current employment of any company): a case's team is made of them (R-1193).</summary>
    private async Task<HashSet<Guid>> KnownUsersAsync(IReadOnlyCollection<Guid> users, CancellationToken ct) =>
        users.Count == 0
            ? []
            : (await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef != null && users.Contains(e.UserRef.Value) && Current.Contains(e.Status)).Select(e => e.UserRef!.Value)
                .Distinct().ToListAsync(ct).ConfigureAwait(false)).ToHashSet();

    private async Task<CaseMember> MemberAsync(Case c, Guid user, string role, DateTimeOffset now, DateTimeOffset? declared, CancellationToken ct)
    {
        var employment = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == user && e.CompanyId == c.CompanyId)
            .OrderBy(e => Current.Contains(e.Status) ? 0 : 1).Select(e => (Guid?)e.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return new CaseMember
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = c.CompanyId,
            CaseId = c.Id,
            UserId = user,
            EmploymentId = employment,
            Role = role,
            AddedBy = actor.UserId,
            AddedAt = now,
            DeclaredNoConflictAt = declared,
            CreatedAt = now,
            CreatedBy = actor.UserId,
            UpdatedAt = now,
            UpdatedBy = actor.UserId,
        };
    }

    private CaseStageLog StageRow(Case c, string? from, string to, string? reason, DateTimeOffset? deadline, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now),
        CompanyId = c.CompanyId,
        CaseId = c.Id,
        FromStage = from,
        ToStage = to,
        At = now,
        ByUserId = actor.UserId,
        Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(),
        DeadlineAt = deadline,
        CreatedAt = now,
        CreatedBy = actor.UserId,
    };
}
