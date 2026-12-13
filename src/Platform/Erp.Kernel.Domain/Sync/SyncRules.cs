using System.Text.RegularExpressions;

namespace Erp.Kernel.Domain.Sync;

/// <summary>Outcomes of a phone's action as its receipt records them (slice S1.61b Build items 7 to 9; FR-HRM-API-09, OFF-05).</summary>
public static class ClientActionOutcomes
{
    public const string Accepted = "accepted";
    public const string Rejected = "rejected";

    /// <summary>Received and kept, waiting for a person to decide (a late capture its module allows to review, or a module's own review).</summary>
    public const string InReview = "in_review";

    /// <summary>The module found the same thing already recorded under another key (a duplicate window, OFF-06); the result names the first one.</summary>
    public const string Duplicate = "duplicate";

    /// <summary>The record changed on the server since the phone read it and the entity's rule did not let the change through (SYN-04, OFF-07).</summary>
    public const string Conflict = "conflict";

    public static IReadOnlyList<string> All { get; } = [Accepted, Rejected, InReview, Duplicate, Conflict];
}

/// <summary>Kinds of a module's mobile command (slice S1.61b Build item 8; FR-KRN-SYN-06): approvals and money are never completed offline.</summary>
public static class MobileCommandKinds
{
    /// <summary>A capture of something the person did (a punch, a task step, a photograph): may be queued offline when the manifest says so.</summary>
    public const string Capture = "capture";

    /// <summary>A request or draft the person makes (leave, a profile change): may be queued offline when the manifest says so.</summary>
    public const string Request = "request";

    /// <summary>A decision on someone's request: always confirmed by the server (12D.1, FR-KRN-SYN-06).</summary>
    public const string Approval = "approval";

    /// <summary>Anything with financial effect: always confirmed by the server (FR-KRN-SYN-06).</summary>
    public const string Money = "money";

    public static IReadOnlyList<string> All { get; } = [Capture, Request, Approval, Money];

    public static bool MayBeOffline(string kind) => kind is Capture or Request;
}

/// <summary>Conflict rules an entity declares in its module's manifest (slice S1.61b Build item 9; FR-KRN-SYN-04, FR-HRM-OFF-07).</summary>
public static class ConflictRules
{
    /// <summary>The default: the server's version wins; the phone is told and may resubmit.</summary>
    public const string ServerWins = "server_wins";

    /// <summary>The phone's change of listed fields is applied when the server did not change the same fields since the phone read the record.</summary>
    public const string MergeFields = "merge_fields";

    /// <summary>The phone's change of listed low-risk fields is applied whatever changed on the server.</summary>
    public const string LastWriteWins = "last_write_wins";

    /// <summary>Every difference is a conflict a person resolves by choosing (keep the server's, or resubmit).</summary>
    public const string Manual = "manual";

    public static IReadOnlyList<string> All { get; } = [ServerWins, MergeFields, LastWriteWins, Manual];

    /// <summary>The choices a conflict answer offers the person (OFF-07: "a clear message and the way to resubmit or explain").</summary>
    public static IReadOnlyList<string> Choices { get; } = ["keep_server", "resubmit"];
}

/// <summary>What <c>itg.sync.backdating_action</c> says to do with an action that arrives after the backdating window (FR-HRM-OFF-08).</summary>
public static class BackdatingActions
{
    public const string Reject = "reject";
    public const string Review = "review";
}

