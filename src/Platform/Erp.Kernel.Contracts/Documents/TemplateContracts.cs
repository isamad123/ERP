using System.Text.Json;
using Erp.BuildingBlocks.Contracts.Security;

namespace Erp.Kernel.Contracts.Documents;

/// <summary>
/// Permissions of document templates and generated documents (slice S1.11c2; KRN-DOC-05, HRM-DOC-08, rulings Q17, Q26). The
/// read codes are generated from the data design; the writes of these tables are closed there (templates change only through the
/// template service), so their codes are declared here, with the new salary right.
/// </summary>
public static class TemplatePermissions
{
    public const string TemplatesRead = "doc.templates.read";
    public const string TemplatesCreate = "doc.templates.create";
    public const string TemplatesUpdate = "doc.templates.update";
    public const string VersionsRead = "doc.template_versions.read";
    public const string VersionsCreate = "doc.template_versions.create";
    public const string VersionsUpdate = "doc.template_versions.update";
    public const string GeneratedRead = "doc.generated_documents.read";
    public const string GeneratedCreate = "doc.generated_documents.create";

    /// <summary>Produce a document from a template that uses salary-class fields (ruling Q26, HRM-DOC-08).</summary>
    public const string GenerateSalary = "doc.templates.generate_salary";

    public static IReadOnlyList<PermissionDefinition> All { get; } =
    [
        new(TemplatesCreate, "doc", "permissions.doc.templates.create", false),
        new(TemplatesUpdate, "doc", "permissions.doc.templates.update", false),
        new(VersionsCreate, "doc", "permissions.doc.template_versions.create", false),
        new(VersionsUpdate, "doc", "permissions.doc.template_versions.update", false),
        new(GeneratedCreate, "doc", "permissions.doc.generated_documents.create", false),
        new(GenerateSalary, "doc", "permissions.doc.templates.generate_salary", true),
    ];
}

/// <summary>Field classes a template field can have (the same words as the notification catalogue and the access engine).</summary>
public static class TemplateFieldClasses
{
    public const string General = "general";
    public const string Personal = "personal";
    public const string Salary = "salary";
}

/// <summary>Error titles of templates (localization keys, <c>Documents/Localization/documents.*.json</c>).</summary>
public static class TemplateErrors
{
    public const string Invalid = "errors.template.invalid";
    public const string NotFound = "errors.template.not_found";
    public const string Syntax = "errors.template.syntax";
    public const string UnknownField = "errors.template.unknown_field";
    public const string TooLarge = "errors.template.too_large";
    public const string NotDraft = "errors.template.not_draft";
    public const string NoActiveVersion = "errors.template.no_active_version";
    public const string FormatNotSupported = "errors.template.format_not_supported";
    public const string RenderFailed = "errors.template.render_failed";
    public const string PdfUnavailable = "errors.template.pdf_unavailable";
    public const string TooManyPages = "errors.template.too_many_pages";
    public const string UnknownEntity = "errors.template.unknown_entity";
    public const string Conflict = "errors.template.conflict";
}

/// <summary>Output formats of a template version (ruling Q19: PDF and HTML in 1.0; text kinds pass through the template only).</summary>
public static class TemplateFormats
{
    public const string Pdf = "pdf";
    public const string Html = "html";
    public const string Text = "text";
    public const string Csv = "csv";
    public const string FixedWidth = "fixed_width";

    /// <summary>In the data design, not built in 1.0.</summary>
    public const string Xlsx = "xlsx";

    /// <summary>Formats a version can be saved with today; <c>xlsx</c> exists in the data design but is not built (Q19).</summary>
    public static IReadOnlyList<string> Supported { get; } = [Pdf, Html, Text, Csv, FixedWidth];
}

/// <summary>Kinds of template (the data design's enum). A <c>part</c> is a shared letterhead, header or footer.</summary>
public static class TemplateKinds
{
    public const string Part = "part";

    /// <summary>The code of the letterhead part: its body wraps the printed document and shows the letter's content where <c>{{ content }}</c> stands.</summary>
    public const string LetterheadCode = "letterhead";

    public static IReadOnlyList<string> All { get; } = ["letter", "payslip", "certificate", "form", "email", "bank_file", "report", Part];
}

