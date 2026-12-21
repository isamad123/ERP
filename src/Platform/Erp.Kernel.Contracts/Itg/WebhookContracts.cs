using Erp.BuildingBlocks.Contracts.Security;

namespace Erp.Kernel.Contracts.Itg;

/// <summary>
/// Permissions of the webhook manager (slice S1.74b, FR-KRN-INT-02, R-1519). Reading the endpoints, their deliveries and attempts is the generated
/// <c>itg.webhook_*.read</c>; changing an endpoint, sending a test and replaying a dead delivery is <see cref="Manage"/>, which is sensitive: an endpoint
/// receives the customer's event notices and its secret is shown once.
/// </summary>
public static class WebhookPermissions
{
    public const string Manage = "itg.webhooks.manage";

    public static IReadOnlyList<PermissionDefinition> All { get; } = [new(Manage, "itg", "permissions.itg.webhooks.manage", true)];
}

/// <summary>Codes of the webhook feature.</summary>
public static class WebhookCodes
{
    public const string SendJob = "kernel.webhook_send";
    public const string ConsumerName = "itg.webhooks";
    public const string Table = "itg.webhook_endpoints";

    /// <summary>The header names of a delivery (the receiver verifies the signature with the secret it was shown).</summary>
    public const string SignatureHeader = "X-Erp-Signature";
    public const string TimestampHeader = "X-Erp-Timestamp";
    public const string EventHeader = "X-Erp-Event";
    public const string DeliveryHeader = "X-Erp-Delivery";

    /// <summary>The pseudo event of a test delivery; it carries no data.</summary>
    public const string TestEvent = "webhook.test";
}

/// <summary>A webhook endpoint as shown: never the secret, only that one exists and its version.</summary>
public sealed record WebhookEndpointView(Guid Id, string Name, string Url, IReadOnlyList<string> EventCodes, string Status, int SecretVersion, int ConsecutiveFailures,
    string? DisabledReason, DateTimeOffset? LastSuccessAt, DateTimeOffset? LastFailureAt, DateTimeOffset CreatedAt);

public sealed record WebhookCreateRequest(string Name, string Url, IReadOnlyList<string> EventCodes);

public sealed record WebhookChangeRequest(string? Name, string? Url, IReadOnlyList<string>? EventCodes);

/// <summary>The answer of create and of rotate: the signing secret, shown this once.</summary>
public sealed record WebhookSecret(Guid Id, string Secret, int SecretVersion);

/// <summary>An event a customer may subscribe to: its code and the fields its payload carries.</summary>
public sealed record WebhookEventOption(string Code, IReadOnlyList<string> Fields);

public sealed record WebhookDeliveryView(Guid Id, Guid EndpointId, Guid EventId, string EventCode, string Status, int Attempts, DateTimeOffset? NextAttemptAt, int? LastHttpStatus,
    string? LastErrorKey, DateTimeOffset? DeliveredAt, Guid? ReplayOfId, DateTimeOffset CreatedAt);

public sealed record WebhookAttemptView(int AttemptNo, DateTimeOffset AttemptedAt, int? HttpStatus, string? ErrorKey, int? DurationMs);

public interface IWebhookService
{
    Task<IReadOnlyList<WebhookEventOption>> EventOptionsAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<WebhookEndpointView>> ListAsync(CancellationToken cancellationToken);

    Task<WebhookSecret> CreateAsync(WebhookCreateRequest request, CancellationToken cancellationToken);

    Task<WebhookEndpointView> ChangeAsync(Guid id, WebhookChangeRequest request, CancellationToken cancellationToken);

    Task<WebhookSecret> RotateSecretAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Switches an endpoint on again after it was switched off (by a person or by repeated failures); the failure count starts again.</summary>
    Task<WebhookEndpointView> EnableAsync(Guid id, CancellationToken cancellationToken);

    Task<WebhookEndpointView> DisableAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Queues one delivery of the event <see cref="WebhookCodes.TestEvent"/>, which carries no data.</summary>
    Task<WebhookDeliveryView> TestAsync(Guid id, CancellationToken cancellationToken);

    Task<IReadOnlyList<WebhookDeliveryView>> DeliveriesAsync(Guid endpointId, string? status, int limit, CancellationToken cancellationToken);

    Task<IReadOnlyList<WebhookAttemptView>> AttemptsAsync(Guid deliveryId, CancellationToken cancellationToken);

    /// <summary>Queues a new delivery of the same event and payload for a dead delivery (the dead one stays as it is, naming the replay).</summary>
    Task<WebhookDeliveryView> ReplayAsync(Guid deliveryId, CancellationToken cancellationToken);
}

public sealed class WebhookException(int status, string errorKey) : Exception(errorKey)
{
    public const string NotFound = "errors.webhook.not_found";
    public const string NameInvalid = "errors.webhook.name_invalid";
    public const string UrlInvalid = "errors.webhook.url_invalid";
    public const string EventsInvalid = "errors.webhook.events_invalid";
    public const string NotDead = "errors.webhook.not_dead";
    public const string Disabled = "errors.webhook.disabled";
    public const string Duplicate = "errors.webhook.name_taken";

    public int Status { get; } = status;

    public string ErrorKey { get; } = errorKey;
}