/// <summary>Localization keys of the sync, receipt and upload refusals (texts in <c>sync.{en,ur}.json</c>); the stable error codes the app maps to text (FR-HRM-API-02).</summary>
public static class SyncErrors
{
    public const string DeviceRequired = "errors.sync.device_required";
    public const string KeyInvalid = "errors.sync.idempotency_key_invalid";
    public const string KeyReused = "errors.sync.idempotency_key_reused";
    public const string KeyNotSupported = "errors.sync.idempotency_not_supported";
    public const string InProgress = "errors.sync.in_progress";
    public const string HeaderInvalid = "errors.sync.header_invalid";
    public const string CaptureInFuture = "errors.sync.capture_in_future";
    public const string OutsideWindow = "errors.sync.outside_backdating_window";
    public const string OnlineOnly = "errors.sync.online_only";
    public const string NotEmployedAtCapture = "errors.sync.not_employed_at_capture";
    public const string Conflict = "errors.sync.conflict";
    public const string NotRecorded = "errors.sync.not_recorded";
    public const string EntityUnknown = "errors.sync.entity_unknown";
    public const string TokenInvalid = "errors.sync.token_invalid";
    public const string RateLimited = "errors.api.rate_limited";
    public const string UploadInvalid = "errors.sync.upload.invalid";
    public const string UploadTooLarge = "errors.sync.upload.too_large";
    public const string UploadLimit = "errors.sync.upload.too_many_open";
    public const string UploadClosed = "errors.sync.upload.closed";
    public const string ChunkOutOfRange = "errors.sync.upload.chunk_out_of_range";
    public const string ChunkLength = "errors.sync.upload.chunk_length";
    public const string ChunkMismatch = "errors.sync.upload.chunk_mismatch";
    public const string UploadIncomplete = "errors.sync.upload.incomplete";
    public const string UploadChecksum = "errors.sync.upload.checksum_mismatch";
    public const string PushProviderUnknown = "errors.ntf.push.provider_unknown";
    public const string PushTokenInvalid = "errors.ntf.push.token_invalid";

    /// <summary>Every key, so the language gate and the runbook's error list can be checked against it.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        DeviceRequired, KeyInvalid, KeyReused, KeyNotSupported, InProgress, HeaderInvalid, CaptureInFuture, OutsideWindow, OnlineOnly, NotEmployedAtCapture, Conflict, NotRecorded, EntityUnknown,
        TokenInvalid, RateLimited, UploadInvalid, UploadTooLarge, UploadLimit, UploadClosed, ChunkOutOfRange, ChunkLength, ChunkMismatch, UploadIncomplete, UploadChecksum,
        PushProviderUnknown, PushTokenInvalid,
    ];
}

/// <summary>The checks of an idempotency key (FR-HRM-API-03): 8 to 100 visible ASCII characters, so it fits a header and a log never needs it escaped.</summary>
public static class IdempotencyKeys
{
    public const int MinLength = 8;
    public const int MaxLength = 100;

    public static bool Valid(string? key) =>
        key is { Length: >= MinLength and <= MaxLength } && key.All(c => c is >= '!' and <= '~');
}

/// <summary>How the timing of an action is judged (FR-HRM-OFF-04, OFF-08, OFF-14, FR-KRN-SYN-10).</summary>
public enum TimingVerdict
{
    Accept,

    /// <summary>The capture, corrected by the phone's clock difference, is later than the server's receipt.</summary>
    CaptureInFuture,

    /// <summary>A command that needs the server was captured earlier than a live call allows: it was queued offline.</summary>
    OnlineOnly,

    /// <summary>Older than the backdating window, and rejected.</summary>
    OutsideWindowReject,

    /// <summary>Older than the backdating window, and kept for review (the setting says review and the command allows it).</summary>
    OutsideWindowReview,
}

/// <summary>
/// Pure rules of capture time, device time and receipt time (slice S1.61b Build items 7 and 8). The server's receipt time (injected clock) is authoritative; the
/// phone's clock difference is the device time minus the receipt time, and the capture time is corrected by it before it is judged, so a phone whose clock is wrong
/// is judged by the server's time (SYN-10). A change of the phone's clock while offline cannot be undone this way: it is flagged when the difference is large.
/// </summary>
public static class CaptureTiming
{
    /// <summary>How far a call that needs the server may lag behind its capture (a retry after a dropped answer); anything older was queued offline.</summary>
    public const int OnlineToleranceSeconds = 300;

    /// <summary>How far a corrected capture may lie after the receipt (rounding of the two clocks and transit).</summary>
    public const int FutureToleranceSeconds = 60;

    public static int? SkewSeconds(DateTimeOffset? deviceTime, DateTimeOffset receivedAt) =>
        deviceTime is { } d ? (int)Math.Clamp(Math.Round((d - receivedAt).TotalSeconds), int.MinValue, int.MaxValue) : null;

    /// <summary>The capture time in the server's time: the phone's capture less its clock difference; the receipt time when the phone sent none.</summary>
    public static DateTimeOffset Effective(DateTimeOffset? capturedAt, int? skewSeconds, DateTimeOffset receivedAt) =>
        capturedAt is { } c ? c.AddSeconds(-(skewSeconds ?? 0)) : receivedAt;

