using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Recruitment;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using JobApplication = Erp.Hrm.Domain.Generated.Application;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>
/// Assessment results of an application (slice S1.66b Build item 13; FR-HRM-REC-08): a typed score or summary, a result file attached through the attachment API (owner type
/// <c>hrm.assessments</c>), or a result an assessment provider's connector pushes with an API key of scope <c>hrm.assessments.push</c>. A result may make the stage's
/// automatic rejection rule fire where the pipeline switched that on (the rule is written to the history). The connector names the application by its id only.
/// </summary>
internal sealed class AssessmentService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IRecordFiles files,
    ApplicationFlow flow) : IAssessmentService
{
    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> ListAsync(Guid applicationId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.AssessmentsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var application = await db.Set<JobApplication>().AsNoTracking().FirstOrDefaultAsync(a => a.Id == applicationId, cancellationToken).ConfigureAwait(false);
        if (application is null || !await scope.AllowsActionAsync(application, ApplicationAccess.Scope, RecruitmentPermissions.AssessmentsRead, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (await OwnApplications.RefusalAsync(db, application.PostingId, actor.UserId, cancellationToken).ConfigureAwait(false) is { } applied)
        {
            return applied;
        }

        var rows = await db.Set<Assessment>().AsNoTracking().Where(a => a.ApplicationId == applicationId).OrderByDescending(a => a.ReceivedAt).ToListAsync(cancellationToken).ConfigureAwait(false);
        var items = new List<JsonObject>();
        foreach (var r in rows)
        {
            var stored = await files.CurrentDetailsAsync(RecruitmentNames.AssessmentOwnerType, r.Id, null, cancellationToken).ConfigureAwait(false);
            items.Add(new JsonObject
            {
                ["id"] = r.Id,
                ["stageId"] = r.StageId,
                ["kind"] = r.Kind,
                ["provider"] = r.Provider,
                ["score"] = r.Score,
                ["maxScore"] = r.MaxScore,
                ["summary"] = r.Summary,
                ["source"] = r.Source,
                ["receivedAt"] = r.ReceivedAt,
                ["files"] = new JsonArray([.. stored.Select(f => (JsonNode)new JsonObject { ["id"] = f.Id, ["fileName"] = f.FileName, ["status"] = f.Status, ["sizeBytes"] = f.SizeBytes })]),
            });
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { items });
    }

    public async Task<PeopleResult> AddAsync(Guid applicationId, AssessmentWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.AssessmentsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        return await StoreAsync(applicationId, write.StageId, write.Kind, write.Provider, write.Score, write.MaxScore, write.Summary, connector: false, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> PushAsync(AssessmentPush push, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(push);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.AssessmentsPush, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (push.ApplicationId is not { } application)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["applicationId"] = [RecruitmentErrors.Required] });
        }

        return await StoreAsync(application, null, push.Kind, push.Provider, push.Score, push.MaxScore, push.Summary, connector: true, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PeopleResult> StoreAsync(Guid applicationId, Guid? stageId, string? kind, string? provider, decimal? score, decimal? maxScore, string? summary, bool connector, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (!PipelineRules.ValidCode(kind))
        {
            errors["kind"] = [string.IsNullOrEmpty(kind) ? RecruitmentErrors.Required : RecruitmentErrors.Invalid];
        }

        provider = provider?.Trim();
        if (provider is { Length: > 100 } || (provider ?? string.Empty).Any(char.IsControl))
        {
            errors["provider"] = [RecruitmentErrors.Invalid];
        }

        summary = summary?.Trim();
        if (summary is { Length: > 2000 })
        {
            errors["summary"] = [RecruitmentErrors.TooLong];
        }

        if ((score is not null && (score < 0 || maxScore is null || maxScore <= 0 || score > maxScore)) || (score is null && maxScore is not null))
        {
            errors["score"] = [PipelineErrors.AssessmentInvalid];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.applications where id = {applicationId} for update", ct).ConfigureAwait(false);
            var application = await db.Set<JobApplication>().FirstOrDefaultAsync(a => a.Id == applicationId, ct).ConfigureAwait(false);
            if (application is null || !(connector
                ? await scope.HoldsForAsync(application, RecruitmentPermissions.AssessmentsPush, Source, ct).ConfigureAwait(false) // the connector reads nothing
                : await scope.WorksOnAsync(application, RecruitmentPermissions.AssessmentsManage, Source, ct).ConfigureAwait(false)))
            {
                return PeopleResult.NotFound;
            }

            if (await OwnApplications.RefusalAsync(db, application.PostingId, actor.UserId, ct).ConfigureAwait(false) is { } applied)
            {
                return applied;
            }

            if (application.Status != RecruitmentCodes.Active)
            {
                return PeopleResult.Conflict(RecruitmentErrors.NotActive);
            }

            var posting = await db.Set<JobPosting>().AsNoTracking().FirstAsync(p => p.Id == application.PostingId, ct).ConfigureAwait(false);
            var (_, stages) = await flow.PipelineOfAsync(posting, ct).ConfigureAwait(false);
            if (stageId is { } wanted && stages.All(s => s.Id != wanted))
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["stageId"] = [PipelineErrors.StageUnknown] });
            }

            var now = clock.UtcNow;
            var row = new Assessment
            {
                Id = Guid.CreateVersion7(now),
                ApplicationId = applicationId,
                StageId = stageId ?? PipelineRules.Effective(ApplicationFlow.Rules(stages), application.StageId)?.Id,
                Kind = kind!,
                Provider = string.IsNullOrEmpty(provider) ? null : provider,
                Score = score,
                MaxScore = maxScore,
                Summary = string.IsNullOrEmpty(summary) ? null : summary,
                Source = connector ? "connector" : score is null && string.IsNullOrEmpty(summary) ? "upload" : "typed",
                ReceivedAt = now,
                CreatedAt = now,
                CreatedBy = actor.UserId,
                UpdatedAt = now,
                UpdatedBy = actor.UserId,
                RowVersion = 1,
            };
            db.Add(row);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            var rejected = await flow.AutoRejectAsync(application, ct).ConfigureAwait(false);
            if (rejected)
            {
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }

            return new PeopleResult(PeopleOutcome.Created, Body: new { id = row.Id, source = row.Source, autoRejected = rejected });
        }, null, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Reference and background checks (slice S1.66b Build item 14; FR-HRM-REC-09): tracking only, no vendor. A check is made only on the candidate's consent of kind
/// <c>reference_check</c> (recorded by a recruiter against what the candidate agreed, or given on the careers page later); the database refuses a check without a given and
/// not withdrawn consent of the candidate of its application. The person asked is sealed with the customer's key and shown only through the logged reveal; the result is
/// class restricted and read only by those with the result permission.
/// </summary>
internal sealed class ReferenceCheckService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    IFieldEncryptorProvider encryptors,
    ISettings settings,
    CandidateRetention retention) : IReferenceCheckService
{
    public const string ContactPurpose = "hrm.reference_checks.subject_contact";
    private static readonly string[] Open = ["requested", "in_progress"];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> ListAsync(Guid applicationId, CancellationToken cancellationToken)
    {
        var manage = await permissions.HasPermissionAsync(RecruitmentPermissions.ReferenceChecksManage, cancellationToken).ConfigureAwait(false);
        var results = await permissions.HasPermissionAsync(RecruitmentPermissions.ReferenceChecksReadResult, cancellationToken).ConfigureAwait(false);
        if (!manage && !results)
        {
            return PeopleResult.Forbidden();
        }

        var application = await db.Set<JobApplication>().AsNoTracking().FirstOrDefaultAsync(a => a.Id == applicationId, cancellationToken).ConfigureAwait(false);
        manage = manage && application is not null && await scope.AllowsActionAsync(application, ApplicationAccess.Scope, RecruitmentPermissions.ReferenceChecksManage, Source, cancellationToken).ConfigureAwait(false);
        results = results && application is not null && await scope.AllowsActionAsync(application, ApplicationAccess.Scope, RecruitmentPermissions.ReferenceChecksReadResult, Source, cancellationToken).ConfigureAwait(false);
        if (application is null || (!manage && !results)) // each right for this application (S1.84c, R-2600)
        {
            return PeopleResult.NotFound;
        }

        if (await OwnApplications.RefusalAsync(db, application.PostingId, actor.UserId, cancellationToken).ConfigureAwait(false) is { } applied)
        {
            return applied;
        }

        var rows = await db.Set<ReferenceCheck>().AsNoTracking().Where(c => c.ApplicationId == applicationId).OrderByDescending(c => c.RequestedAt).ToListAsync(cancellationToken).ConfigureAwait(false);
        var consent = await LatestConsentAsync(application.CandidateId, cancellationToken).ConfigureAwait(false);
        // The decision counts for the person, what somebody noted about it only where its application may be read (R-3160).
        var noted = consent?.ApplicationId is not { } about || about == applicationId
            || (await db.Set<JobApplication>().AsNoTracking().FirstOrDefaultAsync(a => a.Id == about, cancellationToken).ConfigureAwait(false) is { } its
                && await scope.AllowsAsync(its, ApplicationAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false));
        var items = new List<JsonObject>();
        var shownAny = false;
        if (rows.Count > 0)
        {
            var plan = await fields.PlanAsync(ReferenceCheckAccess.Fields, ReferenceCheckAccess.Scope, "read_result", Source, cancellationToken).ConfigureAwait(false);
            var maps = results ? await plan.ResolveAsync(rows, Source, cancellationToken).ConfigureAwait(false) : null;
            for (var i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                var node = new JsonObject { ["id"] = r.Id, ["kind"] = r.Kind, ["status"] = r.Status, ["consentId"] = r.ConsentId, ["requestedAt"] = r.RequestedAt, ["completedAt"] = r.CompletedAt, ["rowVersion"] = r.RowVersion };
                if (maps is not null)
                {
                    var shaped = FieldShaping.Shape(new JsonObject { ["resultSummary"] = r.ResultSummary }, ReferenceCheckAccess.Fields, maps[i]);
                    node["resultSummary"] = shaped["resultSummary"]?.DeepClone();
                    shownAny |= FieldShaping.SensitiveShown([shaped], ReferenceCheckAccess.Fields, [maps[i]]).Count > 0 && r.ResultSummary is not null;
                }

                items.Add(node);
            }
        }

        if (shownAny)
        {
            await accessLog.RecordAsync(ReferenceCheckAccess.Fields.Resource, applicationId, ["result_summary"], "view", items.Count, cancellationToken).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            consent = consent is null ? null : new { id = consent.Id, action = consent.Action, givenAt = consent.GivenAt, channel = consent.Channel, note = noted ? consent.Note : null },
            items,
        });
    }

    /// <summary>The candidate's latest decision about reference checks. Rows merged with the candidate count as the same person, as in the talent pools (R-936, R-3162).</summary>
    private async Task<CandidateConsent?> LatestConsentAsync(Guid candidateId, CancellationToken ct)
    {
        var group = await retention.GroupAsync(candidateId, ct).ConfigureAwait(false);
        return await db.Set<CandidateConsent>().AsNoTracking().Where(c => group.Contains(c.CandidateId) && c.Kind == "reference_check")
            .OrderByDescending(c => c.GivenAt).ThenByDescending(c => c.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }

    public async Task<PeopleResult> RecordConsentAsync(Guid applicationId, ConsentRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.ReferenceChecksManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var action = record.Action ?? RecruitmentCodes.Given;
        var note = record.Note?.Trim();
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (action is not (RecruitmentCodes.Given or RecruitmentCodes.WithdrawnAction))
        {
            errors["action"] = [RecruitmentErrors.Invalid];
        }

        if (string.IsNullOrEmpty(note) || note.Length > 500)
        {
            errors["note"] = [string.IsNullOrEmpty(note) ? RecruitmentErrors.Required : RecruitmentErrors.TooLong];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.applications where id = {applicationId} for update", cancellationToken).ConfigureAwait(false);
            var application = await db.Set<JobApplication>().FirstOrDefaultAsync(a => a.Id == applicationId, cancellationToken).ConfigureAwait(false);
            if (application is null || !await scope.WorksOnAsync(application, RecruitmentPermissions.ReferenceChecksManage, Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }

            if (await OwnApplications.RefusalAsync(db, application.PostingId, actor.UserId, cancellationToken).ConfigureAwait(false) is { } applied)
            {
                return applied;
            }

            var now = clock.UtcNow;
            var notice = (await settings.GetAsync(HrmSettingKeys.HrmRecPrivacyNoticeVersion, new SettingContext(application.CompanyId, null), cancellationToken).ConfigureAwait(false)).Value;
            var row = new CandidateConsent
            {
                Id = Guid.CreateVersion7(now),
                CandidateId = application.CandidateId,
                Kind = "reference_check",
                Action = action,
                NoticeVersion = notice.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(notice.GetString()) ? notice.GetString()! : "recorded",
                ApplicationId = applicationId,
                GivenAt = now,
                Channel = "recruiter",
                Note = note,
                CreatedAt = now,
                CreatedBy = actor.UserId,
            };
            db.Add(row);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: new { id = row.Id, action = row.Action, givenAt = row.GivenAt });
        }, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> CreateAsync(Guid applicationId, CheckWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.ReferenceChecksManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (write.Kind is not ("reference" or "background"))
        {
            errors["kind"] = [RecruitmentErrors.Invalid];
        }

        var contact = write.Contact;
        if (contact?.Name is not { } name || string.IsNullOrWhiteSpace(name) || name.Length > 100 || (contact.Relationship?.Length ?? 0) > 100 || (contact.Email?.Length ?? 0) > 320 || (contact.Phone?.Length ?? 0) > 40
            || (contact.Email is { Length: > 0 } email && RecruitmentRules.NormalizeEmail(email) is null))
        {
            errors["contact"] = [RecruitmentErrors.Invalid];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.applications where id = {applicationId} for update", cancellationToken).ConfigureAwait(false);
            var application = await db.Set<JobApplication>().FirstOrDefaultAsync(a => a.Id == applicationId, cancellationToken).ConfigureAwait(false);
            if (application is null || !await scope.WorksOnAsync(application, RecruitmentPermissions.ReferenceChecksManage, Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }

            if (await OwnApplications.RefusalAsync(db, application.PostingId, actor.UserId, cancellationToken).ConfigureAwait(false) is { } applied)
            {
                return applied;
            }

            // The latest decision counts whichever consent the caller names (R-3162); the named one must be the candidate's (the database looks at that).
            var latest = await LatestConsentAsync(application.CandidateId, cancellationToken).ConfigureAwait(false);
            var consentId = latest is { Action: RecruitmentCodes.Given } ? write.ConsentId ?? latest.Id : (Guid?)null;
            if (consentId is null)
            {
                return PeopleResult.Conflict(PipelineErrors.ConsentMissing); // the database refuses it as well (ck_reference_checks_rules)
            }

            var now = clock.UtcNow;
            var enc = await encryptors.GetAsync(cancellationToken).ConfigureAwait(false);
            var json = JsonSerializer.Serialize(new { name = contact!.Name!.Trim(), relationship = contact.Relationship?.Trim(), email = contact.Email?.Trim(), phone = contact.Phone?.Trim() }, RecruitmentSupport.Web);
            var row = new ReferenceCheck
            {
                Id = Guid.CreateVersion7(now),
                ApplicationId = applicationId,
                CandidateId = application.CandidateId,
                Kind = write.Kind!,
                SubjectContact = enc.Encrypt(Encoding.UTF8.GetBytes(json), ContactPurpose),
                ConsentId = consentId.Value,
                Status = "requested",
                RequestedAt = now,
                CreatedAt = now,
                CreatedBy = actor.UserId,
                UpdatedAt = now,
                UpdatedBy = actor.UserId,
                RowVersion = 1,
            };
            db.Add(row);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: new { id = row.Id, status = row.Status, rowVersion = row.RowVersion });
        }, pg => pg.ConstraintName == "ck_reference_checks_rules" ? PeopleResult.Conflict(PipelineErrors.ConsentMissing) : null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> UpdateAsync(Guid id, CheckUpdate update, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.ReferenceChecksManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var result = update.Result?.Trim();
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (update.Status is not ("in_progress" or "completed" or "failed" or "cancelled") || update.RowVersion is null)
        {
            errors["status"] = [RecruitmentErrors.Invalid];
        }

        if (result is { Length: > 4000 } || (update.Status is "completed" && string.IsNullOrEmpty(result)))
        {
            errors["result"] = [string.IsNullOrEmpty(result) ? RecruitmentErrors.Required : RecruitmentErrors.TooLong];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.reference_checks where id = {id} for update", cancellationToken).ConfigureAwait(false);
            var row = await db.Set<ReferenceCheck>().FirstOrDefaultAsync(c => c.Id == id, cancellationToken).ConfigureAwait(false);
            var application = row is null ? null : await db.Set<JobApplication>().FirstOrDefaultAsync(a => a.Id == row.ApplicationId, cancellationToken).ConfigureAwait(false);
            if (row is null || application is null || !await scope.WorksOnAsync(application, RecruitmentPermissions.ReferenceChecksManage, Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }

            if (await OwnApplications.RefusalAsync(db, application.PostingId, actor.UserId, cancellationToken).ConfigureAwait(false) is { } applied)
            {
                return applied;
            }

            if (row.RowVersion != update.RowVersion)
            {
                return PeopleResult.Conflict(PersonServiceKeys.Concurrency);
            }

            if (!Open.Contains(row.Status) || (row.Status == "in_progress" && update.Status == "in_progress"))
            {
                return PeopleResult.Conflict(PipelineErrors.CheckFinal);
            }

            var now = clock.UtcNow;
            row.Status = update.Status!;
            if (!string.IsNullOrEmpty(result))
            {
                row.ResultSummary = result;
            }

            if (update.Status is "completed" or "failed" or "cancelled")
            {
                row.CompletedAt = now;
            }

            EmploymentApplier.Bump(row, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { id = row.Id, status = row.Status, rowVersion = row.RowVersion });
        }, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> RevealContactAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.ReferenceChecksManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<ReferenceCheck>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, cancellationToken).ConfigureAwait(false);
        var application = row is null ? null : await db.Set<JobApplication>().AsNoTracking().FirstOrDefaultAsync(a => a.Id == row.ApplicationId, cancellationToken).ConfigureAwait(false);
        if (row is null || application is null || !await scope.WorksOnAsync(application, RecruitmentPermissions.ReferenceChecksManage, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (await OwnApplications.RefusalAsync(db, application.PostingId, actor.UserId, cancellationToken).ConfigureAwait(false) is { } applied)
        {
            return applied;
        }

        JsonNode? contact = null;
        if (row.SubjectContact is { } sealedValue)
        {
            var enc = await encryptors.GetAsync(cancellationToken).ConfigureAwait(false);
            contact = JsonNode.Parse(Encoding.UTF8.GetString(enc.Decrypt(sealedValue, ContactPurpose)));
        }

        await accessLog.RecordAsync(ReferenceCheckAccess.Fields.Resource, row.Id, ["subject_contact"], "view", 1, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { id, contact });
    }
}

/// <summary>Files attached to an assessment (owner type <c>hrm.assessments</c>): read by those who read assessments in scope and manage them or have a role that shows their personal fields (S1.84a, R-2280), added by those who manage them; sensitive.</summary>
internal sealed class AssessmentFileOwner(HrmDbContext db, ICurrentActor actor, IPermissionChecker permissions, IDataScopeFilter scope, IFieldAccess fields) : IAttachmentOwner
{
    public string OwnerType => RecruitmentNames.AssessmentOwnerType;

    public async Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var row = await db.Set<Assessment>().AsNoTracking().FirstOrDefaultAsync(a => a.Id == ownerId, cancellationToken).ConfigureAwait(false);
        var application = row is null ? null : await db.Set<JobApplication>().AsNoTracking().FirstOrDefaultAsync(a => a.Id == row.ApplicationId, cancellationToken).ConfigureAwait(false);
        if (row is null || application is null)
        {
            return null;
        }

        if (await OwnApplications.OnPostingAsync(db, application.PostingId, actor.UserId, cancellationToken).ConfigureAwait(false))
        {
            return new AttachmentOwnerAccess(application.CompanyId, false, false, false); // R-3959
        }

        var source = new DbContextScopeSource(db);
        var read = await permissions.HasPermissionAsync(RecruitmentPermissions.AssessmentsRead, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsActionAsync(application, ApplicationAccess.Scope, RecruitmentPermissions.AssessmentsRead, source, cancellationToken).ConfigureAwait(false);
        var write = read && await permissions.HasPermissionAsync(RecruitmentPermissions.AssessmentsManage, cancellationToken).ConfigureAwait(false)
            && await scope.WorksOnAsync(application, RecruitmentPermissions.AssessmentsManage, source, cancellationToken).ConfigureAwait(false);
        var shown = read && (write || await Documents.RecordFileRules.ShownAsync(fields, Documents.RecordFileRules.Assessments, ApplicationAccess.Scope, "read", application, cancellationToken).ConfigureAwait(false));
        return new AttachmentOwnerAccess(application.CompanyId, shown, write, true);
    }
}

/// <summary>Files attached to a reference or background check (owner type <c>hrm.reference_checks</c>): read only with the result permission through a role that shows restricted fields of a check (S1.84a, R-2280), added by those who manage checks; sensitive.</summary>
internal sealed class ReferenceCheckFileOwner(HrmDbContext db, ICurrentActor actor, IPermissionChecker permissions, IDataScopeFilter scope, IFieldAccess fields) : IAttachmentOwner
{
    public string OwnerType => RecruitmentNames.ReferenceOwnerType;

    public async Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var row = await db.Set<ReferenceCheck>().AsNoTracking().FirstOrDefaultAsync(a => a.Id == ownerId, cancellationToken).ConfigureAwait(false);
        var application = row is null ? null : await db.Set<JobApplication>().AsNoTracking().FirstOrDefaultAsync(a => a.Id == row.ApplicationId, cancellationToken).ConfigureAwait(false);
        if (row is null || application is null)
        {
            return null;
        }

        if (await OwnApplications.OnPostingAsync(db, application.PostingId, actor.UserId, cancellationToken).ConfigureAwait(false))
        {
            return new AttachmentOwnerAccess(application.CompanyId, false, false, false); // R-3959
        }

        var source = new DbContextScopeSource(db);
        var inScope = await scope.AllowsAsync(application, ApplicationAccess.Scope, "manage", source, cancellationToken).ConfigureAwait(false);
        var read = inScope && await permissions.HasPermissionAsync(RecruitmentPermissions.ReferenceChecksReadResult, cancellationToken).ConfigureAwait(false)
            && await scope.HoldsForAsync(application, RecruitmentPermissions.ReferenceChecksReadResult, source, cancellationToken).ConfigureAwait(false)
            && await Documents.RecordFileRules.ShownAsync(fields, Documents.RecordFileRules.ReferenceChecks, ApplicationAccess.Scope, "read_result", application, cancellationToken).ConfigureAwait(false);
        var write = inScope && await permissions.HasPermissionAsync(RecruitmentPermissions.ReferenceChecksManage, cancellationToken).ConfigureAwait(false)
            && await scope.HoldsForAsync(application, RecruitmentPermissions.ReferenceChecksManage, source, cancellationToken).ConfigureAwait(false);
        return new AttachmentOwnerAccess(application.CompanyId, read, write, true);
    }
}