/// <summary>One field a module offers to the templates of its records. The path is dotted; a segment ending in <c>[]</c> is a list.</summary>
public sealed record TemplateFieldDefinition(string Path, string Type, string FieldClass);

/// <summary>The data of one record for a template: its company and the values of the declared fields (nested by path).</summary>
public sealed record TemplateData(Guid CompanyId, IReadOnlyDictionary<string, object?> Values, string? Status = null)
{
    /// <summary>
    /// What the module knows about this very record (G9, CR-235, R-3302; additive). False: it holds no value of the salary class, so a template that could print one needs no salary right for it. True: it does, so its document
    /// asks for the right, is kept as sensitive and is logged, however the template reaches the value. Null: the fields the template names decide.
    /// </summary>
    public bool? HoldsSalary { get; init; }
}

/// <summary>The status a record may report for the mark printed on its documents (FR-KRN-DOC-07).</summary>
public static class DocumentMarks
{
    public const string Draft = "draft";
    public const string Approved = "approved";
}

/// <summary>The people a document of a record may be sent to, and the page that shows it to them.</summary>
public sealed record DocumentRecipients(IReadOnlyList<Guid> UserIds, string Link);

/// <summary>
/// A template data provider whose documents may be sent to the record's own people (FR-KRN-DOC-07, R-1712): nobody else can ever be named. Null when the
/// caller may not read the record or it is not ready to be sent.
/// </summary>
public interface IDocumentRecipients
{
    Task<DocumentRecipients?> RecipientsAsync(Guid ownerId, CancellationToken cancellationToken);
}

/// <summary>
/// Declares that a record type's documents may go to a printer through the print queue (FR-KRN-DOC-09, R-1719). Printing is closed for every record type
/// whose template data provider does not say so.
/// </summary>
public interface IPrintableDocuments;

/// <summary>A signing adapter (a certificate or an e-signature service). None ships with the product (FR-KRN-DOC-07, R-1712).</summary>
public interface IDocumentSigner
{
    Task<SignedDocument> SignAsync(byte[] pdf, Guid companyId, CancellationToken cancellationToken);
}

/// <summary>The signed file and the adapter's evidence of it, kept with the document. It is evidence only, not a claim of a legally qualified signature.</summary>
public sealed record SignedDocument(byte[] Content, string Provider, string Signer, DateTimeOffset SignedAt, string Reference);

/// <summary>
/// What a module supplies so its records can be printed (ruling Q26): the fields with their class, and the values of one
/// record. The module applies its own permissions and data scopes: it returns null for a record the caller may not read.
/// The entity type is the table name, the same owner type the record's files use.
/// </summary>
public interface ITemplateDataProvider
{
    string EntityType { get; }

    IReadOnlyList<TemplateFieldDefinition> Fields { get; }

    Task<TemplateData?> LoadAsync(Guid ownerId, CancellationToken cancellationToken);
}

/// <summary>A printable record type with the fields its module offers to templates (the placeholder list of the editor).</summary>
public sealed record TemplateEntityFields(string EntityType, IReadOnlyList<TemplateFieldDefinition> Fields);

/// <summary>A template (the row of <c>doc.templates</c>).</summary>
public sealed record TemplateView(Guid Id, string Code, IReadOnlyDictionary<string, string> Name, string Kind, string EntityType, Guid? CompanyId, string Language, string Source, Guid? ActiveVersionId, bool IsActive, long RowVersion);

/// <summary>One version of a template; the body is the Scriban text.</summary>
public sealed record TemplateVersionView(Guid Id, Guid TemplateId, int Version, string Status, string OutputFormat, string Body, long RowVersion);

/// <summary>Creates a template with its first (draft) version.</summary>
public sealed record TemplateCreate(string Code, IReadOnlyDictionary<string, string> Name, string Kind, string EntityType, Guid? CompanyId, string Language, string OutputFormat, string Body);

/// <summary>A change to a draft version, or a new draft version when it is sent to the versions endpoint.</summary>
public sealed record TemplateVersionEdit(string Body, string? OutputFormat);

