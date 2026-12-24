using System.Data.Common;

namespace Erp.Kernel.Contracts.Sync;

/// <summary>
/// Marks an endpoint as a mobile command of a module's manifest (<c>Access/mobile-commands.json</c>, slice S1.61b Build items 7 and 8). The kernel's receipt
/// filter runs before it when a phone sends <c>Idempotency-Key</c>: it answers a repeat with the first result, judges the capture time against the backdating window
/// and the command's offline rule, and makes the request's permissions, data scope and field rules those in force at the capture date (FR-HRM-OFF-04). The
/// endpoint itself is the same one browsers and other clients call (FR-HRM-API-14); without a key it runs as an ordinary call.
/// </summary>
public sealed record MobileCommandMetadata(string Command);

/// <summary>
/// Marks a sync endpoint (<c>/api/sync/*</c>, <c>/api/ntf/push-tokens</c>) for the tenant-isolation suite: <see cref="Kind"/> is <c>device</c> (acts only for the
/// signed-in phone) or <c>catalog</c> (an administrator's read of the bound customer, needing <see cref="Permission"/>).
/// </summary>
public sealed record SyncEndpointMetadata(string Kind, string? Permission);

/// <summary>Names shared by the kernel's sync machinery and the modules (slice S1.61b).</summary>
public static class SyncCodes
{
    public const string IdempotencyKeyHeader = "Idempotency-Key";
    public const string CapturedAtHeader = "X-Captured-At";
    public const string DeviceTimeHeader = "X-Device-Time";
    public const string ReceivedAtHeader = "X-Received-At";
    public const string ReplayedHeader = "Idempotent-Replayed";

    /// <summary>The conflict refusal a command answers with its receipt (409).</summary>
    public const string ConflictError = "errors.sync.conflict";

    /// <summary>The permission of the administrators' sync health page.</summary>
    public const string HealthPermission = "job.runs.read";

    public const string PurgeJob = "kernel.client_action_purge";
    public const string UploadExpiryJob = "kernel.upload_expiry";
    public const string PushSendJob = "kernel.push_send";

    /// <summary>The kernel's own commands: opening a chunked upload is a retried write with a receipt.</summary>
    public const string UploadOpenCommand = "sync.upload.open";
}

/// <summary>The outcome a command records for a phone's action (FR-HRM-API-09: accepted, rejected with reason, in review).</summary>
public enum ClientActionOutcome
{
    Accepted,
    Rejected,
    InReview,

    /// <summary>The module found the same thing already recorded under another key (duplicate window, OFF-06).</summary>
    Duplicate,

    /// <summary>The record changed since the phone read it and the entity's rule did not let the change through.</summary>
    Conflict,
}

/// <summary>What a command reports for the action it handled: the outcome, the HTTP status it answers, its reference and its refusal key.</summary>
public sealed record ClientActionResult(ClientActionOutcome Outcome, int Status, string? ResultRef = null, string? ErrorCode = null)
{
    public static ClientActionResult Accepted(string? resultRef, int status = 200) => new(ClientActionOutcome.Accepted, status, resultRef);
}

/// <summary>
/// The answer of a command sent with an idempotency key, the same for the first call and every retry (<see cref="Replayed"/> tells them apart): the outcome, the
/// result reference or refusal key, the server's receipt time and the phone's capture and device times kept apart (FR-HRM-API-04, OFF-08, GHR-13).
/// </summary>
public sealed record ClientActionReceipt(
    string? Key,
    string Command,
    string Outcome,
    string? ResultRef,
    string? ErrorCode,
    DateTimeOffset ReceivedAt,
    DateTimeOffset? CapturedAt,
    DateTimeOffset? DeviceTime,
    bool ClockFlagged,
    string? ConflictRule,
    IReadOnlyList<string>? Choices,
    bool Replayed);

/// <summary>
/// The phone's action the request carries, bound by the receipt filter before the command runs (scoped). <see cref="IsPresent"/> is false for a call without an
/// idempotency key (a browser, an API client, or a phone's ordinary online call): the command then runs as usual and nothing is recorded.
/// </summary>
public interface ICurrentClientAction
{
    bool IsPresent { get; }

    string? Key { get; }

    string? Command { get; }

    Guid? DeviceId { get; }

    DateTimeOffset ReceivedAt { get; }

    DateTimeOffset? CapturedAt { get; }

    DateTimeOffset? DeviceTime { get; }

