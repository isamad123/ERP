using System.Data.Common;

namespace Erp.Kernel.Contracts.Access;

/// <summary>
/// Which accounts belong to one person (additive; X4, CR-264, R-3890; FR-XM-32). The kernel knows accounts, a module knows people: one person may have several employments, and so several accounts or an
/// employment without one. The approval engine and the maker-checker requests ask it whenever they decide who may not decide. Every answer is read in the given transaction and only ever keeps somebody
/// from deciding: it gives no right and is shown to nobody. Without a module an account is its own person.
/// </summary>
public interface IPersonAccounts
{
    /// <summary>Every account of the people behind <paramref name="users"/>; the given ones may be left out.</summary>
    Task<IReadOnlyList<Guid>> OfUsersAsync(IReadOnlyCollection<Guid> users, DbTransaction transaction, CancellationToken cancellationToken);

    /// <summary>Every account of the people a document of an approval type is about, as the document stands now; empty for a type that is about nobody in particular.</summary>
    Task<IReadOnlyList<Guid>> OfDocumentAsync(string documentType, Guid documentId, DbTransaction transaction, CancellationToken cancellationToken);
}
