using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Kernel.Contracts.Sync;
using Erp.Kernel.Domain.Sync;

namespace Erp.Kernel.Application.Sync;

/// <summary>
/// The date the access engine judges a request by (scoped; slice S1.61b Build item 8, FR-HRM-OFF-04). Unset, it is today. The receipt filter sets the capture date of a
/// phone's queued action before anything in the request asks for a permission, so permissions, data scope and field rules are those in force when the person acted.
/// Once the engine has read the roles the date is fixed: setting it later is a programming error and fails.
/// </summary>
public sealed class AccessAsOf
{
    public DateOnly? Date { get; private set; }

    public bool Frozen { get; private set; }

    public void Set(DateOnly date)
    {
        if (Frozen && Date != date)
        {
            throw new InvalidOperationException("The access date of the request is set before the first access check.");
        }

        Date = date;
    }

    /// <summary>Called by the access engine when it reads the roles.</summary>
    public void Freeze() => Frozen = true;
}

/// <summary>The current phone action (contract <see cref="ICurrentClientAction"/>), bound by the receipt filter (scoped).</summary>
public sealed class CurrentClientAction : ICurrentClientAction
{
    public bool IsPresent { get; private set; }

    public string? Key { get; private set; }

    public string? Command { get; private set; }

    public Guid? DeviceId { get; private set; }

    public Guid? UserId { get; private set; }

    public string? RequestHash { get; private set; }

    public DateTimeOffset ReceivedAt { get; private set; }

    public DateTimeOffset? CapturedAt { get; private set; }

    public DateTimeOffset? DeviceTime { get; private set; }

    public DateTimeOffset EffectiveCaptureAt { get; private set; }

    public bool LateForReview { get; private set; }

    public long? BaseVersion { get; private set; }

    public bool ClockFlagged { get; private set; }

    public int? SkewSeconds { get; private set; }

    /// <summary>The receipt the command recorded in its transaction; null until it records.</summary>
    public ClientActionReceipt? Recorded { get; private set; }

    /// <summary>
    /// True when another copy of this key recorded its receipt first (the unique key of <c>itg.client_actions</c>, review S1.61b H1): this copy's transaction is
    /// rolled back and the filter answers the first copy's receipt.
    /// </summary>
    public bool Superseded { get; private set; }

    public void Bind(string key, string command, Guid deviceId, Guid userId, string requestHash, DateTimeOffset receivedAt, DateTimeOffset? capturedAt, DateTimeOffset? deviceTime,
        DateTimeOffset effectiveCaptureAt, int? skewSeconds, bool lateForReview, long? baseVersion, bool clockFlagged)
    {
        IsPresent = true;
        Key = key;
        Command = command;
        DeviceId = deviceId;
        UserId = userId;
        RequestHash = requestHash;
        ReceivedAt = receivedAt;
        CapturedAt = capturedAt;
        DeviceTime = deviceTime;
        EffectiveCaptureAt = effectiveCaptureAt;
        SkewSeconds = skewSeconds;
        LateForReview = lateForReview;
        BaseVersion = baseVersion;
        ClockFlagged = clockFlagged;
    }

    public void MarkRecorded(ClientActionReceipt receipt) => Recorded = receipt;

    public void MarkSuperseded() => Superseded = true;
}

/// <summary>
/// One module's mobile manifest (<c>Access/mobile-commands.json</c>): the commands that may be sent with an idempotency key and their offline rule, and the sync
/// entities with their conflict rule (slice S1.61b Build items 8 and 9). Registered by the module in both hosts.
/// </summary>
public sealed class MobileManifestSource(string module, string json)
{
    public string Module { get; } = module;

    public string Json { get; } = json;
}

/// <summary>Every module's mobile manifest, read and checked once (a wrong manifest stops the host: an approval must never go offline by mistake).</summary>
public sealed class MobileCommandCatalog
{
    private readonly Dictionary<string, MobileCommandSpec> _commands = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SyncEntitySpec> _entities = new(StringComparer.Ordinal);

    public MobileCommandCatalog(IEnumerable<MobileManifestSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var commands = new List<MobileCommandSpec>();
        var entities = new List<SyncEntitySpec>();
        foreach (var source in sources)
        {
            var (c, e) = Parse(source.Json);
            commands.AddRange(c);
            entities.AddRange(e);
        }

        var problems = MobileManifestRules.Problems(commands, entities);
        if (problems.Count > 0)
        {
            throw new InvalidOperationException("Mobile command manifests are not valid: " + string.Join("; ", problems));
        }

        foreach (var c in commands)
        {
            _commands[c.Code] = c;
        }

        foreach (var e in entities)
        {
            _entities[e.Code] = e;
        }
    }

