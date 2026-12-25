using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Application.Identity;
using Erp.Kernel.Application.Sync;
using Erp.Kernel.Contracts.Generated;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Sync;
using Erp.Kernel.Domain.Sync;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Sync;

/// <summary>The SQL of the receipts of phone actions (slice S1.61b Build item 7): one row per phone and idempotency key, never changed (database rule).</summary>
internal static class ClientActionRows
{
    private const string Columns = "idempotency_key, command, outcome, result_ref, error_code, received_at, captured_at, device_time, clock_skew_seconds, conflict_rule, response_status, request_hash";

    public sealed record Row(ClientActionReceipt Receipt, int Status, string RequestHash);

    public static async Task InsertAsync(NpgsqlConnection c, NpgsqlTransaction tx, CurrentClientAction action, string outcome, int status, string? resultRef, string? errorCode, string? conflictRule,
        DateTimeOffset now, CancellationToken ct) =>
        await IdentityDb.ExecuteAsync(c, tx, """
            insert into itg.client_actions (id, device_id, user_id, idempotency_key, request_hash, command, captured_at, device_time, received_at, clock_skew_seconds, outcome,
                response_status, result_ref, error_code, conflict_rule, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $3, $16, $3, 1)
            """, ct, Guid.CreateVersion7(now), action.DeviceId, action.UserId, action.Key, action.RequestHash, action.Command, action.CapturedAt, action.DeviceTime, action.ReceivedAt,
            action.SkewSeconds, outcome, status, Trim(resultRef, 200), Trim(errorCode, 200), conflictRule, now).ConfigureAwait(false);

    public static async Task<Row?> FindAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid deviceId, string key, CancellationToken ct)
    {
        var rows = await ReadAsync(c, tx, $"select {Columns} from itg.client_actions where device_id = $1 and idempotency_key = $2", ct, deviceId, key).ConfigureAwait(false);
        return rows.Count == 0 ? null : rows[0];
    }

    public static async Task<List<Row>> ReadAsync(NpgsqlConnection c, NpgsqlTransaction? tx, string sql, CancellationToken ct, params object?[] values)
    {
        await using var command = IdentityDb.Command(c, tx, sql, values);
        await using var r = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var list = new List<Row>();
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var outcome = r.GetString(2);
            string? Text(int i) => r.IsDBNull(i) ? null : r.GetString(i);
            DateTimeOffset? Time(int i) => r.IsDBNull(i) ? null : r.GetFieldValue<DateTimeOffset>(i);
            list.Add(new Row(new ClientActionReceipt(r.GetString(0), r.GetString(1), outcome, Text(3), Text(4), r.GetFieldValue<DateTimeOffset>(5), Time(6), Time(7),
                false, Text(9), outcome == ClientActionOutcomes.Conflict ? ConflictRules.Choices : null, true), r.GetInt32(10), r.GetString(11)));
        }

        return list;
    }

    public static ClientActionReceipt Receipt(CurrentClientAction action, string outcome, string? resultRef, string? errorCode, string? conflictRule) =>
        new(action.Key, action.Command ?? string.Empty, outcome, Trim(resultRef, 200), Trim(errorCode, 200), action.ReceivedAt, action.CapturedAt, action.DeviceTime, action.ClockFlagged, conflictRule,
            outcome == ClientActionOutcomes.Conflict ? ConflictRules.Choices : null, false);

    /// <summary>The receipt of this phone and key already exists (another copy recorded it first).</summary>
    public static bool IsDuplicate(PostgresException e) =>
        e.SqlState == PostgresErrorCodes.UniqueViolation && string.Equals(e.ConstraintName, "uq_client_actions_device_id_idempotency_key", StringComparison.Ordinal);

    private static string? Trim(string? text, int max) => text is null ? null : text.Length <= max ? text : text[..max];
}

/// <summary>
/// The commands' side of the receipt machinery (contract <see cref="IClientActions"/>, slice S1.61b Build items 7 to 9): the receipt is written on the command's own
/// connection and transaction, so the action and its receipt commit together. Without a current action (no idempotency key) nothing is written and the answer is a
/// receipt without a key.
/// </summary>
public sealed class ClientActions(CurrentClientAction current, MobileCommandCatalog catalog, IClock clock) : IClientActions
{
    private string? _conflictRule;

