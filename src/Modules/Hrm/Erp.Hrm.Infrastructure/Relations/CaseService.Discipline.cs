using System.Text.Json;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Kernel.Contracts.Documents;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Erp.Hrm.Infrastructure.Relations;

/// <summary>
/// The disciplinary process of a case (slice S1.72b Build item 8; FR-HRM-ERL-02, FR-XM-05; R-1290 to R-1309): notices to a party (owners only), replies received and
/// hearing records, each a note of the case's chain; documents made from the type's templates (S1.24b template facility, entity <c>hrm.case_notes</c>, English and Urdu),
/// put on the case's legal hold; one appeal that reopens a decided case in the type's appeal stage for deciders of its own; the disciplinary actions a decided outcome
/// proposes, which the owner starts in the existing HR flows or dismisses (never applied here); the case's legal hold; and the team's messages to an anonymous reporter.
/// </summary>
internal sealed partial class CaseService
{
    public const string RecordKindInvalid = "errors.hrm.case.record_kind_invalid";
    public const string RecordPartyInvalid = "errors.hrm.case.record_party_invalid";
    public const string HearingInvalid = "errors.hrm.case.hearing_invalid";
    public const string TemplateInvalid = "errors.hrm.case.template_invalid";
    public const string TemplateMissing = "errors.hrm.case.template_missing";
    public const string LanguageInvalid = "errors.hrm.case.language_invalid";
    public const string NoteNotDocumentable = "errors.hrm.case.note_not_documentable";
    public const string NoAppealStage = "errors.hrm.case.no_appeal_stage";
    public const string AlreadyAppealed = "errors.hrm.case.already_appealed";
    public const string ActionResolved = "errors.hrm.case.action_resolved";
    public const string ActionInvalid = "errors.hrm.case.action_invalid";
    public const string ActionRefInvalid = "errors.hrm.case.action_ref_invalid";
    public const string HoldUnchanged = "errors.hrm.case.hold_unchanged";
    public const string HoldReleaseOwn = "errors.hrm.case.hold_release_own";
    public const string Purged = "errors.hrm.case.purged";
    public const string NotAnonymous = "errors.hrm.case.not_anonymous";

    /// <summary>The longest place of a hearing, or note on a resolved action.</summary>
    public const int MaxShort = 2000;

    private static readonly string[] Languages = ["en", "ur"];

    // ================================================================== notices, replies and hearings

    public async Task<PeopleResult> AddRecordAsync(Guid id, CaseRecordWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var kind = write.Kind;
        if (kind is null || !CaseNoteKinds.Records.Contains(kind))
        {
            errors["kind"] = [RecordKindInvalid];
        }

        var text = write.Text?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > MaxText)
        {
            errors["text"] = [TextInvalid];
        }

        if (kind == CaseNoteKinds.Notice && write.To is not ("respondent" or "complainant"))
        {
            errors["to"] = [RecordPartyInvalid];
        }

        if (kind == CaseNoteKinds.Reply && write.From is not ("respondent" or "complainant"))
        {
            errors["from"] = [RecordPartyInvalid];
        }

        if (kind == CaseNoteKinds.Hearing && (write.HeldAt is null || write.Place is { Length: > MaxShort }))
        {
            errors["heldAt"] = [HearingInvalid];
        }

        var language = write.Language ?? "en";
        if (write.Template is not null && (kind == CaseNoteKinds.Reply || !Languages.Contains(language)))
        {
            errors[kind == CaseNoteKinds.Reply ? "template" : "language"] = [kind == CaseNoteKinds.Reply ? TemplateInvalid : LanguageInvalid];
        }