    public IReadOnlyCollection<MobileCommandSpec> Commands => _commands.Values;

    public IReadOnlyCollection<SyncEntitySpec> Entities => _entities.Values;

    public MobileCommandSpec? Command(string code) => _commands.GetValueOrDefault(code);

    public SyncEntitySpec? Entity(string code) => _entities.GetValueOrDefault(code);

    /// <summary>Reads a manifest: <c>{"commands": [{code, kind, offline, review, requiresEmployment, entity}], "entities": [{code, conflict, fields}]}</c>.</summary>
    public static (IReadOnlyList<MobileCommandSpec> Commands, IReadOnlyList<SyncEntitySpec> Entities) Parse(string json)
    {
        var root = JsonNode.Parse(json) as JsonObject ?? throw new InvalidOperationException("A mobile manifest is a JSON object.");
        var commands = (root["commands"] as JsonArray ?? []).OfType<JsonObject>().Select(o => new MobileCommandSpec(
            (string?)o["code"] ?? string.Empty,
            (string?)o["kind"] ?? string.Empty,
            (bool?)o["offline"] ?? false,
            (bool?)o["review"] ?? false,
            (bool?)o["requiresEmployment"] ?? false,
            (string?)o["entity"])).ToList();
        var entities = (root["entities"] as JsonArray ?? []).OfType<JsonObject>().Select(o => new SyncEntitySpec(
            (string?)o["code"] ?? string.Empty,
            (string?)o["conflict"] ?? ConflictRules.ServerWins,
            (o["fields"] as JsonArray ?? []).Select(f => (string?)f).Where(f => !string.IsNullOrEmpty(f)).Select(f => f!).ToList())).ToList();
        return (commands, entities);
    }
}

/// <summary>
/// What the receipt filter asks about a request (all text exactly as the phone sent it). <paramref name="RequestHash"/> is the keyed hash the receipt keeps (slice S1.64c,
/// review S1.64b L1, R-970); <paramref name="LegacyRequestHash"/> is the unkeyed hash receipts written before it kept, used only to recognise a retry of such a receipt.
/// <paramref name="ReceivedAt"/> is when the request reached the server, before it waited for a lane: the phone's clock is compared with it (review S1.76c M1); null means now.
/// </summary>
public sealed record ClientActionRequest(string Command, string Key, string RequestHash, string? CapturedAt, string? DeviceTime, string? IfMatch, string? LegacyRequestHash = null,
    DateTimeOffset? ReceivedAt = null);

/// <summary>The receipt filter's answer before the command runs, and after it (<see cref="ClientActionAdmissionKind.Proceed"/>: send the command's answer as it is).</summary>
public sealed record ClientActionAdmission(ClientActionAdmissionKind Kind, int Status, string? ErrorKey, ClientActionReceipt? Receipt)
{
    public static ClientActionAdmission Proceed { get; } = new(ClientActionAdmissionKind.Proceed, 0, null, null);
}

public enum ClientActionAdmissionKind
{
    /// <summary>Run the command.</summary>
    Proceed,

    /// <summary>Answer the stored first result (a retry, or a rejection the filter recorded itself).</summary>
    Answer,

    /// <summary>Refused without a receipt (the request itself is not valid): the same request is refused again.</summary>
    Refuse,
}

/// <summary>
/// The receipt filter's work (slice S1.61b Build items 7 and 8), used by the API pipeline around a mobile command sent with an idempotency key: answer a repeat,
/// judge the timing and the employment at capture, bind <see cref="CurrentClientAction"/> and the access date; after the command, answer the first copy's receipt
/// when another copy recorded first, record a refusal the command did not record, and fail when it answered success without a receipt. No database connection is
/// held across the command (review S1.61b H1): parallel copies of one key are kept apart by the receipt's unique key, so only one copy's transaction commits.
/// </summary>
public interface IClientActionGate
{
    Task<ClientActionAdmission> AdmitAsync(ClientActionRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// After the command answered <paramref name="status"/> (its problem title in <paramref name="errorKey"/>): <see cref="ClientActionAdmissionKind.Proceed"/> when the
    /// answer may go out as it is, otherwise the stored answer of the key or a refusal.
    /// </summary>
    Task<ClientActionAdmission> CompleteAsync(int status, string? errorKey, CancellationToken cancellationToken);
}

/// <summary>Writes a receipt in the caller's open transaction; shared by the commands' <see cref="IClientActions"/> and the filter's own rejections.</summary>
public static class ClientActionAnswers
{
    public static string OutcomeText(ClientActionOutcome outcome) => outcome switch
    {
        ClientActionOutcome.Accepted => ClientActionOutcomes.Accepted,
        ClientActionOutcome.Rejected => ClientActionOutcomes.Rejected,
        ClientActionOutcome.InReview => ClientActionOutcomes.InReview,
        ClientActionOutcome.Duplicate => ClientActionOutcomes.Duplicate,
        ClientActionOutcome.Conflict => ClientActionOutcomes.Conflict,
        _ => throw new ArgumentOutOfRangeException(nameof(outcome)),
    };

