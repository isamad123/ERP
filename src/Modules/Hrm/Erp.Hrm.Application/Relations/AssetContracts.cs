using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Relations;

/// <summary>An asset type, resource type or consumable type.</summary>
public sealed record AssetTypeWrite(Guid? CompanyId, string? Code, IReadOnlyDictionary<string, string>? Name, string? Kind, bool? RequiresAck);

/// <summary>An asset to register or change (the tag and the type never change).</summary>
public sealed record AssetWrite(Guid? CompanyId, Guid? AssetTypeId, string? Tag, string? Description, string? Serial, string? Condition, decimal? RecoveryValue, DateOnly? AcquiredOn);

/// <summary>Giving an asset to an employment.</summary>
public sealed record AssetIssueWrite(Guid? EmploymentId, DateOnly? ExpectedReturnOn, string? Condition);

/// <summary>The return of an issued asset.</summary>
public sealed record AssetReturnWrite(string? Condition, string? Note);

/// <summary>The employee's wish to give an asset back, with an optional note (slice S1.71c, FR-HRM-AST-06).</summary>
public sealed record AssetReturnAsk(string? Note);

/// <summary>A resource to register.</summary>
public sealed record ResourceWrite(Guid? CompanyId, Guid? AssetTypeId, string? Code, IReadOnlyDictionary<string, string>? Name, Guid? LocationId);

/// <summary>A booking: the period and what for.</summary>
public sealed record BookingWrite(DateTimeOffset? StartsAt, DateTimeOffset? EndsAt, string? Purpose, Guid? EmploymentId);

/// <summary>How much of a consumable an employee type is entitled to and how often; <paramref name="Ended"/> (S1.99, optional) takes an entitlement back, whatever the numbers say.
/// <paramref name="RowVersion"/> (S1.99, optional): the version the person read, 0 for "there was none"; when another one stands there now the answer is 409 and nothing is changed.</summary>
public sealed record EntitlementWrite(Guid? CompanyId, Guid? AssetTypeId, string? EmployeeType, int? Quantity, int? CycleMonths, bool? Ended = null, long? RowVersion = null);

/// <summary>Giving a consumable to an employment.</summary>
public sealed record ConsumableIssueWrite(Guid? EmploymentId, Guid? AssetTypeId, int? Quantity);

/// <summary>Asset custody, resources and consumables (slice S1.72d; FR-HRM-AST-01 to -06).</summary>
public interface IAssetService
{
    Task<PeopleResult> TypesAsync(Guid? companyId, CancellationToken cancellationToken);

    Task<PeopleResult> CreateTypeAsync(AssetTypeWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> RetireTypeAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The register. <paramref name="waiting"/> (S1.89b): <c>unconfirmed</c>, <c>return_asked</c> or <c>overdue</c>, only the assets that wait for that.</summary>
    Task<PeopleResult> AssetsAsync(Guid? companyId, string? status, Guid? typeId, string? search, string? waiting, int? limit, int? offset, CancellationToken cancellationToken);

    Task<PeopleResult> AssetAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> CreateAssetAsync(AssetWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> UpdateAssetAsync(Guid id, AssetWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> RetireAssetAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> ImportAsync(Guid? companyId, IReadOnlyList<AssetWrite>? rows, CancellationToken cancellationToken);

    Task<PeopleResult> ExportAsync(Guid? companyId, CancellationToken cancellationToken);

    Task<PeopleResult> IssueAsync(Guid assetId, AssetIssueWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> ReturnAsync(Guid issueId, AssetReturnWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> MarkLostAsync(Guid issueId, CancellationToken cancellationToken);

    Task<PeopleResult> AcknowledgeAsync(Guid issueId, CancellationToken cancellationToken);

    /// <summary>The employee asks to give their own issued asset back (S1.71c); HR takes it back with <see cref="ReturnAsync"/>.</summary>
    Task<PeopleResult> RequestReturnAsync(Guid issueId, AssetReturnAsk ask, CancellationToken cancellationToken);

    Task<PeopleResult> MyAssetsAsync(CancellationToken cancellationToken);

    Task<PeopleResult> EmploymentAssetsAsync(Guid employmentId, CancellationToken cancellationToken);

    Task<PeopleResult> ResourcesAsync(Guid? companyId, CancellationToken cancellationToken);

    Task<PeopleResult> CreateResourceAsync(ResourceWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> RetireResourceAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> BookingsAsync(Guid resourceId, DateTimeOffset? windowStart, DateTimeOffset? windowEnd, CancellationToken cancellationToken);

    Task<PeopleResult> BookAsync(Guid resourceId, BookingWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> CancelBookingAsync(Guid bookingId, CancellationToken cancellationToken);

    Task<PeopleResult> MyBookingsAsync(CancellationToken cancellationToken);

    Task<PeopleResult> EntitlementsAsync(Guid? companyId, CancellationToken cancellationToken);

    Task<PeopleResult> SetEntitlementAsync(EntitlementWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> IssueConsumableAsync(ConsumableIssueWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> ConsumablesOfAsync(Guid employmentId, CancellationToken cancellationToken);

    Task<PeopleResult> MigrationTemplateAsync(CancellationToken cancellationToken);

    Task<PeopleResult> LinkReportAsync(Guid? companyId, CancellationToken cancellationToken);
}
