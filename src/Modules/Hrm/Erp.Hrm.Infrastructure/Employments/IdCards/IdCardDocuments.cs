using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Contracts.Employments;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Employments.IdCards;

/// <summary>Constants of ID cards in documents and files (slice S1.73a, FR-HRM-EMP-14).</summary>
internal static class IdCardDocuments
{
    /// <summary>The owner type of a card's file and the entity type of its template (the table).</summary>
    public const string OwnerType = "hrm.id_cards";

    /// <summary>The code of the card template (one per language).</summary>
    public const string TemplateCode = "id_card";

    /// <summary>The numbering document type.</summary>
    public const string NumberType = "hrm.id_card_no";

    public static IReadOnlyList<TemplateFieldDefinition> Fields { get; } =
    [
        new("company.name", "text", TemplateFieldClasses.General),
        new("employee.full_name", "text", TemplateFieldClasses.General),
        new("employee.employee_no", "text", TemplateFieldClasses.General),
        new("employee.designation", "text", TemplateFieldClasses.General),
        new("employee.unit", "text", TemplateFieldClasses.General),
        new("card.number", "text", TemplateFieldClasses.General),
        new("card.issued_on", "date", TemplateFieldClasses.General),
        new("card.valid_to", "date", TemplateFieldClasses.General),
        new("card.verify", "text", TemplateFieldClasses.General),
        new("card.photo", "text", TemplateFieldClasses.Personal),
    ];
}

/// <summary>
/// The template data of an ID card (slice S1.73a, FR-HRM-EMP-14; the entity type is the table <c>hrm.id_cards</c>): for the card the service is printing, what it prepared; for a
/// card already issued, the values rebuilt from the card row only when the caller may read it, so the template service never prints a card the card rules hide.
/// </summary>
internal sealed class IdCardDataProvider(HrmDbContext db, IdCardIssuing issuing, IDataScopeFilter scope, IPermissionChecker permissions, IdCardPrinter printer) : ITemplateDataProvider
{
    public string EntityType => IdCardDocuments.OwnerType;

    public IReadOnlyList<TemplateFieldDefinition> Fields => IdCardDocuments.Fields;

    public async Task<TemplateData?> LoadAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        if (issuing.Allows(ownerId))
        {
            return issuing.Data;
        }

        var card = await db.Set<IdCard>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == ownerId, cancellationToken).ConfigureAwait(false);
        if (card is null
            || !await permissions.HasPermissionAsync(EmploymentPermissions.IdCardsRead, cancellationToken).ConfigureAwait(false)
            || !await scope.AllowsAsync(card, IdCardAccess.Scope, "read", new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return await printer.DataAsync(card.EmploymentId, card.CardNo, card.IssuedOn, card.ValidTo, card.VerifyCode, card.Language, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// The files of an ID card (owner type <c>hrm.id_cards</c>): whoever may read the card (permission and data scope) and whose role shows personal fields of a card (S1.84a, R-2280) may read its file, every download of a sensitive file is in
/// the access log; a file is added only by the card service for the card it is printing.
/// </summary>
internal sealed class IdCardAttachmentOwner(HrmDbContext db, IdCardIssuing issuing, IDataScopeFilter scope, IPermissionChecker permissions, IFieldAccess fields) : IAttachmentOwner
{
    public string OwnerType => IdCardDocuments.OwnerType;

    public async Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        if (issuing.Allows(ownerId))
        {
            return new AttachmentOwnerAccess(issuing.CompanyId, true, true, true);
        }

        var card = await db.Set<IdCard>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == ownerId, cancellationToken).ConfigureAwait(false);
        if (card is null)
        {
            return null;
        }

        var canRead = await permissions.HasPermissionAsync(EmploymentPermissions.IdCardsRead, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsAsync(card, IdCardAccess.Scope, "read", new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false)
            && await Documents.RecordFileRules.ShownAsync(fields, Documents.RecordFileRules.IdCards, IdCardAccess.Scope, "read", card, cancellationToken).ConfigureAwait(false);
        return new AttachmentOwnerAccess(card.CompanyId, canRead, false, canRead);
    }
}