    /// <summary>
    /// The verdict on an action's timing. <paramref name="offlineAllowed"/> is the command's manifest flag and the customer's offline switch together
    /// (<c>itg.mobile.max_offline_hours</c> set); a command that may not be offline is accepted only within <see cref="OnlineToleranceSeconds"/>.
    /// </summary>
    /// <summary>
    /// The timing verdict of an action. <paramref name="reviewLimitHours"/> is how long receipts are kept (backdating window plus margin): an action captured earlier
    /// than that is rejected even where the customer sends late actions to review, because its receipt may already be purged and a retry would then be kept for
    /// review a second time (review S1.61b L2, R-727). Null means no limit (unit tests of the window alone).
    /// </summary>
    public static TimingVerdict Judge(DateTimeOffset effectiveCapture, DateTimeOffset receivedAt, bool offlineAllowed, bool reviewAllowed, int backdatingHours, string backdatingAction,
        int? reviewLimitHours = null)
    {
        if (effectiveCapture > receivedAt.AddSeconds(FutureToleranceSeconds))
        {
            return TimingVerdict.CaptureInFuture;
        }

        var age = receivedAt - effectiveCapture;
        if (!offlineAllowed)
        {
            return age > TimeSpan.FromSeconds(OnlineToleranceSeconds) ? TimingVerdict.OnlineOnly : TimingVerdict.Accept;
        }

        if (age > TimeSpan.FromHours(Math.Max(1, backdatingHours)))
        {
            var reviewable = reviewAllowed && backdatingAction == BackdatingActions.Review && (reviewLimitHours is not { } limit || age <= TimeSpan.FromHours(limit));
            return reviewable ? TimingVerdict.OutsideWindowReview : TimingVerdict.OutsideWindowReject;
        }

        return TimingVerdict.Accept;
    }

    /// <summary>True when the phone's clock differs from the server's by more than the threshold (OFF-14, ATT-48 input).</summary>
    public static bool SkewFlagged(int? skewSeconds, int thresholdSeconds) => skewSeconds is { } s && Math.Abs((long)s) > thresholdSeconds;
}

/// <summary>The verdict of an entity's conflict rule on a phone's change.</summary>
public enum ConflictVerdict
{
    /// <summary>The phone read the version that is current: apply the change.</summary>
    Apply,

    /// <summary>Apply only <see cref="ConflictDecision.Fields"/> (merge or last write).</summary>
    ApplyFields,

    /// <summary>Record a conflict; the person chooses (<see cref="ConflictRules.Choices"/>).</summary>
    Conflict,
}

public sealed record ConflictDecision(ConflictVerdict Verdict, IReadOnlyList<string> Fields, IReadOnlyList<string> ConflictingFields);

/// <summary>
/// Pure conflict rules (slice S1.61b Build item 9; FR-KRN-SYN-04, FR-HRM-OFF-07). A phone names the version it read (<c>If-Match</c>); when the record is still at
/// that version the change applies. Otherwise the entity's declared rule decides: server wins (the default) and manual are conflicts; merge fields applies the listed
/// fields the server did not change since; last write wins applies the listed low-risk fields. A change of a field the entity does not list is always a conflict.
/// </summary>
public static class ConflictResolution
{
    public static ConflictDecision Decide(string rule, long? baseVersion, long currentVersion, IReadOnlyCollection<string> changedFields,
        IReadOnlyCollection<string>? serverChangedFields, IReadOnlyCollection<string> listedFields)
    {
        ArgumentNullException.ThrowIfNull(changedFields);
        ArgumentNullException.ThrowIfNull(listedFields);
        var changed = changedFields.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        if (baseVersion == currentVersion)
        {
            return new ConflictDecision(ConflictVerdict.Apply, changed, []);
        }

        var unlisted = changed.Where(f => !listedFields.Contains(f, StringComparer.Ordinal)).ToList();
        switch (rule)
        {
            case ConflictRules.LastWriteWins when baseVersion is not null && unlisted.Count == 0:
                return new ConflictDecision(ConflictVerdict.ApplyFields, changed, []);
            case ConflictRules.MergeFields when baseVersion is not null && unlisted.Count == 0 && serverChangedFields is not null:
                var overlap = changed.Where(f => serverChangedFields.Contains(f, StringComparer.Ordinal)).ToList();
                return overlap.Count == 0 ? new ConflictDecision(ConflictVerdict.ApplyFields, changed, []) : new ConflictDecision(ConflictVerdict.Conflict, [], overlap);
            default:
                // Server wins, manual, an unknown version, a field the entity does not list, or merge without knowing what the server changed.
                return new ConflictDecision(ConflictVerdict.Conflict, [], unlisted.Count > 0 ? unlisted : changed);
        }
    }
}