    /// <summary>The JSON a receipt is answered as (camelCase), so the first answer and its replays read the same.</summary>
    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web);
}

// ------------------------------------------------------------------ delta sync

/// <summary>One page of a delta sync answer (FR-KRN-SYN-02, API-09): the rows (with <c>removed</c> tombstones), the token to continue, whether more follow and whether the phone must drop its copy first.</summary>
public sealed record SyncPage(string Entity, bool Reset, IReadOnlyList<SyncRowView> Rows, string Token, bool HasMore, DateTimeOffset ServerTime);

public sealed record SyncRowView(Guid Id, DateTimeOffset ChangedAt, bool Removed, JsonObject? Data);

/// <summary>A refusal of a sync, upload or push-token call: the status and the localization key the app maps to text.</summary>
public sealed class SyncRequestException(int status, string errorKey) : Exception(errorKey)
{
    public int Status { get; } = status;

    public string ErrorKey { get; } = errorKey;
}

/// <summary>The delta sync of the signed-in phone (slice S1.61b Build item 9).</summary>
public interface ISyncService
{
    /// <summary>The entities the caller's modules offer and whether the caller may sync each.</summary>
    Task<IReadOnlyList<SyncEntityView>> EntitiesAsync(CancellationToken cancellationToken);

    Task<SyncPage> PageAsync(string entity, string? token, int? limit, CancellationToken cancellationToken);

    /// <summary>The receipts of the phone's own actions by key (the app asks after a lost answer); at most 100 keys.</summary>
    Task<IReadOnlyList<ClientActionReceipt>> ReceiptsAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken);
}

public sealed record SyncEntityView(string Entity, string Conflict, bool Allowed, int PageSize);

// ------------------------------------------------------------------ chunked uploads

public sealed record UploadOpenRequest(string? OwnerType, Guid? OwnerId, string? FileName, string? DocumentType, bool IsSensitive, long Size, string? Sha256);

/// <summary>A chunked upload as the phone sees it: what to send next (FR-KRN-SYN-07: resume from the first missing chunk).</summary>
public sealed record UploadView(Guid Id, string Status, long DeclaredSize, int ChunkSize, int ChunkCount, long ReceivedBytes, IReadOnlyList<int> Missing,
    DateTimeOffset ExpiresAt, Guid? FileId, string? EndReason);

/// <summary>Chunked, resumable uploads of the signed-in phone (slice S1.61b Build item 10; FR-KRN-DOC-13, FR-HRM-OFF-13).</summary>
public interface IUploadService
{
    /// <summary>The command <see cref="SyncCodes.UploadOpenCommand"/>: opens an upload and records its receipt in the same transaction.</summary>
    Task<(UploadView Upload, ClientActionReceipt Receipt)> OpenAsync(UploadOpenRequest request, CancellationToken cancellationToken);

    Task<UploadView> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Stores chunk <paramref name="index"/> (idempotent by number and checksum).</summary>
    Task<UploadView> PutChunkAsync(Guid id, int index, string? sha256, byte[] content, CancellationToken cancellationToken);

    /// <summary>Checks size and SHA-256 of the whole file and hands it to the attachment service; a second call answers the same file.</summary>
    Task<UploadView> CompleteAsync(Guid id, CancellationToken cancellationToken);

    Task<UploadView> AbortAsync(Guid id, CancellationToken cancellationToken);
}

// ------------------------------------------------------------------ push tokens and sync health

public sealed record PushTokenRequest(string? Provider, string? Token);

/// <summary>A push token as its owner sees it: never the token itself.</summary>
public sealed record PushTokenView(Guid Id, string Provider, string Status, DateTimeOffset RegisteredAt, DateTimeOffset? LastUsedAt);

/// <summary>Push tokens of the signed-in phone (slice S1.61b Build item 11; FR-KRN-NTF-08, FR-HRM-NTF-15).</summary>
public interface IPushTokenService
{
    /// <summary>Registers or replaces the phone's token of the provider; the same token on another phone or person is ended there.</summary>
    Task<PushTokenView> PutAsync(PushTokenRequest request, CancellationToken cancellationToken);