    public async Task<ClientActionReceipt> RecordAsync(DbTransaction transaction, ClientActionResult result, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(result);
        var outcome = ClientActionAnswers.OutcomeText(result.Outcome);
        var rule = result.Outcome == ClientActionOutcome.Conflict ? _conflictRule ?? ConflictRules.ServerWins : null;
        if (!current.IsPresent)
        {
            return new ClientActionReceipt(null, string.Empty, outcome, result.ResultRef, result.ErrorCode, clock.UtcNow, null, null, false, rule,
                result.Outcome == ClientActionOutcome.Conflict ? ConflictRules.Choices : null, false);
        }

        if (current.Recorded is not null)
        {
            throw new InvalidOperationException("A command records the receipt of its action once.");
        }

        if (transaction is not NpgsqlTransaction tx || tx.Connection is null)
        {
            throw new InvalidOperationException("The receipt is written in the command's open PostgreSQL transaction.");
        }

        if (result.Status is < 200 or > 599)
        {
            throw new ArgumentOutOfRangeException(nameof(result), "A receipt records an HTTP status.");
        }

        try
        {
            await ClientActionRows.InsertAsync(tx.Connection, tx, current, outcome, result.Status, result.ResultRef, result.ErrorCode, rule, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException e) when (ClientActionRows.IsDuplicate(e))
        {
            // Another copy of this key committed its receipt first (the insert waited for it): this copy's transaction is aborted and the filter answers the first.
            current.MarkSuperseded();
            throw new ClientActionSupersededException("Another copy of this phone action recorded its receipt first.", e);
        }

        var receipt = ClientActionRows.Receipt(current, outcome, result.ResultRef, result.ErrorCode, rule);
        current.MarkRecorded(receipt);
        return receipt;
    }

    public ConflictOutcome ResolveConflict(string entity, long currentVersion, IReadOnlyCollection<string> changedFields, IReadOnlyCollection<string>? serverChangedFields)
    {
        var spec = catalog.Entity(entity) ?? throw new InvalidOperationException($"Entity '{entity}' is not declared in a mobile manifest.");
        var decision = ConflictResolution.Decide(spec.Conflict, current.BaseVersion, currentVersion, changedFields, serverChangedFields, spec.Fields);
        _conflictRule = decision.Verdict == ConflictVerdict.Conflict ? spec.Conflict : null;
        return new ConflictOutcome(decision.Verdict != ConflictVerdict.Conflict, spec.Conflict, decision.Fields, decision.ConflictingFields);
    }
}

/// <summary>
/// The receipt filter (contract <see cref="IClientActionGate"/>; slice S1.61b Build items 7 and 8; FR-KRN-SYN-03, FR-HRM-API-03, API-04, OFF-04, OFF-06, OFF-08, OFF-14).
/// It holds no database connection while the command runs (review S1.61b H1: a lock connection per request exhausted the customer's pool under a burst): each
/// step opens a connection, uses it and gives it back. Parallel copies of one key are kept apart by the receipt's unique key: the copy that records second waits
/// for the first's transaction, is rolled back (<see cref="ClientActionSupersededException"/>) and is answered the first copy's receipt, so ten parallel copies
/// make one result. The timing and the employment are judged at the capture time corrected by the phone's clock difference; the request's access date becomes
/// the capture date.
/// </summary>
public sealed class ClientActionGate(
    ITenantConnectionProvider database,
    CurrentDeviceSession device,
    CurrentClientAction current,
    AccessAsOf asOf,
    MobileCommandCatalog catalog,
    ISettings settings,
    IWorkforceDirectory workforce,
    IClock clock,
    ILogger<ClientActionGate> logger) : IClientActionGate
{
    /// <summary>How long the filter's own receipt write waits for another copy of its key before it is answered "in progress".</summary>
    private const string LockTimeout = "30s";

    public async Task<ClientActionAdmission> AdmitAsync(ClientActionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!device.IsDeviceSession || device.DeviceId is not { } deviceId || device.UserId is not { } userId)
        {
            return Refuse(400, SyncErrors.DeviceRequired);
        }

        if (!IdempotencyKeys.Valid(request.Key))
        {
            return Refuse(400, SyncErrors.KeyInvalid);
        }

        var spec = catalog.Command(request.Command) ?? throw new InvalidOperationException($"Command '{request.Command}' is not declared in a mobile manifest.");
        if (!TryTime(request.CapturedAt, out var captured) || !TryTime(request.DeviceTime, out var deviceTime) || !TryVersion(request.IfMatch, out var baseVersion))
        {
            return Refuse(400, SyncErrors.HeaderInvalid);
        }

        var now = request.ReceivedAt ?? clock.UtcNow; // review S1.76c M1: the arrival, never the time after the wait for a lane (that wait is not a wrong phone clock)
        var skew = CaptureTiming.SkewSeconds(deviceTime, now);
        await using (var c = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false))
        {
            var existing = await ClientActionRows.FindAsync(c, null, deviceId, request.Key, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                return Stored(existing, request.RequestHash, request.LegacyRequestHash);
            }

            if (skew is { } s)
            {
                await IdentityDb.ExecuteAsync(c, null, "update iam.devices set clock_skew_seconds = $2 where id = $1", cancellationToken, deviceId, s).ConfigureAwait(false);
            }
        }

