using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Employments;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Positions;
using Erp.Hrm.Contracts.Employments;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Numbering;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Employments.IdCards;

/// <summary>
/// The ID card services (slice S1.73a instalment 2; FR-HRM-EMP-14, R-957): issue a card for an employment, replace the card in force, mark it lost or revoke it, and give its PDF.
/// The card's PDF (name, number, designation, unit, optional photograph and a QR code of its random reference) is made from the document template <c>id_card</c> before the row is
/// written, so a card that could not be printed leaves nothing behind; the row is then written with its file (and, for a replacement, the old card ended) in one transaction. A
/// card is never edited afterwards (the database refuses it) and at most one card of an employment is in force. Every write checks the permission and the data scope.
/// </summary>
internal sealed class IdCardService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    ISettings settings,
    INumberAllocator numbers,
    ITemplateDocuments templates,
    IAttachmentReader reader,
    IdCardIssuing issuing,
    IdCardPrinter printer,
    EmploymentApplier applier,
    Erp.Kernel.Contracts.Privacy.IPersonalFiles files) : IIdCardService
{
    public const string AlreadyIssued = "errors.hrm.id_card.already_issued";
    public const string NotInForce = "errors.hrm.id_card.not_in_force";
    public const string BadStatus = "errors.hrm.id_card.bad_status";
    public const string ReasonRequired = "errors.hrm.id_card.reason_required";
    public const string BadLanguage = "errors.hrm.id_card.bad_language";
    public const string NoTemplate = "errors.hrm.id_card.no_template";
    public const string GenerationFailed = "errors.hrm.id_card.generation_failed";
    public const string NoFile = "errors.hrm.id_card.no_file";
    public const string DateBeforeToday = "errors.hrm.id_card.date_before_issue";
    public const string NotCurrent = "errors.hrm.id_card.not_active_employment";
    public const string NoVerifyAddress = "errors.hrm.id_card.no_verify_address";

    /// <summary>The reason recorded when the PDF of a card that was not saved is destroyed (review S1.73a L6).</summary>
    private const string UnsavedFileReason = "id card not saved";

    private static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice"];

    private DbContextScopeSource Source => new(db);

    // ================================================================== issue

    public Task<PeopleResult> IssueAsync(Guid employmentId, IdCardIssueRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return MakeAsync(employmentId, null, request.ValidTo, request.Language, null, cancellationToken);
    }

    public async Task<PeopleResult> ReplaceAsync(Guid cardId, IdCardReplaceRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var old = await db.Set<IdCard>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == cardId, cancellationToken).ConfigureAwait(false);
        if (old is null || !await scope.AllowsAsync(old, IdCardAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        return await MakeAsync(old.EmploymentId, old.Id, request.ValidTo, request.Language ?? old.Language, request.Reason, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PeopleResult> MakeAsync(Guid employmentId, Guid? replacing, DateOnly? requestedEnd, string? requestedLanguage, string? reason, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(EmploymentPermissions.IdCardsCreate, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var language = requestedLanguage ?? "en";
        if (!IdCardRules.IsLanguage(language))
        {
            return Field("language", BadLanguage);
        }

        if (reason is { Length: > IdCardRules.ReasonLength })
        {
            return Field("reason", PersonService.TooLong);
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId, ct).ConfigureAwait(false);
        if (employment is null || !await scope.AllowsActionAsync(employment, EmploymentAccess.Scope, EmploymentPermissions.IdCardsCreate, Source, ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (!CurrentStatuses.Contains(employment.Status))
        {
            return PeopleResult.Conflict(NotCurrent);
        }

        var now = clock.UtcNow;
        var today = await applier.TodayAsync(employment.CompanyId, now, ct).ConfigureAwait(false);
        var months = Int((await settings.GetAsync(HrmSettingKeys.HrmIdcardValidityMonths, new SettingContext(employment.CompanyId, null), ct).ConfigureAwait(false)).Value);
        var validTo = requestedEnd ?? IdCardRules.ValidToFrom(today, months);
        if (validTo is { } end && end < today)
        {
            return Field("validTo", DateBeforeToday);
        }

        var inForce = await db.Set<IdCard>().AsNoTracking().FirstOrDefaultAsync(c => c.EmploymentId == employmentId && c.Status == IdCardRules.Issued, ct).ConfigureAwait(false);
        if (replacing is null ? inForce is not null : inForce is null || inForce.Id != replacing)
        {
            return PeopleResult.Conflict(replacing is null ? AlreadyIssued : NotInForce);
        }

        // The QR code must open the customer's own check: no card is printed until the public address is an https address (review S1.73a L10).
        var baseUrl = (await settings.GetAsync(HrmSettingKeys.HrmIdcardVerifyBaseUrl, SettingContext.Customer, ct).ConfigureAwait(false)).Value;
        if (!IdCardRules.IsVerifyBase(baseUrl.ValueKind == JsonValueKind.String ? baseUrl.GetString() : null))
        {
            return PeopleResult.Conflict(NoVerifyAddress);
        }

        var template = await templates.FindActiveAsync(IdCardDocuments.TemplateCode, language, IdCardDocuments.OwnerType, employment.CompanyId, ct).ConfigureAwait(false);
        if (template is null)
        {
            return PeopleResult.Conflict(NoTemplate);
        }

        var card = new IdCard
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = employment.CompanyId,
            EmploymentId = employmentId,
            VerifyCode = IdCardRules.NewReference(),
            IssuedOn = today,
            ValidTo = validTo,
            Language = language,
            Status = IdCardRules.Issued,
            ReplacesCardId = replacing,
            CreatedAt = now,
            CreatedBy = actor.UserId,
            UpdatedAt = now,
            UpdatedBy = actor.UserId,
            RowVersion = 1,
        };
        if (!await scope.AllowsAsync(card, IdCardAccess.Scope, "create", Source, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
        }

        card.CardNo = await numbers.AssignOnCreateAsync(new NumberRequest(IdCardDocuments.NumberType, employment.CompanyId, null, today), ct).ConfigureAwait(false);
        var data = await printer.DataAsync(employmentId, card.CardNo, today, validTo, card.VerifyCode, language, ct).ConfigureAwait(false);
        if (data is null)
        {
            return PeopleResult.NotFound;
        }

        // The PDF first: nothing is written when it cannot be printed.
        GeneratedDocumentInfo info;
        try
        {
            using var _ = issuing.Begin(card.Id, card.CompanyId, data);
            info = await templates.GenerateAsync(new GenerateRequest(template.Id, card.Id), ct).ConfigureAwait(false);
        }
        catch (TemplateDocumentException)
        {
            return PeopleResult.Conflict(GenerationFailed);
        }

        if (info.FileId is not { } file)
        {
            return PeopleResult.Conflict(GenerationFailed);
        }

        card.FileId = file;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            if (replacing is { } oldId && await EndAsync(oldId, IdCardRules.Replaced, reason, now, ct).ConfigureAwait(false) is null)
            {
                await tx.RollbackAsync(ct).ConfigureAwait(false);
                db.ChangeTracker.Clear();
                await DiscardAsync(file, ct).ConfigureAwait(false);
                return PeopleResult.Conflict(NotInForce);
            }

            db.Add(card);
            applier.RaiseFor(EmploymentEvents.IdCardIssued, "hrm.id_card", card.Id, now, actor.UserId, new { cardId = card.Id, employmentId, companyId = card.CompanyId });
            if (replacing is { } ended)
            {
                applier.RaiseFor(EmploymentEvents.IdCardEnded, "hrm.id_card", ended, now, actor.UserId, new { cardId = ended, employmentId, companyId = card.CompanyId, status = IdCardRules.Replaced });
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            await DiscardAsync(file, ct).ConfigureAwait(false);
            return Refusal(pg);
        }

        return new PeopleResult(PeopleOutcome.Created, Body: Body(card));
    }

    /// <summary>
    /// Destroys the PDF of a card whose row was not saved (review S1.73a L6): the file carries the person's name and photograph and belongs to a card id that never exists, so the
    /// privacy tools, which find files through rows, would never find it.
    /// </summary>
    private async Task DiscardAsync(Guid file, CancellationToken ct) =>
        await files.DestroyAsync([file], UnsavedFileReason, actor.UserId, ct).ConfigureAwait(false);

    // ================================================================== end

    public async Task<PeopleResult> EndAsync(Guid cardId, IdCardEndRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(EmploymentPermissions.IdCardsUpdate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (!IdCardRules.IsEndStatus(request.Status))
        {
            errors["status"] = [BadStatus];
        }

        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason))
        {
            errors["reason"] = [ReasonRequired];
        }
        else if (reason.Length > IdCardRules.ReasonLength)
        {
            errors["reason"] = [PersonService.TooLong];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var card = await db.Set<IdCard>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == cardId, cancellationToken).ConfigureAwait(false);
        if (card is null || !await scope.AllowsActionAsync(card, IdCardAccess.Scope, EmploymentPermissions.IdCardsUpdate, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (!await scope.AllowsAsync(card, IdCardAccess.Scope, "update", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
        }

        var now = clock.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var ended = await EndAsync(cardId, request.Status!, reason, now, cancellationToken).ConfigureAwait(false);
        if (ended is null)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(NotInForce);
        }

        applier.RaiseFor(EmploymentEvents.IdCardEnded, "hrm.id_card", cardId, now, actor.UserId, new { cardId, employmentId = card.EmploymentId, companyId = card.CompanyId, status = request.Status });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: Body(ended));
    }

    /// <summary>
    /// Ends the card in force through the entity (so the change log records it): the row is locked first, and a card that is not in force any more gives null. The caller saves
    /// no other row before the end is saved here (the unique "one card in force" index needs the old card ended before a new one is added).
    /// </summary>
    private async Task<IdCard?> EndAsync(Guid cardId, string status, string? reason, DateTimeOffset now, CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.id_cards where id = {cardId} for update", ct).ConfigureAwait(false);
        var row = await db.Set<IdCard>().FirstOrDefaultAsync(c => c.Id == cardId, ct).ConfigureAwait(false);
        if (row is null || row.Status != IdCardRules.Issued)
        {
            return null;
        }

        PersonMerger.Touch(db, row, row.RowVersion, now, actor.UserId);
        row.Status = status;
        row.EndedAt = now;
        row.EndedBy = actor.UserId;
        row.EndReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return row;
    }

    // ================================================================== the file

    public async Task<PeopleResult> FileAsync(Guid cardId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(EmploymentPermissions.IdCardsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var card = await db.Set<IdCard>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == cardId, cancellationToken).ConfigureAwait(false);
        if (card is null || !await scope.AllowsAsync(card, IdCardAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (card.FileId is not { } file)
        {
            return PeopleResult.Conflict(NoFile);
        }

        try
        {
            var content = await reader.ReadAsync(file, cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new ExportedFile(content.FileName, content.ContentType, content.Content));
        }
        catch (AttachmentUploadException ex)
        {
            return ex.Status == 404 ? PeopleResult.NotFound : PeopleResult.Conflict(ex.ErrorKey);
        }
    }

    // ================================================================== helpers

    private static object Body(IdCard c) => new
    {
        id = c.Id,
        companyId = c.CompanyId,
        employmentId = c.EmploymentId,
        cardNo = c.CardNo,
        issuedOn = c.IssuedOn,
        validTo = c.ValidTo,
        language = c.Language,
        status = c.Status,
        hasFile = c.FileId != null,
        replacesCardId = c.ReplacesCardId,
        endedAt = c.EndedAt,
        rowVersion = c.RowVersion,
    };

    private static PeopleResult Field(string field, string key) => PeopleResult.Fields(new Dictionary<string, string[]> { [field] = [key] });

    private static int Int(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : 0;

    internal static PeopleResult Refusal(PostgresException pg) => pg.ConstraintName switch
    {
        "uq_id_cards_employment_id" => PeopleResult.Conflict(AlreadyIssued),
        "fk_id_cards_employment_id" => PeopleResult.NotFound,
        _ => PersonService.Refusal(pg),
    };
}