    Task<IReadOnlyList<PushTokenView>> MineAsync(CancellationToken cancellationToken);

    /// <summary>Ends the phone's token of the provider (sign-out of push on the phone).</summary>
    Task<bool> RemoveAsync(string provider, CancellationToken cancellationToken);
}

/// <summary>
/// Sync health of the bound customer (FR-KRN-SYN-08): failures, phones behind, conflicts and phones not seen. The counts need the job centre's read permission;
/// the list of phones names people, so it is filled only for a caller with <c>iam.devices.read</c> and only with the phones of that grant's data scope
/// (<see cref="DeviceDetails"/> false otherwise; review S1.61b M2).
/// </summary>
public sealed record SyncHealthView(
    DateTimeOffset Since,
    int StaleDays,
    IReadOnlyDictionary<string, int> OutcomesSince,
    int Rejected,
    int Conflicts,
    int InReview,
    int PhonesBehind,
    int PhonesNotSeen,
    int UnconfirmedWipes,
    int OpenUploads,
    int ExpiredUploads,
    int PushQueued,
    int PushFailed,
    int PushTokensEnded,
    IReadOnlyList<SyncHealthDevice> Devices,
    IReadOnlyList<SyncHealthError> TopErrors,
    bool DeviceDetails);

public sealed record SyncHealthDevice(Guid DeviceId, Guid UserId, string? UserName, string Platform, string AppVersion, string TrustState, DateTimeOffset LastSeenAt,
    DateTimeOffset? LastSyncAt, int? ClockSkewSeconds, int Rejected, int Conflicts, string Problem);

public sealed record SyncHealthError(string ErrorCode, int Count);

public interface ISyncHealth
{
    Task<SyncHealthView> ReadAsync(CancellationToken cancellationToken);
}

// ------------------------------------------------------------------ rate limits

/// <summary>A rate decision for one phone request: allowed, or refused by the named limit (<c>device</c>, <c>user</c>, <c>tenant</c>) with the seconds to wait.</summary>
public sealed record MobileRateDecision(bool Allowed, int RetryAfterSeconds, string? Dimension)
{
    public static MobileRateDecision Yes { get; } = new(true, 0, null);
}

/// <summary>Rate limits of phones per phone, person and customer (slice S1.61b Build item 6; FR-HRM-API-07, MSEC-08).</summary>
public interface IMobileRateLimiter
{
    Task<MobileRateDecision> TryAcquireAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken);
}

/// <summary>
/// The lanes of phone writes (S1.76c, R-1812): on each API host only a few writes of one customer's phones run at a time; the others wait here, holding no database connection. A write holds one
/// connection for its transaction (and, once it saved, the customer's audit lock) and may need another one for a permission or a setting. Without the lanes a burst of phones coming back at once took
/// every connection of the customer's pool: each held one and waited for the next until it timed out.
/// </summary>
public interface IPhoneWriteLanes
{
    /// <summary>Waits for a free lane; null when none came free in time (the phone is told to try again later). Dispose the lane when the answer is ready.</summary>
    Task<IDisposable?> EnterAsync(string tenantCode, PhoneWriteKind kind, CancellationToken cancellationToken);
}

/// <summary>What a phone's write does in its lane.</summary>
public enum PhoneWriteKind
{
    /// <summary>A command: a punch, a task's step, a request.</summary>
    Command,

    /// <summary>A write that may take long (the end of an upload waits for the virus scan): only some of the lanes, so commands always have one left (review S1.76c L4).</summary>
    Lengthy,
}

/// <summary>
/// The hash a receipt keeps of its request (slice S1.64c, review S1.64b L1, R-970): an HMAC with the customer's data key (the field encryptor's blind index under its own
/// purpose), written <c>k1:</c> and the hex digits. Without the key the body cannot be recovered from the row by trying values, even when it holds few possible values
/// (a position near a known site). Receipts written before keep their unkeyed SHA-256 (no prefix) until the purge job removes them.
/// </summary>
public static class RequestHashes
{
    public const string KeyedPrefix = "k1:";
    public const string Purpose = "itg.client_actions.request_hash";

    public static string Keyed(Erp.BuildingBlocks.Application.Security.IFieldEncryptor encryptor, ReadOnlySpan<byte> material)
    {
        ArgumentNullException.ThrowIfNull(encryptor);
        return KeyedPrefix + Convert.ToHexStringLower(encryptor.BlindIndex(material, Purpose));
    }
}
