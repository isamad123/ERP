using System.Text.Json;
using Erp.BuildingBlocks.Contracts.Security;

namespace Erp.Kernel.Contracts.Metadata;

/// <summary>Permissions of custom objects (FR-KRN-MET-10). An object may narrow reading and writing of its records further, to named roles.</summary>
public static class CustomObjectPermissions
{
    public const string Manage = "cfg.custom_objects.manage";
    public const string Read = "cfg.custom_objects.read";
    public const string RecordsRead = "cfg.custom_records.read";
    public const string RecordsWrite = "cfg.custom_records.write";

    public static IReadOnlyList<PermissionDefinition> All { get; } =
    [
        new(Read, "cfg", "permissions.cfg.custom_objects.read", false),
        new(Manage, "cfg", "permissions.cfg.custom_objects.manage", false),
        new(RecordsRead, "cfg", "permissions.cfg.custom_records.read", false),
        new(RecordsWrite, "cfg", "permissions.cfg.custom_records.write", false),
    ];
}

/// <summary>
/// One field of a custom object. The types are those of custom fields that carry a value (text, long_text, number, decimal, date, bool, choice) and
/// <c>reference</c>, a record of the custom object named in <see cref="Reference"/>. <see cref="Settings"/> are the custom field settings of the type.
/// </summary>
public sealed record CustomObjectField(string Key, string Type, Dictionary<string, string> Label, bool Required = false, JsonElement? Settings = null,
    IReadOnlyList<CustomOption>? Options = null, string? Reference = null);

public sealed record CustomObjectWrite(string? Code, Dictionary<string, string> Name, IReadOnlyList<CustomObjectField> Fields,
    IReadOnlyList<string>? ReadRoles = null, IReadOnlyList<string>? WriteRoles = null, string? Status = null, long? RowVersion = null);

public sealed record CustomObjectView(Guid Id, string Code, IReadOnlyDictionary<string, string> Name, IReadOnlyList<CustomObjectField> Fields,
    IReadOnlyList<string> ReadRoles, IReadOnlyList<string> WriteRoles, string Status, long RowVersion);

public sealed record CustomRecordWrite(Guid? CompanyId, Dictionary<string, JsonElement> Values, long? RowVersion = null);

public sealed record CustomRecordView(Guid Id, Guid CompanyId, string Number, IReadOnlyDictionary<string, JsonElement> Values, long RowVersion);

public sealed record CustomRecordPage(IReadOnlyList<CustomRecordView> Items, int Total);

/// <summary>Custom objects and their records; refusals are <see cref="MetadataRefusedException"/>.</summary>
public interface ICustomObjectService
{
    Task<IReadOnlyList<CustomObjectView>> ListAsync(CancellationToken cancellationToken);

    Task<CustomObjectView> GetAsync(string code, CancellationToken cancellationToken);

    Task<CustomObjectView> CreateAsync(CustomObjectWrite write, CancellationToken cancellationToken);

    Task<CustomObjectView> ChangeAsync(string code, CustomObjectWrite write, CancellationToken cancellationToken);

    Task<CustomRecordPage> RecordsAsync(string code, Guid companyId, int offset, int limit, CancellationToken cancellationToken);

    Task<CustomRecordView> RecordAsync(string code, Guid id, CancellationToken cancellationToken);

    Task<CustomRecordView> AddRecordAsync(string code, CustomRecordWrite write, CancellationToken cancellationToken);

    Task<CustomRecordView> ChangeRecordAsync(string code, Guid id, CustomRecordWrite write, CancellationToken cancellationToken);

    Task RemoveRecordAsync(string code, Guid id, long rowVersion, CancellationToken cancellationToken);
}