        var fileIds = (write.FileIds ?? []).Distinct().ToList();
        if (fileIds.Count > MaxFiles)
        {
            errors["fileIds"] = [FilesInvalid];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        Guid? noteId = null;
        Case? opened = null;
        var answer = await InCaseAsync(id, async (access, tx, ct) =>
        {
            if (!access.MayWrite)
            {
                return PeopleResult.Forbidden(ReadOnly);
            }

            if (kind == CaseNoteKinds.Notice && !access.IsOwner)
            {
                return PeopleResult.Forbidden(OwnerOnly); // a notice speaks for the case: the owner issues it
            }

            var c = access.Case;
            if (!CaseStatuses.Working.Contains(c.Status))
            {
                return PeopleResult.Invalid(NotOpen);
            }

            var party = kind == CaseNoteKinds.Notice ? write.To : kind == CaseNoteKinds.Reply ? write.From : null;
            if ((party is "respondent" && c.RespondentEmploymentId is null) || (party is "complainant" && c.ComplainantEmploymentId is null))
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { [kind == CaseNoteKinds.Notice ? "to" : "from"] = [RecordPartyInvalid] });
            }

            var type = await db.Set<CaseType>().AsNoTracking().FirstAsync(t => t.Id == c.TypeId, ct).ConfigureAwait(false);
            if (write.Template is { } code && !CaseTemplates.Names(CaseTypeRows.Templates(type), code))
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["template"] = [TemplateInvalid] });
            }

            if (await CheckFilesAsync(c, fileIds, tx, ct).ConfigureAwait(false) is { } refusal)
            {
                return refusal;
            }

            // A notice's reply date counts the stage's days from the notice itself, not from when the stage began (review S1.72 part b L3; the days are the type's
            // parameter, AS-4); a stage without days gives no date.
            var replyDue = kind == CaseNoteKinds.Notice && CaseTypeRows.Config(type).Stage(c.Stage) is { } current
                ? await calendar.DueAtAsync(c.CompanyId, clock.UtcNow, current, ct).ConfigureAwait(false)
                : null;
            var body = JsonSerializer.Serialize(new
            {
                to = kind == CaseNoteKinds.Notice ? write.To : null,
                from = kind == CaseNoteKinds.Reply ? write.From : null,
                text,
                heldAt = kind == CaseNoteKinds.Hearing ? write.HeldAt : null,
                place = kind == CaseNoteKinds.Hearing ? write.Place?.Trim() : null,
                replyDueAt = replyDue,
                stage = c.Stage,
            }, JsonSerializerOptions.Web);
            var enc = await keys.GetAsync(ct).ConfigureAwait(false);
            var now = CaseChain.Micro(clock.UtcNow);
            var note = await CaseNoteRows.AppendAsync(db, c, kind!, body, actor.UserId, null, fileIds, enc, now, ct).ConfigureAwait(false);
            var others = await CaseEvents.MembersAsync(db, c.Id, CaseRoles.Notified, ct).ConfigureAwait(false);
            CaseEvents.Notify(db, CaseNames.AttentionEvent, c, others, now, actor.UserId);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            noteId = note.Id;
            opened = c;
            return new PeopleResult(PeopleOutcome.Created, Body: new { id = note.Id, seq = note.Seq, kind = note.Kind, capturedAt = note.CapturedAt, hash = Convert.ToHexStringLower(note.Hash) });
        }, cancellationToken).ConfigureAwait(false);

        if (answer.Outcome != PeopleOutcome.Created)
        {
            return answer;
        }

        if (write.Template is not { } template || noteId is not { } made)
        {
            return new PeopleResult(PeopleOutcome.Created, Body: new { note = answer.Body, document = (object?)null, documentError = (string?)null }); // one shape with or without a document
        }

        // The document is made after the note is in the chain (its text is what the template prints); a failure leaves the note and says why, and the owner may
        // make the document again through POST .../notes/{noteId}/documents.
        var document = await MakeDocumentAsync(opened!, made, template, language, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Created, Body: new { note = answer.Body, document = document.Outcome == PeopleOutcome.Created ? document.Body : null, documentError = document.Outcome == PeopleOutcome.Created ? null : document.Error });
    }

    public async Task<PeopleResult> DocumentAsync(Guid id, Guid noteId, CaseDocumentWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        var language = write.Language ?? "en";
        if (string.IsNullOrWhiteSpace(write.Template) || !Languages.Contains(language))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { [string.IsNullOrWhiteSpace(write.Template) ? "template" : "language"] = [string.IsNullOrWhiteSpace(write.Template) ? TemplateInvalid : LanguageInvalid] });
        }

        if (await ReadableAsync(id, cancellationToken).ConfigureAwait(false) is not { } access)
        {
            return PeopleResult.NotFound;
        }

        if (!access.IsOwner)
        {
            return PeopleResult.Forbidden(OwnerOnly);
        }

        var c = access.Case;
        if (c.PurgedAt is not null)
        {
            return PeopleResult.Invalid(Purged);
        }

        var note = await db.Set<CaseNote>().AsNoTracking().FirstOrDefaultAsync(n => n.Id == noteId && n.CaseId == c.Id, cancellationToken).ConfigureAwait(false);
        if (note is null)
        {
            return PeopleResult.NotFound;
        }

        if (!CaseNoteRows.Printable(note, await keys.GetAsync(cancellationToken).ConfigureAwait(false)))
        {
            return PeopleResult.Invalid(NoteNotDocumentable); // a decision note prints only when it was approved (review S1.72 part b M1)
        }

        var type = await db.Set<CaseType>().AsNoTracking().FirstAsync(t => t.Id == c.TypeId, cancellationToken).ConfigureAwait(false);
        return !CaseTemplates.Names(CaseTypeRows.Templates(type), write.Template)
            ? PeopleResult.Fields(new Dictionary<string, string[]> { ["template"] = [TemplateInvalid] })
            : await MakeDocumentAsync(c, noteId, write.Template, language, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Makes the PDF of a note from the company's (or the shared) template of that code and language (S1.24b facility; the provider <see cref="CaseNoteTemplateData"/>
    /// lets only an owner of the case print it), stores it as a file of the note (owner type <c>hrm.case_notes</c>, sensitive) and puts it on the case's legal hold.
    /// </summary>
    private async Task<PeopleResult> MakeDocumentAsync(Case c, Guid noteId, string code, string language, CancellationToken ct)
    {
        GeneratedDocumentInfo made;
        try
        {
            if (await templates.FindActiveAsync(code, language, CaseNames.NoteEntity, c.CompanyId, ct).ConfigureAwait(false) is not { } template)
            {
                return PeopleResult.Invalid(TemplateMissing);
            }

            made = await templates.GenerateAsync(new GenerateRequest(template.Id, noteId), ct).ConfigureAwait(false);
        }
        catch (TemplateDocumentException e)
        {
            return e.Status switch
            {
                403 => PeopleResult.Forbidden(e.ErrorKey),
                404 => PeopleResult.NotFound,
                _ => PeopleResult.Invalid(e.ErrorKey),
            };
        }

        if (made.FileId is { } file)
        {
            var strategy = db.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await HrmTransactions.BeginAsync(db, ct).ConfigureAwait(false);
                await files.HoldAsync([file], HoldReason(c.Id), tx.GetDbTransaction(), ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Created, Body: new { documentId = made.Id, fileId = made.FileId, noteId, template = code, language });
    }

    // ================================================================== appeal

    public async Task<PeopleResult> AppealAsync(Guid id, CaseAppeal appeal, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(appeal);
        var text = appeal.Text?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > MaxText)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["text"] = [TextInvalid] });
        }

        var fileIds = (appeal.FileIds ?? []).Distinct().ToList();
        if (fileIds.Count > MaxFiles)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["fileIds"] = [FilesInvalid] });
        }

        return await InCaseAsync(id, async (access, tx, ct) =>
        {
            if (!access.IsOwner)
            {
                return PeopleResult.Forbidden(OwnerOnly);
            }

            var c = access.Case;
            if (c.Status != CaseStatuses.Decided)
            {
                return PeopleResult.Invalid(NotDecided);
            }

            if (c.AppealedAt is not null)
            {
                return PeopleResult.Invalid(AlreadyAppealed); // one appeal per case (R-1294)
            }

            if (appeal.RowVersion is { } v && v != c.RowVersion)
            {
                return PeopleResult.Conflict(Stale, new Dictionary<string, object?> { ["rowVersion"] = c.RowVersion });
            }

            var config = CaseTypeRows.Config(await db.Set<CaseType>().AsNoTracking().FirstAsync(t => t.Id == c.TypeId, ct).ConfigureAwait(false));
            if (config.AppealStage is not { } stage)
            {
                return PeopleResult.Invalid(NoAppealStage);
            }

            if (await CheckFilesAsync(c, fileIds, tx, ct).ConfigureAwait(false) is { } refusal)
            {
                return refusal;
            }

            // The case is reopened first (the database lets a decided case take only addenda), then the appeal goes into the chain.
            var now = CaseChain.Micro(clock.UtcNow);
            var from = c.Stage;
            c.Status = CaseStatuses.Open;
            c.Stage = stage.Code;
            c.StageEnteredAt = now;
            c.StageDueAt = await calendar.DueAtAsync(c.CompanyId, now, stage, ct).ConfigureAwait(false);
            c.StageWarnedAt = null;
            c.AppealedAt = now;
            c.AppealedBy = actor.UserId;
            c.ProposedOutcome = null;
            c.ProposalNoteId = null;
            c.DeciderUserId = null;
            c.SecondDeciderUserId = null;
            c.WorkflowInstanceId = null;
            EmploymentApplier.Bump(c, now, actor.UserId);
            db.Add(StageRow(c, from, stage.Code, "appeal", c.StageDueAt, now));
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            var enc = await keys.GetAsync(ct).ConfigureAwait(false);
            var note = await CaseNoteRows.AppendAsync(db, c, CaseNoteKinds.Appeal, JsonSerializer.Serialize(new { text, against = c.Outcome }, JsonSerializerOptions.Web), actor.UserId, null, fileIds, enc, now, ct)
                .ConfigureAwait(false);

            // An action the first decision proposed and nobody started yet waits for the appeal's decision: it is superseded (the appeal proposes its own).
            foreach (var proposed in await db.Set<CaseAction>().Where(a => a.CaseId == c.Id && a.Status == CaseActions.Proposed).ToListAsync(ct).ConfigureAwait(false))
            {
                proposed.Status = CaseActions.Superseded;
                proposed.ResolvedAt = now;
                proposed.ResolvedBy = actor.UserId;
                EmploymentApplier.Bump(proposed, now, actor.UserId);
            }

            var members = await CaseEvents.MembersAsync(db, c.Id, CaseRoles.Notified, ct).ConfigureAwait(false);
            CaseEvents.Notify(db, CaseNames.AttentionEvent, c, members, now, actor.UserId);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await db.Entry(c).ReloadAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { id = c.Id, status = c.Status, stage = c.Stage, stageDueAt = c.StageDueAt, appealedAt = c.AppealedAt, appealNoteId = note.Id, rowVersion = c.RowVersion });
        }, cancellationToken).ConfigureAwait(false);
    }

    // ================================================================== proposed disciplinary actions

    public async Task<PeopleResult> ActionsAsync(Guid id, string? purpose, CancellationToken cancellationToken)
    {
        if (await ReadableAsync(id, cancellationToken).ConfigureAwait(false) is not { } access)
        {
            return PeopleResult.NotFound;
        }

        if (PurposeCheck(access, purpose) is { } refusal)
        {
            return refusal;
        }

        var rows = await db.Set<CaseAction>().AsNoTracking().Where(a => a.CaseId == id).OrderBy(a => a.CreatedAt).ThenBy(a => a.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        await LogReadAsync(access, ["actions"], rows.Count, purpose, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            items = rows.Select(a => new
            {
                id = a.Id,
                decisionNoteId = a.DecisionNoteId,
                outcome = a.Outcome,
                action = a.Action,
                employmentId = a.EmploymentId,
                status = a.Status,
                resolvedAt = a.ResolvedAt,
                resolvedBy = a.ResolvedBy,
                resolutionKind = a.ResolutionKind,
                resolutionRef = a.ResolutionRef,
                resolutionNote = a.ResolutionNote,
                rowVersion = a.RowVersion,
            }).ToList(),
        });
    }

    public async Task<PeopleResult> ResolveActionAsync(Guid id, Guid actionId, CaseActionResolve resolve, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resolve);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (resolve.Status is not (CaseActions.Started or CaseActions.Dismissed))
        {
            errors["status"] = [ActionInvalid];
        }

        if (resolve.Status == CaseActions.Started && (resolve.Kind is null || !CaseActions.ResolutionKinds.Contains(resolve.Kind) || (resolve.Kind != "other") != (resolve.Ref is not null)))
        {
            errors["kind"] = [ActionInvalid];
        }

        if (resolve.Status == CaseActions.Dismissed && (resolve.Kind is not null || resolve.Ref is not null))
        {
            errors["kind"] = [ActionInvalid];
        }

        var note = resolve.Note?.Trim();
        if ((resolve.Status == CaseActions.Dismissed && string.IsNullOrEmpty(note)) || note is { Length: > MaxShort })
        {
            errors["note"] = [ReasonRequired];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        return await InCaseAsync(id, async (access, tx, ct) =>
        {
            if (!access.IsOwner)
            {
                return PeopleResult.Forbidden(OwnerOnly);
            }

            var c = access.Case;
            if (c.PurgedAt is not null)
            {
                return PeopleResult.Invalid(Purged);
            }

            var action = await db.Set<CaseAction>().FirstOrDefaultAsync(a => a.Id == actionId && a.CaseId == c.Id, ct).ConfigureAwait(false);
            if (action is null)
            {
                return PeopleResult.NotFound;
            }

            if (action.Status != CaseActions.Proposed)
            {
                return PeopleResult.Invalid(ActionResolved);
            }

            if (resolve.Ref is { } reference && !await FlowRecordExistsAsync(resolve.Kind!, reference, action.EmploymentId, ct).ConfigureAwait(false))
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["ref"] = [ActionRefInvalid] });
            }

            var now = CaseChain.Micro(clock.UtcNow);
            action.Status = resolve.Status!;
            action.ResolvedAt = now;
            action.ResolvedBy = actor.UserId;
            action.ResolutionKind = resolve.Status == CaseActions.Started ? resolve.Kind : null;
            action.ResolutionRef = resolve.Status == CaseActions.Started ? resolve.Ref : null;
            action.ResolutionNote = string.IsNullOrEmpty(note) ? null : note;
            EmploymentApplier.Bump(action, now, actor.UserId);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            // The resolution is recorded in the chain as an addendum to the decision that proposed the action (FR-XM-05).
            var enc = await keys.GetAsync(ct).ConfigureAwait(false);
            var body = JsonSerializer.Serialize(new { actionId = action.Id, action = action.Action, status = action.Status, kind = action.ResolutionKind, @ref = action.ResolutionRef, note = action.ResolutionNote }, JsonSerializerOptions.Web);
            await CaseNoteRows.AppendAsync(db, c, CaseNoteKinds.Addendum, body, actor.UserId, action.DecisionNoteId, [], enc, now, ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { id = action.Id, status = action.Status, resolvedAt = action.ResolvedAt });
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the record the owner names is a record of the existing flow about the action's employment (S1.24b letter, S1.25b separation, S1.20b employment event).
    /// Read only: the case never writes to these flows (finding 6, architecture test <c>RelationsTests</c>).
    /// </summary>
    private async Task<bool> FlowRecordExistsAsync(string kind, Guid reference, Guid? employment, CancellationToken ct)
    {
        if (employment is not { } e)
        {
            return false;
        }

        // Plain reads by SQL: the case code holds no entity of these flows at all (architecture test RelationsTests).
        var sql = kind switch
        {
            "letter" => "select exists (select 1 from hrm.employee_letters where id = {0} and employment_id = {1}) as \"Value\"",
            "separation" => "select exists (select 1 from hrm.separations where id = {0} and employment_id = {1}) as \"Value\"",
            "employment_event" => "select exists (select 1 from hrm.employment_events where id = {0} and employment_id = {1}) as \"Value\"",
            _ => null,
        };
        return sql is not null && (await db.Database.SqlQueryRaw<bool>(sql, reference, e).ToListAsync(ct).ConfigureAwait(false)).FirstOrDefault();
    }

    // ================================================================== legal hold

    /// <summary>
    /// Legal hold (R-1301; review S1.72 part b M5, FR-XM-32): an owner or designated auditor sets it with a reason; lifting it takes two people: one asks with a
    /// reason (answered 202, the hold stays), another owner or designated auditor lifts it (the database refuses a lift by the person who asked); asking to hold
    /// again withdraws a pending request. Every step is a note of the case's chain (an addendum to the latest note once the case is decided, closed or withdrawn).
    /// </summary>
    public async Task<PeopleResult> LegalHoldAsync(Guid id, CaseLegalHold hold, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(hold);
        if (hold.Hold is not { } on)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["hold"] = ["errors.data.required"] });
        }

        var reason = hold.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > MaxPurpose)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [ReasonRequired] });
        }

        return await InCaseAsync(id, async (access, tx, ct) =>
        {
            if (!access.IsOwner && !access.Auditor)
            {
                return PeopleResult.Forbidden(OwnerOnly);
            }

            if (PurposeCheck(access, hold.Purpose) is { } refusal)
            {
                return refusal;
            }

            var c = access.Case;
            if (c.PurgedAt is not null)
            {
                return PeopleResult.Invalid(Purged);
            }

            var held = c.LegalHoldAt is not null;
            var pending = c.HoldReleaseRequestedAt is not null;
            string step;
            var now = CaseChain.Micro(clock.UtcNow);
            if (on)
            {
                if (held && !pending)
                {
                    return PeopleResult.Invalid(HoldUnchanged);
                }

                step = held ? "release_withdrawn" : "set";
                if (!held)
                {
                    c.LegalHoldAt = now;
                    c.LegalHoldBy = actor.UserId;
                    c.LegalHoldReason = reason;
                }
            }
            else if (!held)
            {
                return PeopleResult.Invalid(HoldUnchanged);
            }
            else if (!pending)
            {
                step = "release_requested";
                c.HoldReleaseRequestedAt = now;
                c.HoldReleaseRequestedBy = actor.UserId;
                c.HoldReleaseReason = reason;
            }
            else if (await OwnEmployment.SameAsync(db, c.HoldReleaseRequestedBy, actor.UserId, ct).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden(HoldReleaseOwn); // FR-XM-32: never the person who asked
            }
            else
            {
                step = "lifted";
                c.LegalHoldAt = null;
                c.LegalHoldBy = null;
                c.LegalHoldReason = null;
            }

            if (step != "release_requested")
            {
                c.HoldReleaseRequestedAt = null;
                c.HoldReleaseRequestedBy = null;
                c.HoldReleaseReason = null;
            }

            EmploymentApplier.Bump(c, now, actor.UserId);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            if (step == "set")
            {
                // Every file of the case, its notes' documents and its exports is held again (a purge running at this moment may have just released its own holds;
                // review S1.72 part b L8). Files already held keep their hold.
                var caseFiles = new List<Guid>(await files.CurrentAsync(CaseNames.OwnerType, c.Id, tx.GetDbTransaction(), ct).ConfigureAwait(false));
                foreach (var noteId in await db.Set<CaseNote>().AsNoTracking().Where(n => n.CaseId == c.Id).Select(n => n.Id).ToListAsync(ct).ConfigureAwait(false))
                {
                    caseFiles.AddRange(await files.CurrentAsync(CaseNames.NoteEntity, noteId, tx.GetDbTransaction(), ct).ConfigureAwait(false));
                }

                foreach (var exportId in await db.Set<CaseExport>().AsNoTracking().Where(e => e.CaseId == c.Id).Select(e => e.Id).ToListAsync(ct).ConfigureAwait(false))
                {
                    caseFiles.AddRange(await files.CurrentAsync(CaseNames.ExportOwnerType, exportId, tx.GetDbTransaction(), ct).ConfigureAwait(false));
                }

                if (caseFiles.Count > 0)
                {
                    await files.HoldAsync(caseFiles, HoldReason(c.Id), tx.GetDbTransaction(), ct).ConfigureAwait(false);
                }
            }

            // The step goes into the chain; a decided, closed or withdrawn case takes it as an addendum to its latest note (FR-XM-05).
            var working = CaseStatuses.Working.Contains(c.Status);
            var latest = working ? null : await db.Set<CaseNote>().AsNoTracking().Where(n => n.CaseId == c.Id).OrderByDescending(n => n.Seq).Select(n => (Guid?)n.Id)
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (working || latest is not null)
            {
                var enc = await keys.GetAsync(ct).ConfigureAwait(false);
                var body = JsonSerializer.Serialize(new { legalHold = step, reason }, JsonSerializerOptions.Web);
                await CaseNoteRows.AppendAsync(db, c, working ? CaseNoteKinds.Note : CaseNoteKinds.Addendum, body, actor.UserId, latest, [], enc, now, ct).ConfigureAwait(false);
            }

            await db.Entry(c).ReloadAsync(ct).ConfigureAwait(false);
            var answer = new { id = c.Id, legalHold = c.LegalHoldAt is not null, releasePending = c.HoldReleaseRequestedAt is not null, rowVersion = c.RowVersion };
            return step == "release_requested" ? new PeopleResult(PeopleOutcome.Pending, Body: answer) : new PeopleResult(PeopleOutcome.Done, Body: answer);
        }, cancellationToken).ConfigureAwait(false);
    }

    // ================================================================== the anonymous reporter

    public async Task<PeopleResult> ReporterMessageAsync(Guid id, CaseReporterMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var text = message.Text?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > AnonymousReportService.MaxText)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["text"] = [TextInvalid] });
        }

        return await InCaseAsync(id, async (access, tx, ct) =>
        {
            if (!access.MayWrite)
            {
                return PeopleResult.Forbidden(ReadOnly);
            }

            var c = access.Case;
            if (c.Source != "anonymous")
            {
                return PeopleResult.Invalid(NotAnonymous);
            }

            if (!CaseStatuses.Working.Contains(c.Status))
            {
                return PeopleResult.Invalid(NotOpen);
            }

            var enc = await keys.GetAsync(ct).ConfigureAwait(false);
            var now = CaseChain.Micro(clock.UtcNow);
            var note = await CaseNoteRows.AppendAsync(db, c, CaseNoteKinds.Notice, JsonSerializer.Serialize(new { to = AnonymousReportService.Reporter, text }, JsonSerializerOptions.Web),
                actor.UserId, null, [], enc, now, ct).ConfigureAwait(false);
            var others = await CaseEvents.MembersAsync(db, c.Id, CaseRoles.Notified, ct).ConfigureAwait(false);
            CaseEvents.Notify(db, CaseNames.AttentionEvent, c, others, now, actor.UserId);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: new { id = note.Id, seq = note.Seq, kind = note.Kind });
        }, cancellationToken).ConfigureAwait(false);
    }

    // ================================================================== helpers

    /// <summary>Only clean files of the case (scanned), put on the case's legal hold (R-1203).</summary>
    private async Task<PeopleResult?> CheckFilesAsync(Case c, List<Guid> fileIds, IDbContextTransaction tx, CancellationToken ct)
    {
        if (fileIds.Count == 0)
        {
            return null;
        }

        var current = await files.CurrentDetailsAsync(CaseNames.OwnerType, c.Id, tx.GetDbTransaction(), ct).ConfigureAwait(false);
        if (fileIds.Any(f => current.FirstOrDefault(x => x.Id == f) is not { Status: FileStatuses.Clean }))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["fileIds"] = [FilesInvalid] });
        }

        await files.HoldAsync(fileIds, HoldReason(c.Id), tx.GetDbTransaction(), ct).ConfigureAwait(false);
        return null;
    }
}
