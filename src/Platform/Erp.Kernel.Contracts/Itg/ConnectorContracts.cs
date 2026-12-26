using Erp.BuildingBlocks.Contracts.Security;

namespace Erp.Kernel.Contracts.Itg;

/// <summary>
/// The connector manager (slice S1.74d, FR-ADM-INT-03, R-1522, R-2077, R-2078). Seeing the catalogue is the existing <c>itg.connectors.read</c>; asking for a health check is <see cref="Check"/>, which the shipped
/// integration role holds through <c>itg.connectors.*</c>.
/// </summary>
public static class ConnectorPermissions
{
    public const string Read = "itg.connectors.read";
    public const string Check = "itg.connectors.check";

    public static IReadOnlyList<PermissionDefinition> All { get; } = [new(Check, "itg", "permissions.itg.connectors.check", false)];
}

public static class ConnectorCodes
{
    public const string CheckJob = "kernel.connector_check";

    /// <summary>The groups of FR-ADM-INT-03, in the order they are shown. A group the product ships no connector for is listed empty.</summary>
    public static IReadOnlyList<string> Groups { get; } = ["banks", "tax_portals", "e_invoicing", "biometric_devices", "messaging", "accounting_export", "file_exchange"];
}

/// <summary>Results of a health check.</summary>
public static class ConnectorOutcomes
{
    public const string Ok = "ok";
    public const string Failed = "failed";
    public const string NotConfigured = "not_configured";

    /// <summary>The connector failed several times in a row and is being left alone for now (its circuit breaker is open).</summary>
    public const string Paused = "paused";

    /// <summary>This is a test copy, which reaches no outside system.</summary>
    public const string Blocked = "blocked";
}

/// <summary>One value of a connector's configuration form. A secret is never shown, only whether one is stored.</summary>
/// <param name="Name">The value's name in <see cref="ConnectorInstance.Values"/>.</param>
/// <param name="LabelKey">Localization key.</param>
/// <param name="Type"><c>text</c>, <c>number</c>, <c>choice</c> or <c>secret</c>.</param>
/// <param name="Required">Whether the connector works without it.</param>
public sealed record ConnectorField(string Name, string LabelKey, string Type, bool Required);

/// <summary>A connector the product ships.</summary>
/// <param name="Code">Its code in the catalogue.</param>
/// <param name="Group">One of <see cref="ConnectorCodes.Groups"/>.</param>
/// <param name="SetBy">Who fills in the form: <c>operator</c> (a command on the server, because it holds a secret and an address together) or <c>screen</c>.</param>
/// <param name="ManagePath">The screen, when <paramref name="SetBy"/> is <c>screen</c>.</param>
/// <param name="CanCheck">Whether there is an outside system to check.</param>
/// <param name="Fields">The form.</param>
public sealed record ConnectorDescription(string Code, string Group, string SetBy, string? ManagePath, bool CanCheck, IReadOnlyList<ConnectorField> Fields);

/// <summary>A configured connector.</summary>
/// <param name="Id">The row of <c>itg.connectors</c>; null when the operator configures it for the whole installation.</param>
/// <param name="Name">The customer's name for it, or null (the screen shows the catalogue's name).</param>
/// <param name="Status"><c>active</c>, <c>disabled</c> or <c>error</c>.</param>
/// <param name="Values">The values of the form that are not secret.</param>
/// <param name="SecretStored">Whether its secret is stored; null when it has none.</param>
/// <param name="LastRunAt">When it last did its work, or null.</param>
public sealed record ConnectorInstance(Guid? Id, string? Name, string Status, IReadOnlyDictionary<string, string?> Values, bool? SecretStored, DateTimeOffset? LastRunAt);

/// <summary>The result of a check: an outcome of <see cref="ConnectorOutcomes"/> and a localization key, never an address, a secret or the other system's own words.</summary>
public sealed record ConnectorCheckResult(string Outcome, string? ErrorKey = null);

/// <summary>A connector the product ships; each module registers its own in both hosts. The API host describes and lists, the worker host checks.</summary>
public interface IConnectorProvider
{
    ConnectorDescription Description { get; }

    Task<IReadOnlyList<ConnectorInstance>> InstancesAsync(CancellationToken cancellationToken);

    /// <summary>The real check of the connection. It sends no business data. A test copy answers <see cref="ConnectorOutcomes.Blocked"/>.</summary>
    Task<ConnectorCheckResult> CheckAsync(Guid? instanceId, CancellationToken cancellationToken);
}

public sealed record ConnectorEventView(string Code, Guid? ConnectorId, DateTimeOffset At, string Outcome, string? ErrorKey, Guid RequestedBy, string? RequestedByName);

public sealed record ConnectorInstanceView(Guid? Id, string? Name, string Status, IReadOnlyDictionary<string, string?> Values, bool? SecretStored, DateTimeOffset? LastRunAt, ConnectorEventView? LastCheck);

public sealed record ConnectorView(string Code, string NameKey, string SetBy, string? ManagePath, bool CanCheck, IReadOnlyList<ConnectorField> Fields, IReadOnlyList<ConnectorInstanceView> Instances);

public sealed record ConnectorGroupView(string Code, string NameKey, IReadOnlyList<ConnectorView> Connectors);

public interface IConnectorManager
{
    Task<IReadOnlyList<ConnectorGroupView>> CatalogueAsync(CancellationToken cancellationToken);

    /// <summary>Asks the worker for a check; its result is the newest event.</summary>
    Task RequestCheckAsync(string code, Guid? connectorId, CancellationToken cancellationToken);

    Task<IReadOnlyList<ConnectorEventView>> EventsAsync(string code, Guid? connectorId, int limit, CancellationToken cancellationToken);
}

public sealed class ConnectorException(int status, string errorKey) : Exception(errorKey)
{
    public const string NotFound = "errors.connector.not_found";
    public const string NoCheck = "errors.connector.no_check";
    public const string CheckWaiting = "errors.connector.check_waiting";

    public int Status { get; } = status;

    public string ErrorKey { get; } = errorKey;
}