/// <summary>The verdict on one chunk of an upload (FR-KRN-SYN-07, OFF-13).</summary>
public enum ChunkVerdict
{
    /// <summary>New: store it.</summary>
    Store,

    /// <summary>The same chunk (number and checksum) again: nothing to do (idempotent).</summary>
    AlreadyHave,

    /// <summary>The number already arrived with another checksum: refused (the app must open a new upload).</summary>
    Mismatch,

    OutOfRange,

    /// <summary>Not the length the declared size and chunk size give for this number.</summary>
    WrongLength,

    /// <summary>The checksum sent does not match the bytes received.</summary>
    BadChecksum,
}

/// <summary>Pure chunk arithmetic of a resumable upload (slice S1.61b Build item 10).</summary>
public static class ChunkMath
{
    private static readonly Regex Sha256Hex = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public static int Count(long size, int chunkSize) =>
        size <= 0 || chunkSize <= 0 ? 0 : (int)Math.Min(int.MaxValue, (size + chunkSize - 1) / chunkSize);

    /// <summary>The length chunk <paramref name="index"/> (from 0) must have: the chunk size, the remainder for the last.</summary>
    public static long ExpectedLength(long size, int chunkSize, int index)
    {
        var count = Count(size, chunkSize);
        return index < 0 || index >= count ? -1 : index < count - 1 ? chunkSize : size - ((long)chunkSize * (count - 1));
    }

    public static bool ValidSha256(string? hex) => hex is not null && Sha256Hex.IsMatch(hex);

    public static ChunkVerdict Judge(long size, int chunkSize, int index, long length, string? storedHash, string sentHash, string actualHash)
    {
        if (index < 0 || index >= Count(size, chunkSize))
        {
            return ChunkVerdict.OutOfRange;
        }

        if (!string.Equals(sentHash, actualHash, StringComparison.Ordinal))
        {
            return ChunkVerdict.BadChecksum;
        }

        if (length != ExpectedLength(size, chunkSize, index))
        {
            return ChunkVerdict.WrongLength;
        }

        return storedHash is null ? ChunkVerdict.Store : string.Equals(storedHash, actualHash, StringComparison.Ordinal) ? ChunkVerdict.AlreadyHave : ChunkVerdict.Mismatch;
    }

    /// <summary>The numbers still missing, in order: the app resumes from the first.</summary>
    public static IReadOnlyList<int> Missing(IReadOnlyList<string?> hashes) =>
        [.. hashes.Select((h, i) => (h, i)).Where(x => x.h is null).Select(x => x.i)];
}

/// <summary>A command of a module's mobile command manifest (<c>Access/mobile-commands.json</c>, slice S1.61b Build item 8).</summary>
public sealed record MobileCommandSpec(string Code, string Kind, bool Offline, bool ReviewAllowed, bool RequiresEmployment, string? Entity);

/// <summary>An entity of a module's mobile manifest: its conflict rule and the fields the rule may apply (FR-KRN-SYN-04).</summary>
public sealed record SyncEntitySpec(string Code, string Conflict, IReadOnlyList<string> Fields);