/// <summary>
/// Previews a body against sample values; nothing is stored. Without sample data the declared fields get invented values. <paramref name="LetterheadBody"/> (additive, slice S1.74c,
/// FR-KRN-DOC-06) is a letterhead not yet saved: the body is printed inside it instead of inside the letterhead in force, so a design can be seen before it is activated.
/// <paramref name="Direction"/> (additive, S1.74d2, FR-ADM-LOC-06): <c>ltr</c> or <c>rtl</c>; without it the language's own.
/// </summary>
public sealed record TemplatePreviewRequest(string Body, string OutputFormat, string Language, string EntityType, Guid? CompanyId, JsonElement? SampleData, string? LetterheadBody = null,
    string? Direction = null);

/// <summary>The rendered HTML of a preview, and the PDF when the format is pdf.</summary>
public sealed record TemplatePreview(string Html, byte[]? Pdf, IReadOnlyList<string> UsedFields);

/// <summary>
/// Produces one document of a template for a record. The language and company come from the template and the record. <paramref name="StoreText"/> (additive, slice S1.46b): a text kind (csv,
/// text, fixed width, html) is also stored as a file with its generated-document row, as a PDF always is; without it the text is only returned.
/// </summary>
public sealed record GenerateRequest(Guid TemplateId, Guid OwnerId, bool StoreText = false, bool Draft = false, bool Label = false);

/// <summary>A generated document: its row and, for PDF, the stored file.</summary>
public sealed record GeneratedDocumentInfo(Guid Id, Guid TemplateVersionId, string OwnerType, Guid OwnerId, Guid? FileId, string OutputFormat, string? Content, DateTimeOffset CreatedAt);

/// <summary>
/// What a module may ask of the template service without reading kernel tables (slice S1.24b, CR-080 detail; used by the HR letter service): the active template
/// of a code for a language and company, a rendering of a record without storing it, and the stored document. Every call applies the caller's permissions and the
/// owning module's data provider exactly as the template endpoints do. Additive; implemented by the template service.
/// </summary>
public interface ITemplateDocuments
{
    /// <summary>The active, non-part template with this code and language for the entity type: the company's own, else the one for all companies; null when there is none.</summary>
    Task<TemplateView?> FindActiveAsync(string code, string language, string entityType, Guid companyId, CancellationToken cancellationToken);

    /// <summary>The rendered HTML and PDF of a template for a record (the module's provider supplies the data); nothing is stored. A template with salary-class fields needs the salary right and is logged.</summary>
    Task<TemplatePreview> RenderAsync(Guid templateId, Guid ownerId, CancellationToken cancellationToken);

    /// <summary>Produces and stores the document (the PDF is attached to the record).</summary>
    Task<GeneratedDocumentInfo> GenerateAsync(GenerateRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// The declared field paths (for example <c>lines[].iban</c>) the active version of a template uses (additive, slice S1.40a: a bank file template tells the payment checks which
    /// account fields the bank needs); nothing is rendered. Null when the template has no active version.
    /// </summary>
    Task<IReadOnlyList<string>?> UsedFieldsAsync(Guid templateId, CancellationToken cancellationToken);

    /// <summary>
    /// What the active version of a template asks of the values it prints (additive, G23, review point R-3795), for a module that checks a file before it is made; nothing is rendered. Null when the
    /// template has no active version.
    /// </summary>
    Task<IReadOnlyList<TemplateFieldLimit>?> FieldLimitsAsync(Guid templateId, CancellationToken cancellationToken);

    /// <summary>
    /// The newest stored, unsigned document of a record (additive, slice S1.74c: a person needs its id to print it). The calling module has already decided
    /// that the caller sees the record; nothing of the document itself is returned. Null when none is stored.
    /// </summary>
    Task<Guid?> FindStoredAsync(string ownerType, Guid ownerId, CancellationToken cancellationToken);
}

/// <summary>A field a template prints and what its value must fit into.</summary>
/// <param name="Path">The declared path, for example <c>lines[].account_title</c>.</param>
/// <param name="Characters">The signs that divide the fields where this one is printed, so its value may not hold them; empty when there are none or the layout takes care of them.</param>
/// <param name="MaxLength">The width of its column in a layout with fixed columns; null otherwise.</param>
public sealed record TemplateFieldLimit(string Path, string Characters, int? MaxLength);

/// <summary>A refusal of <see cref="ITemplateDocuments"/>: a localization key and the HTTP status the template endpoints answer it with.</summary>
public sealed class TemplateDocumentException(string errorKey, int status = 400) : Exception(errorKey)
{
    public string ErrorKey { get; } = errorKey;

    public int Status { get; } = status;
}