        var backdatingHours = await IntAsync(KernelSettingKeys.ItgMobileBackdatingHours, 72, cancellationToken).ConfigureAwait(false);
        var maxOffline = await IntAsync(KernelSettingKeys.ItgMobileMaxOfflineHours, 0, cancellationToken).ConfigureAwait(false);
        var skewFlag = await IntAsync(KernelSettingKeys.ItgSyncClockSkewFlagSeconds, 300, cancellationToken).ConfigureAwait(false);
        var margin = await IntAsync(KernelSettingKeys.ItgSyncReceiptMarginHours, 24, cancellationToken).ConfigureAwait(false);
        var action = await TextAsync(KernelSettingKeys.ItgSyncBackdatingAction, BackdatingActions.Reject, cancellationToken).ConfigureAwait(false);
        var effective = CaptureTiming.Effective(captured, skew, now);
        var verdict = CaptureTiming.Judge(effective, now, spec.Offline && maxOffline > 0, spec.ReviewAllowed, backdatingHours, action, backdatingHours + margin);
        current.Bind(request.Key, request.Command, deviceId, userId, request.RequestHash, now, captured, deviceTime, effective, skew,
            verdict == TimingVerdict.OutsideWindowReview, baseVersion, CaptureTiming.SkewFlagged(skew, skewFlag));

        var refusal = verdict switch
        {
            TimingVerdict.CaptureInFuture => SyncErrors.CaptureInFuture,
            TimingVerdict.OnlineOnly => SyncErrors.OnlineOnly,
            TimingVerdict.OutsideWindowReject => SyncErrors.OutsideWindow,
            _ => null,
        };
        if (refusal is null && spec.RequiresEmployment
            && (await workforce.PositionOfUserAsync(userId, DateOnly.FromDateTime(effective.UtcDateTime), cancellationToken).ConfigureAwait(false)).EmploymentIds.Count == 0)
        {
            refusal = SyncErrors.NotEmployedAtCapture;
        }

        if (refusal is not null)
        {
            return await RecordRejectionAsync(422, refusal, cancellationToken).ConfigureAwait(false);
        }

        if (captured is not null)
        {
            asOf.Set(DateOnly.FromDateTime(effective.UtcDateTime)); // FR-HRM-OFF-04: authority and data scope at the capture date
        }