    /// <summary>The capture time in the server's time (the phone's clock difference taken out); the receipt time when the phone sent none.</summary>
    DateTimeOffset EffectiveCaptureAt { get; }

    /// <summary>The action came after the backdating window and the customer sends such actions to review: the command keeps it for review and records <see cref="ClientActionOutcome.InReview"/>.</summary>
    bool LateForReview { get; }

    /// <summary>The version of the record the phone read (<c>If-Match</c>), for the entity's conflict rule.</summary>
    long? BaseVersion { get; }

    bool ClockFlagged { get; }
}

/// <summary>The decision of an entity's conflict rule on the current action (slice S1.61b Build item 9; FR-KRN-SYN-04).</summary>
public sealed record ConflictOutcome(bool Apply, string Rule, IReadOnlyList<string> Fields, IReadOnlyList<string> ConflictingFields);

/// <summary>
/// What a command asks of the receipt machinery (slice S1.61b Build items 7 to 9). <see cref="RecordAsync"/> writes the receipt in the command's own transaction, so
/// the action and its receipt commit together or not at all, and returns the receipt the command answers. A command of the manifest that answers success without
/// recording fails loudly (500), and the action it committed may then run again on the phone's retry, so every command records (review S1.61b L1).
/// <para>Parallel copies of one key may run the command at the same time (no lock is held across it, review S1.61b H1): the copy that writes its receipt second
/// waits for the first copy's transaction and then gets <see cref="ClientActionSupersededException"/>. The command must let it pass (never catch it, never commit
/// after it): its transaction is rolled back and the filter answers the first copy's receipt. So everything a command does must be in its transaction
/// (events through the outbox); work outside it may happen once per copy.</para>
/// </summary>
public interface IClientActions
{
    Task<ClientActionReceipt> RecordAsync(DbTransaction transaction, ClientActionResult result, CancellationToken cancellationToken);

    /// <summary>
    /// The entity's declared conflict rule applied to the current action: <paramref name="currentVersion"/> is the record's version now, <paramref name="changedFields"/>
    /// the fields the phone changes and <paramref name="serverChangedFields"/> those changed on the server since the phone's version (null when unknown).
    /// </summary>
    ConflictOutcome ResolveConflict(string entity, long currentVersion, IReadOnlyCollection<string> changedFields, IReadOnlyCollection<string>? serverChangedFields);
}

/// <summary>
/// One push message as a provider adapter receives it: the token, a title key and a link only (no personal or salary data, FR-HRM-NTF-06).
/// <paramref name="NotificationId"/> (S1.77b, CR-156, additive) is the queued message's id, the same on every retry: the push relay sends one id at most once.
/// </summary>
public sealed record PushMessage(string Token, string TitleKey, string? Link, string Language, Guid? NotificationId = null);

/// <summary>A provider's answer for one message.</summary>
public enum PushDelivery
{
    Delivered,

    /// <summary>The provider says the token is not valid (malformed, wrong project): the token ends.</summary>
    InvalidToken,

    /// <summary>The provider says the app was removed or the token unregistered: the token ends.</summary>
    Unregistered,

    /// <summary>A temporary failure: tried again later.</summary>
    Retry,

    /// <summary>
    /// The provider takes no messages now (a rate limit, or its breaker is open) and did not look at this one: the message stays queued as it was and no try is counted (S1.76c, R-1813, additive).
    /// </summary>
    Busy,
}

/// <summary>
/// A push provider adapter (slice S1.61b Build item 11; FR-KRN-NTF-08): chosen by configuration, never hard-coded. No adapter ships in this slice (no provider
/// account is created, R-716); a host that sends push registers one, and a token names the adapter's <see cref="Code"/>.
/// </summary>
public interface IPushProvider
{
    string Code { get; }

    Task<PushDelivery> SendAsync(PushMessage message, CancellationToken cancellationToken);
}

/// <summary>
/// Thrown by <see cref="IClientActions.RecordAsync"/> when another copy of the same phone and idempotency key recorded its receipt first (review S1.61b H1). The
/// command's transaction can no longer commit; the receipt filter answers the first copy's receipt instead.
/// </summary>
public sealed class ClientActionSupersededException : Exception
{
    public ClientActionSupersededException()
        : base("Another copy of this phone action recorded its receipt first.")
    {
    }

    public ClientActionSupersededException(string message)
        : base(message)
    {
    }

    public ClientActionSupersededException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