/// <summary>The checks of a mobile command manifest: run when a host loads it, so a wrong manifest stops the host instead of letting an approval go offline.</summary>
public static class MobileManifestRules
{
    private static readonly Regex Code = new("^[a-z][a-z0-9_]*(\\.[a-z0-9_]+){1,4}$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public static bool ValidCode(string? code) => code is { Length: <= 40 } && Code.IsMatch(code);

    public static IReadOnlyList<string> Problems(IReadOnlyList<MobileCommandSpec> commands, IReadOnlyList<SyncEntitySpec> entities)
    {
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(entities);
        var problems = new List<string>();
        foreach (var c in commands)
        {
            if (!ValidCode(c.Code))
            {
                problems.Add($"command '{c.Code}': the code is lower-case words joined by dots, at most 40 characters");
            }

            if (!MobileCommandKinds.All.Contains(c.Kind, StringComparer.Ordinal))
            {
                problems.Add($"command '{c.Code}': kind '{c.Kind}' is not one of {string.Join(", ", MobileCommandKinds.All)}");
            }
            else if (c.Offline && !MobileCommandKinds.MayBeOffline(c.Kind))
            {
                problems.Add($"command '{c.Code}': a {c.Kind} is never completed offline (FR-KRN-SYN-06)");
            }

            if (c.ReviewAllowed && !c.Offline)
            {
                problems.Add($"command '{c.Code}': review of a late capture applies only to a command that may be offline");
            }

            if (c.Entity is { } e && !entities.Any(x => x.Code == e))
            {
                problems.Add($"command '{c.Code}': entity '{e}' is not declared in the manifest");
            }
        }

        foreach (var dup in commands.GroupBy(c => c.Code, StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            problems.Add($"command '{dup.Key}' is declared more than once");
        }

        foreach (var e in entities)
        {
            if (!ValidCode(e.Code))
            {
                problems.Add($"entity '{e.Code}': the code is lower-case words joined by dots, at most 40 characters");
            }

            if (!ConflictRules.All.Contains(e.Conflict, StringComparer.Ordinal))
            {
                problems.Add($"entity '{e.Code}': conflict rule '{e.Conflict}' is not one of {string.Join(", ", ConflictRules.All)}");
            }
            else if (e.Conflict is ConflictRules.MergeFields or ConflictRules.LastWriteWins && e.Fields.Count == 0)
            {
                problems.Add($"entity '{e.Code}': {e.Conflict} lists the fields it may apply");
            }
        }

        foreach (var dup in entities.GroupBy(e => e.Code, StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            problems.Add($"entity '{dup.Key}' is declared more than once");
        }

        return problems;
    }
}

/// <summary>The verdict on a delta token (slice S1.61b Build item 9).</summary>
public enum SyncTokenVerdict
{
    /// <summary>Carry on from the token's watermark.</summary>
    Continue,

    /// <summary>Start the entity again from the beginning (the token is too old, or what the person may hold changed since it was issued).</summary>
    Reset,

    /// <summary>Not this person's, phone's or entity's token: refused.</summary>
    Invalid,
}

/// <summary>The content of a delta token, sealed by the server (stateless: there is no cursor table, ruling 3 of the slice).</summary>
public sealed record SyncTokenPayload(int Version, Guid UserId, Guid DeviceId, string Entity, DateTimeOffset Watermark, Guid LastId, DateTimeOffset IssuedAt, string Scope);

public static class SyncTokens
{
    public const int CurrentVersion = 1;

    /// <summary>
    /// The position sealed after a last page (review S1.61b M1): at most <paramref name="settledBefore"/> (now minus the overlap), with the smallest id, so the next
    /// call reads again every change from that time on. A position already older is kept.
    /// </summary>
    public static (DateTimeOffset ChangedAt, Guid Id) Settled(DateTimeOffset changedAt, Guid id, DateTimeOffset settledBefore) =>
        changedAt <= settledBefore ? (changedAt, id) : (settledBefore, Guid.Empty);

    /// <summary>
    /// Judges a token against the caller: it must be the same person's, phone's and entity's; it starts again when it was issued more than
    /// <paramref name="maxAgeDays"/> ago or the fingerprint of what the person may hold (<paramref name="scope"/>) changed.
    /// </summary>
    public static SyncTokenVerdict Judge(SyncTokenPayload token, Guid userId, Guid deviceId, string entity, string scope, DateTimeOffset now, int maxAgeDays)
    {
        ArgumentNullException.ThrowIfNull(token);
        if (token.Version != CurrentVersion || token.UserId != userId || token.DeviceId != deviceId || !string.Equals(token.Entity, entity, StringComparison.Ordinal))
        {
            return SyncTokenVerdict.Invalid;
        }

        if (token.IssuedAt > now.AddMinutes(5))
        {
            return SyncTokenVerdict.Invalid;
        }

        return now - token.IssuedAt > TimeSpan.FromDays(Math.Max(1, maxAgeDays)) || !string.Equals(token.Scope, scope, StringComparison.Ordinal)
            ? SyncTokenVerdict.Reset
            : SyncTokenVerdict.Continue;
    }
}

/// <summary>The fixed one-minute window of the phone rate limits (FR-HRM-API-07): the seconds to wait until the next window.</summary>
public static class RateWindows
{
    public static long Minute(DateTimeOffset now) => now.ToUnixTimeSeconds() / 60;

    public static int RetryAfterSeconds(DateTimeOffset now) => Math.Max(1, 60 - now.Second);
}