        return ClientActionAdmission.Proceed;
    }

    public async Task<ClientActionAdmission> CompleteAsync(int status, string? errorKey, CancellationToken cancellationToken)
    {
        if (!current.IsPresent)
        {
            return ClientActionAdmission.Proceed;
        }

        if (current.Superseded)
        {
            return await FirstCopyAsync(cancellationToken).ConfigureAwait(false);
        }

        if (current.Recorded is not null || status >= 500)
        {
            return ClientActionAdmission.Proceed; // 5xx: nothing is recorded, so the phone's retry runs the command again
        }

        if (status >= 400)
        {
            return await RecordRejectionAsync(status, errorKey ?? "errors.http." + status.ToString(CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
        }

        LogUnrecorded(logger, current.Command ?? string.Empty);
        return Refuse(500, SyncErrors.NotRecorded);
    }

    /// <summary>A refusal the filter records itself, on a connection of its own; when another copy recorded first, that copy's answer.</summary>
    private async Task<ClientActionAdmission> RecordRejectionAsync(int status, string errorKey, CancellationToken ct)
    {
        try
        {
            await using var c = await IdentityDb.OpenAsync(database.DataSource, ct).ConfigureAwait(false);
            await using var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
            await IdentityDb.ExecuteAsync(c, tx, $"set local lock_timeout = '{LockTimeout}'", ct).ConfigureAwait(false);
            await ClientActionRows.InsertAsync(c, tx, current, ClientActionOutcomes.Rejected, status, null, errorKey, null, clock.UtcNow, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        catch (PostgresException e) when (ClientActionRows.IsDuplicate(e))
        {
            return await FirstCopyAsync(ct).ConfigureAwait(false);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            return Refuse(409, SyncErrors.InProgress);
        }

        var receipt = ClientActionRows.Receipt(current, ClientActionOutcomes.Rejected, null, errorKey, null);
        current.MarkRecorded(receipt);
        return new ClientActionAdmission(ClientActionAdmissionKind.Answer, status, errorKey, receipt);
    }

    /// <summary>The receipt another copy of this key committed: its first answer, or 422 when that copy was another request.</summary>
    private async Task<ClientActionAdmission> FirstCopyAsync(CancellationToken ct)
    {
        await using var c = await IdentityDb.OpenAsync(database.DataSource, ct).ConfigureAwait(false);
        var existing = await ClientActionRows.FindAsync(c, null, current.DeviceId!.Value, current.Key!, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The receipt of the first copy of a phone action is missing.");
        return Stored(existing, current.RequestHash!);
    }

    /// <summary>
    /// The stored answer when the receipt was made by the same request: its keyed hash (R-970), or for a receipt written before the keyed hash, the unkeyed one; 422 otherwise.
    /// </summary>
    private static ClientActionAdmission Stored(ClientActionRows.Row existing, string requestHash, string? legacyHash = null) =>
        string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal)
        || (legacyHash is not null && !existing.RequestHash.StartsWith(RequestHashes.KeyedPrefix, StringComparison.Ordinal) && string.Equals(existing.RequestHash, legacyHash, StringComparison.Ordinal))
            ? new ClientActionAdmission(ClientActionAdmissionKind.Answer, existing.Status, existing.Receipt.ErrorCode, existing.Receipt)
            : Refuse(422, SyncErrors.KeyReused);

    private async Task<int> IntAsync(string key, int fallback, CancellationToken ct)
    {
        var v = (await settings.GetAsync(key, SettingContext.Customer, ct).ConfigureAwait(false)).Value;
        return v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : fallback;
    }

    private async Task<string> TextAsync(string key, string fallback, CancellationToken ct)
    {
        var v = (await settings.GetAsync(key, SettingContext.Customer, ct).ConfigureAwait(false)).Value;
        return v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : fallback;
    }

    private static ClientActionAdmission Refuse(int status, string key) => new(ClientActionAdmissionKind.Refuse, status, key, null);

    /// <summary>A time header is an ISO 8601 instant with its offset (for example <c>2026-12-13T08:15:00Z</c>); absent is allowed.</summary>
    internal static bool TryTime(string? text, out DateTimeOffset? value)
    {
        value = null;
        if (string.IsNullOrEmpty(text))
        {
            return true;
        }

        if (text.Length > 40 || !(text.EndsWith('Z') || text.LastIndexOfAny(['+', '-']) > 10)
            || !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            return false;
        }

        value = parsed;
        return true;
    }

    /// <summary><c>If-Match</c> names the version the phone read: <c>"7"</c> or <c>W/"7"</c>; absent is allowed.</summary>
    internal static bool TryVersion(string? text, out long? version)
    {
        version = null;
        if (string.IsNullOrEmpty(text))
        {
            return true;
        }

        var t = text.Trim();
        if (t.StartsWith("W/", StringComparison.Ordinal))
        {
            t = t[2..];
        }

        t = t.Trim('"');
        if (!long.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var v) || v < 0)
        {
            return false;
        }

        version = v;
        return true;
    }

    private static readonly Action<ILogger, string, Exception?> LogUnrecordedMessage =
        Microsoft.Extensions.Logging.LoggerMessage.Define<string>(LogLevel.Error, new Microsoft.Extensions.Logging.EventId(6101, nameof(LogUnrecorded)), "Mobile command {Command} answered success without recording its receipt; answered 500. The action may have been committed and may run again on the phone's retry: the command must record its receipt.");

    private static void LogUnrecorded(ILogger logger, string command) => LogUnrecordedMessage(logger, command, null);
}
