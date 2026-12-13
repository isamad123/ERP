using System.Buffers.Binary;
using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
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

        await ClientActionRows.InsertAsync(tx.Connection, tx, current, outcome, result.Status, result.ResultRef, result.ErrorCode, rule, clock.UtcNow, cancellationToken).ConfigureAwait(false);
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
/// One phone's retries of one key wait for each other on a database advisory lock (held on a connection of its own for the life of the request, released at
/// dispose or when the connection closes), so ten parallel copies make one result. The timing and the employment are judged at the capture time corrected by the
/// phone's clock difference; the request's access date becomes the capture date.
/// </summary>
public sealed partial class ClientActionGate(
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
    /// <summary>How long a retry waits for the first copy of its key before it is answered "in progress".</summary>
    private const string LockTimeout = "30s";

    private NpgsqlConnection? _lock;
    private long _lockKey;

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

        var now = clock.UtcNow;
        _lock = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        _lockKey = LockKey(deviceId, request.Key);
        try
        {
            await IdentityDb.ExecuteAsync(_lock, null, $"set lock_timeout = '{LockTimeout}'", cancellationToken).ConfigureAwait(false);
            await IdentityDb.ExecuteAsync(_lock, null, "select pg_advisory_lock($1)", cancellationToken, _lockKey).ConfigureAwait(false);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            await ReleaseAsync().ConfigureAwait(false);
            return Refuse(409, SyncErrors.InProgress);
        }

        var existing = await ClientActionRows.FindAsync(_lock, null, deviceId, request.Key, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return string.Equals(existing.RequestHash, request.RequestHash, StringComparison.Ordinal)
                ? new ClientActionAdmission(ClientActionAdmissionKind.Answer, existing.Status, existing.Receipt.ErrorCode, existing.Receipt)
                : Refuse(422, SyncErrors.KeyReused);
        }

        var backdatingHours = await IntAsync(KernelSettingKeys.ItgMobileBackdatingHours, 72, cancellationToken).ConfigureAwait(false);
        var maxOffline = await IntAsync(KernelSettingKeys.ItgMobileMaxOfflineHours, 0, cancellationToken).ConfigureAwait(false);
        var skewFlag = await IntAsync(KernelSettingKeys.ItgSyncClockSkewFlagSeconds, 300, cancellationToken).ConfigureAwait(false);
        var action = await TextAsync(KernelSettingKeys.ItgSyncBackdatingAction, BackdatingActions.Reject, cancellationToken).ConfigureAwait(false);
        var skew = CaptureTiming.SkewSeconds(deviceTime, now);
        var effective = CaptureTiming.Effective(captured, skew, now);
        var verdict = CaptureTiming.Judge(effective, now, spec.Offline && maxOffline > 0, spec.ReviewAllowed, backdatingHours, action);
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
            var receipt = await RecordRejectionAsync(422, refusal, cancellationToken).ConfigureAwait(false);
            return new ClientActionAdmission(ClientActionAdmissionKind.Answer, 422, refusal, receipt);
        }

        if (captured is not null)
        {
            asOf.Set(DateOnly.FromDateTime(effective.UtcDateTime)); // FR-HRM-OFF-04: authority and data scope at the capture date
        }

        return ClientActionAdmission.Proceed;
    }

    public async Task<bool> CompleteAsync(int status, string? errorKey, CancellationToken cancellationToken)
    {
        if (!current.IsPresent || _lock is null)
        {
            return true;
        }

        try
        {
            if (current.Recorded is null)
            {
                if (status is >= 400 and < 500)
                {
                    await RecordRejectionAsync(status, errorKey ?? "errors.http." + status.ToString(CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
                }
                else if (status < 400)
                {
                    LogUnrecorded(logger, current.Command ?? string.Empty);
                    return false;
                }

                // 5xx: nothing is recorded, so the phone's retry runs the command again.
            }

            if (current.SkewSeconds is { } skew)
            {
                await IdentityDb.ExecuteAsync(_lock, null, "update iam.devices set clock_skew_seconds = $2 where id = $1", cancellationToken, current.DeviceId, skew).ConfigureAwait(false);
            }

            return true;
        }
        finally
        {
            await ReleaseAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync() => await ReleaseAsync().ConfigureAwait(false);

    private async Task<ClientActionReceipt> RecordRejectionAsync(int status, string errorKey, CancellationToken ct)
    {
        var now = clock.UtcNow;
        await using var tx = await _lock!.BeginTransactionAsync(ct).ConfigureAwait(false);
        await ClientActionRows.InsertAsync(_lock, tx, current, ClientActionOutcomes.Rejected, status, null, errorKey, null, now, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        var receipt = ClientActionRows.Receipt(current, ClientActionOutcomes.Rejected, null, errorKey, null);
        current.MarkRecorded(receipt);
        return receipt;
    }

    private async Task ReleaseAsync()
    {
        if (_lock is null)
        {
            return;
        }

        var connection = _lock;
        _lock = null;
        try
        {
            await IdentityDb.ExecuteAsync(connection, null, "select pg_advisory_unlock_all()", CancellationToken.None).ConfigureAwait(false);
        }
        catch (NpgsqlException)
        {
            // The connection is broken: closing it below ends the session and its locks.
        }
        finally
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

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

    /// <summary>The advisory lock of one phone's key: the first eight bytes of SHA-256 over the phone and the key (a collision only makes two keys wait for each other).</summary>
    internal static long LockKey(Guid deviceId, string key) =>
        BinaryPrimitives.ReadInt64BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes("itg.client_actions\n" + deviceId.ToString("N") + "\n" + key)));

    [LoggerMessage(EventId = 6101, Level = LogLevel.Error, Message = "Mobile command {Command} answered success without recording its receipt; answered 500 so the phone retries.")]
    private static partial void LogUnrecorded(ILogger logger, string command);
}
