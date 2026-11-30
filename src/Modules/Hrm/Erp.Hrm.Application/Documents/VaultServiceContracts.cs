using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Documents;

namespace Erp.Hrm.Application.Documents;

/// <summary>
/// The employee document vault (slice S1.24a, CR-080 and CR-122; FR-HRM-DOC-01 to DOC-03). Every answer is a <see cref="PeopleResult"/> the endpoints turn into HTTP.
/// Files are attached to an entry through the kernel file API (owner type <c>hrm.employee_documents</c>) and handed in here.
/// </summary>
public interface IDocumentVaultService
{
    /// <summary>The vault entries the caller may see (data scope, then the field class of each type), with filters and paging.</summary>
    Task<PeopleResult> ListAsync(VaultQuery query, CancellationToken cancellationToken);

    /// <summary>One entry; a view by someone other than the employee is written to the access log.</summary>
    Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Opens an entry to attach a file to (a paper filed directly, not asked for).</summary>
    Task<PeopleResult> CreateAsync(VaultCreate request, CancellationToken cancellationToken);

    /// <summary>Hands in the entry's current file: it must be clean, a PDF, JPEG or PNG within the size limit and marked sensitive.</summary>
    Task<PeopleResult> SubmitAsync(Guid id, VaultSubmit request, CancellationToken cancellationToken);

    Task<PeopleResult> VerifyAsync(Guid id, VaultVerify request, CancellationToken cancellationToken);

    Task<PeopleResult> RejectAsync(Guid id, VaultReject request, CancellationToken cancellationToken);

    Task<PeopleResult> RemoveAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Asks one employee or a selection for a paper with a due date (FR-HRM-DOC-02).</summary>
    Task<PeopleResult> RequestAsync(DocumentRequestInput request, CancellationToken cancellationToken);

    /// <summary>The document types (the items of the option list <c>hrm.document_types</c>).</summary>
    Task<PeopleResult> TypesAsync(CancellationToken cancellationToken);

    /// <summary>Adds a type (no <paramref name="code"/>) or changes one; HR with <c>hrm.document_types.manage</c> only.</summary>
    Task<PeopleResult> SaveTypeAsync(string? code, DocumentTypeWrite request, CancellationToken cancellationToken);
}
