using Erp.Kernel.Application.Access;

namespace Erp.Kernel.Application.Org;

/// <summary>A new ownership link: <see cref="ValidTo"/> is the first day it no longer applies (null: until changed).</summary>
public sealed record CompanyRelationshipRequest(Guid ParentCompanyId, Guid SubsidiaryCompanyId, decimal OwnershipPercent, DateOnly ValidFrom, DateOnly? ValidTo);

/// <summary>Corrects the percentage or ends the link; a field left null keeps its value.</summary>
public sealed record CompanyRelationshipChange(decimal? OwnershipPercent, DateOnly? ValidTo, long? RowVersion);

/// <summary>Parent and subsidiary links between legal entities (FR-KRN-ORG-07, R-1706): one parent per company and day, never a cycle. Data only.</summary>
public interface ICompanyRelationshipService
{
    Task<AccessResult> CreateAsync(CompanyRelationshipRequest request, CancellationToken cancellationToken);

    Task<AccessResult> ChangeAsync(Guid id, CompanyRelationshipChange request, CancellationToken cancellationToken);
}
