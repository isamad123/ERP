using System.Text.Json;

namespace Erp.Kernel.Application.ControlPlane.PlatformConsole;

/// <summary>One database of a customer on the console's environments page (slice S1.63b, FR-KRN-TEN-05): production and its UAT and sandbox copies.</summary>
public sealed record PlatformEnvironmentRow(
    string Code, string CustomerCode, string EnvType, string Status, string DatabaseName, IReadOnlyList<string> Hosts, DateTimeOffset? SourceTakenAt, DateTimeOffset? MaskedAt,
    string? ProfileVersions, DateTimeOffset? ExpiresAt, int AllowlistCount, DateTimeOffset CreatedAt);

/// <summary>What the console asks for a new copy: <c>uat</c> or <c>sandbox</c>, the administrator of the copy, test recipients, host names, a sandbox's days.</summary>
public sealed record PlatformEnvironmentBody(string? Kind, string? AdminEmail, IReadOnlyList<string>? Allowlist, IReadOnlyList<string>? Hosts, int? SandboxDays);

/// <summary>Retiring a copy needs a reason.</summary>
public sealed record PlatformRetireBody(string? Reason);

/// <summary>UAT and sandbox copies made from the console (slice S1.63b, Build item 6). Making one runs in the host's background; its progress is read back.</summary>
public interface IPlatformEnvironments
{
    Task<IReadOnlyList<PlatformEnvironmentRow>> ListAsync(PlatformCaller caller, string? customerCode, CancellationToken cancellationToken);

    Task<PlatformOperationResult> StartCreateAsync(PlatformCaller caller, string customerCode, PlatformEnvironmentBody body, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<PlatformOperationState?> ProgressAsync(PlatformCaller caller, string customerCode, string kind, CancellationToken cancellationToken);

    /// <summary>The masking report of a copy (counts only, never a value); null when there is no such copy.</summary>
    Task<JsonElement?> ReportAsync(PlatformCaller caller, string runtimeCode, CancellationToken cancellationToken);

    Task<PlatformOperationResult> RetireAsync(PlatformCaller caller, string runtimeCode, string? reason, PlatformRequestInfo request, CancellationToken cancellationToken);
}
