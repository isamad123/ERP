using System.Globalization;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.PushRelay;
using Erp.Kernel.Contracts.Sync;
using Erp.Kernel.Domain.Entitlements;
using Erp.Kernel.Infrastructure.ControlPlane.Entitlements;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.PushRelay;

/// <summary>
/// The vendor's push relay (slice S1.77a Build items 1 and 2; FR-KRN-NTF-09; R-770, R-771, R-777 to R-781). It answers only on the platform host names (the
/// endpoints are platform endpoints) and works on the relay's own control-plane login (<c>cp_relay</c>). The customer is never taken from request input: a
/// registration names its licence inside a licence file whose vendor signature the relay checks itself, and a send names only its key, whose registration names
/// the licence (D-02). Every request is signed by the installation's key over the method, path, key, time, nonce and body hash; the time must be within the
/// window and the nonce is used once (replay refused). Then the licence (blocked, add-on, end date), the content limit (R-717) and the limits per licence per
/// minute and per day, counted atomically, decide. A notification id is sent once: a repeat is answered from its record. The relay keeps the delivery record
/// (licence, id, time, outcome) and counts, never a token, title key, link or language, and logs none of them.
/// </summary>
public sealed class PushRelayService(PushRelayOptions options, PushRelayUpstream upstream, IClock clock) : IPushRelaySender, IPushRelayRegistration
{
    /// <summary>A delivery that stayed <c>pending</c> this long (a relay that stopped mid-send) may be tried again.</summary>
    public static readonly TimeSpan StalePending = TimeSpan.FromMinutes(5);

    /// <summary>Seconds a customer is asked to wait after the provider was unavailable.</summary>
    public const int ProviderRetrySeconds = 30;

    // ------------------------------------------------------------------ send

    public async Task<PushRelayAnswer> SendAsync(PushRelayRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (NotReady() is { } notReady)
        {
            return notReady;
        }

        if (Headers(request) is not { } h)
        {
            return PushRelayAnswer.Refused(401, PushRelayErrors.SignatureMissing);
        }

        var now = clock.UtcNow;
        if (!PushRelayRules.IsFresh(h.Time, now, options.NonceWindowSeconds!.Value))
        {
            return PushRelayAnswer.Refused(401, PushRelayErrors.TimeOutsideWindow);
        }

        await using var c = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var key = (await PlatformDb.ReadAsync(c, null, """
            select i.id, i.public_key, i.revoked_at, i.retires_at, l.id, l.licence_code, l.status, l.mobile_apps, l.licence_ends_on, l.rate_per_minute, l.rate_per_day
            from cp.push_relay_installations i join cp.push_relay_licences l on l.id = i.push_relay_licence_id
            where i.key_id = $1
            """, r => new KeyRow(r.GetGuid(0), r.GetFieldValue<byte[]>(1), At(r, 2), At(r, 3), r.GetGuid(4), r.GetString(5), r.GetString(6), r.GetBoolean(7),
                r.IsDBNull(8) ? null : r.GetFieldValue<DateOnly>(8), r.IsDBNull(9) ? null : r.GetInt32(9), r.IsDBNull(10) ? null : r.GetInt32(10)),
            cancellationToken, h.KeyId).ConfigureAwait(false)).FirstOrDefault();
        if (key is null)
        {
            return PushRelayAnswer.Refused(401, PushRelayErrors.KeyUnknown);
        }

        if (!PushRelayProtocol.Verify(key.PublicKey, PushRelayProtocol.StringToSign(request.Method, request.Path, h.KeyId, h.Time, h.Nonce, request.Body), h.Signature))
        {
            return PushRelayAnswer.Refused(401, PushRelayErrors.SignatureInvalid);
        }

        if (PushRelayRules.KeyRefusal(key.RevokedAt, key.RetiresAt, now) is { } keyRefusal)
        {
            return PushRelayAnswer.Refused(401, keyRefusal);
        }

        if (!await UseNonceAsync(c, null, key.InstallationId, h.Nonce, now, cancellationToken).ConfigureAwait(false))
        {
            return PushRelayAnswer.Refused(401, PushRelayErrors.Replayed);
        }

        // From here the request is the installation's own: refusals are counted against its licence.
        if (PushRelayRules.LicenceRefusal(key.Status == "blocked", key.MobileApps, key.EndsOn, now) is { } licenceRefusal)
        {
            return await RefuseAsync(c, key.LicenceId, now, PushRelayAnswer.Refused(403, licenceRefusal), cancellationToken).ConfigureAwait(false);
        }

        var parsed = PushRelayContent.ParseSend(request.Body);
        if (parsed.Value is not { } message)
        {
            return await RefuseAsync(c, key.LicenceId, now, PushRelayAnswer.Refused(400, parsed.Error!, parsed.Problems), cancellationToken).ConfigureAwait(false);
        }

        if (PushRelayRules.Limits(key.RatePerMinute, key.RatePerDay, options.RatePerMinute, options.RatePerDay) is not { } limits)
        {
            return await RefuseAsync(c, key.LicenceId, now, PushRelayAnswer.Refused(503, PushRelayErrors.LimitsNotSet), cancellationToken).ConfigureAwait(false);
        }

        // A notification id already answered is answered again from its record, without a send and without using the limits.
        var previous = await DeliveryAsync(c, null, key.LicenceId, message.NotificationId, cancellationToken).ConfigureAwait(false);
        if (previous is { } done && PushRelayOutcomes.IsFinal(done.Outcome))
        {
            return Sent(done.Outcome, duplicate: true);
        }

        await using (var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            foreach (var (kind, limit) in new[] { (PushRelayWindows.Minute, limits.PerMinute), (PushRelayWindows.Day, limits.PerDay) })
            {
                if (!await ReserveAsync(c, tx, key.LicenceId, kind, limit, now, cancellationToken).ConfigureAwait(false))
                {
                    await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return await RefuseAsync(c, key.LicenceId, now, PushRelayAnswer.Refused(429, PushRelayErrors.RateLimited, retryAfter: PushRelayWindows.SecondsLeft(kind, now)),
                        cancellationToken).ConfigureAwait(false);
                }
            }

            if (!await ClaimAsync(c, tx, key.LicenceId, message.NotificationId, now, cancellationToken).ConfigureAwait(false))
            {
                // Another request with this id is being sent now (or just answered): this one sends nothing and uses no limit.
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return await DeliveryAsync(c, null, key.LicenceId, message.NotificationId, cancellationToken).ConfigureAwait(false) is { } now2 && PushRelayOutcomes.IsFinal(now2.Outcome)
                    ? Sent(now2.Outcome, duplicate: true)
                    : PushRelayAnswer.Refused(409, PushRelayErrors.InProgress, retryAfter: 5);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        PushDelivery delivery;
        try
        {
            delivery = await upstream.Provider!.SendAsync(new PushMessage(message.Token, message.TitleKey, message.Link, message.Language), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested && e is not OutOfMemoryException)
        {
            delivery = PushDelivery.Retry; // the adapter's failure is never echoed: its text may carry the token
        }

        var outcome = delivery switch
        {
            PushDelivery.Delivered => PushRelayOutcomes.Delivered,
            PushDelivery.InvalidToken => PushRelayOutcomes.InvalidToken,
            PushDelivery.Unregistered => PushRelayOutcomes.Unregistered,
            _ => PushRelayOutcomes.Retry,
        };
        var after = clock.UtcNow;
        await PlatformDb.ExecuteAsync(c, null, """
            update cp.push_relay_deliveries set outcome_code = $3, sent_at = $4, updated_at = $4, row_version = row_version + 1
            where push_relay_licence_id = $1 and notification_id = $2
            """, CancellationToken.None, key.LicenceId, message.NotificationId, outcome, after).ConfigureAwait(false);
        await PlatformDb.ExecuteAsync(c, null, "update cp.push_relay_installations set last_used_at = $2, updated_at = $2, row_version = row_version + 1 where id = $1",
            CancellationToken.None, key.InstallationId, after).ConfigureAwait(false);
        return outcome == PushRelayOutcomes.Retry
            ? new PushRelayAnswer(503, PushRelayErrors.ProviderUnavailable, new PushRelaySendResult(outcome, false), ProviderRetrySeconds)
            : Sent(outcome, duplicate: false);
    }

    private static PushRelayAnswer Sent(string outcome, bool duplicate) => new(200, Body: new PushRelaySendResult(outcome, duplicate));

    private sealed record KeyRow(Guid InstallationId, byte[] PublicKey, DateTimeOffset? RevokedAt, DateTimeOffset? RetiresAt, Guid LicenceId, string LicenceCode, string Status,
        bool MobileApps, DateOnly? EndsOn, int? RatePerMinute, int? RatePerDay);

    /// <summary>Adds one to the window's count unless it already reached <paramref name="limit"/>; false when it had (one statement, so two requests never both pass the last place).</summary>
    private static async Task<bool> ReserveAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid licenceId, string kind, int limit, DateTimeOffset now, CancellationToken ct)
    {
        var start = PushRelayWindows.StartOf(kind, now);
        var counted = await PlatformDb.ScalarAsync<int?>(c, tx, """
            insert into cp.push_relay_usage as u (id, push_relay_licence_id, window_kind, window_start, sent, refused, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, $4, 1, 0, $5, $6, $5, $6, 1)
            on conflict (push_relay_licence_id, window_kind, window_start) do update set sent = u.sent + 1, updated_at = excluded.updated_at, row_version = u.row_version + 1
                where u.sent < $7
            returning sent
            """, ct, Guid.CreateVersion7(now), licenceId, kind, start, now, BaselineSeed.SystemUserId, limit).ConfigureAwait(false);
        return counted is not null && counted.Value <= limit;
    }

    /// <summary>Records a refusal against the licence (both windows, and the newest refusal's key) and gives back the answer.</summary>
    private static async Task<PushRelayAnswer> RefuseAsync(NpgsqlConnection c, Guid licenceId, DateTimeOffset now, PushRelayAnswer answer, CancellationToken ct)
    {
        await using var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        foreach (var kind in new[] { PushRelayWindows.Minute, PushRelayWindows.Day })
        {
            await PlatformDb.ExecuteAsync(c, tx, """
                insert into cp.push_relay_usage as u (id, push_relay_licence_id, window_kind, window_start, sent, refused, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, $3, $4, 0, 1, $5, $6, $5, $6, 1)
                on conflict (push_relay_licence_id, window_kind, window_start) do update set refused = u.refused + 1, updated_at = excluded.updated_at, row_version = u.row_version + 1
                """, ct, Guid.CreateVersion7(now), licenceId, kind, PushRelayWindows.StartOf(kind, now), now, BaselineSeed.SystemUserId).ConfigureAwait(false);
        }

        await PlatformDb.ExecuteAsync(c, tx, """
            update cp.push_relay_licences set last_refusal_code = $2, last_refusal_at = $3, updated_at = $3, row_version = row_version + 1 where id = $1
            """, ct, licenceId, RefusalCode(answer.Error!), now).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return answer;
    }

    /// <summary>The short code kept on the licence row (the error key without its prefix, at most 40 characters as the column allows).</summary>
    internal static string RefusalCode(string error)
    {
        var code = error.StartsWith("errors.push_relay.", StringComparison.Ordinal) ? error["errors.push_relay.".Length..] : error;
        return code.Length <= 40 ? code : code[..40];
    }

    private sealed record DeliveryRow(string Outcome, DateTimeOffset UpdatedAt);

    private static async Task<DeliveryRow?> DeliveryAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid licenceId, Guid notificationId, CancellationToken ct) =>
        (await PlatformDb.ReadAsync(c, tx, "select outcome_code, updated_at from cp.push_relay_deliveries where push_relay_licence_id = $1 and notification_id = $2",
            r => new DeliveryRow(r.GetString(0), r.GetFieldValue<DateTimeOffset>(1)), ct, licenceId, notificationId).ConfigureAwait(false)).FirstOrDefault();

    /// <summary>
    /// Takes the notification id for this send: a new record as <c>pending</c>, or an earlier record that asked to be tried again (or stayed pending past
    /// <see cref="StalePending"/>); false when another request holds it or it is already answered.
    /// </summary>
    private static async Task<bool> ClaimAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid licenceId, Guid notificationId, DateTimeOffset now, CancellationToken ct)
    {
        var inserted = await PlatformDb.ExecuteAsync(c, tx, """
            insert into cp.push_relay_deliveries (id, push_relay_licence_id, notification_id, sent_at, outcome_code, attempts, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, $4, 'pending', 1, $4, $5, $4, $5, 1)
            on conflict (push_relay_licence_id, notification_id) do nothing
            """, ct, Guid.CreateVersion7(now), licenceId, notificationId, now, BaselineSeed.SystemUserId).ConfigureAwait(false);
        if (inserted == 1)
        {
            return true;
        }

        return await PlatformDb.ExecuteAsync(c, tx, """
            update cp.push_relay_deliveries set outcome_code = 'pending', attempts = attempts + 1, sent_at = $3, updated_at = $3, row_version = row_version + 1
            where push_relay_licence_id = $1 and notification_id = $2 and (outcome_code = 'retry' or (outcome_code = 'pending' and updated_at <= $4))
            """, ct, licenceId, notificationId, now, now - StalePending).ConfigureAwait(false) == 1;
    }

    // ------------------------------------------------------------------ registration

    /// <summary>
    /// Registers an installation's key, or refreshes the licence facts of a key already registered (licence refresh, Build item 2). The request is signed by the
    /// key being registered (proof that the caller holds it). The licence file is checked like any applied entitlement (vendor key, signature, claims), must be
    /// an on-premises licence, must not be older than the newest one seen for the same customer, and the customer must not be a SaaS customer of this platform.
    /// The first key of a licence needs only the licence; a further key needs the endorsement of the licence's current key (a rotation: the current key then
    /// retires after <see cref="PushRelayRules.KeyOverlap"/>), so a copy of a licence file alone never takes over an installation (R-779).
    /// </summary>
    public async Task<PushRelayAnswer> RegisterAsync(PushRelayRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (NotReady(needsProvider: false) is { } notReady)
        {
            return notReady;
        }

        if (Headers(request) is not { } h)
        {
            return PushRelayAnswer.Refused(401, PushRelayErrors.SignatureMissing);
        }

        var now = clock.UtcNow;
        if (!PushRelayRules.IsFresh(h.Time, now, options.NonceWindowSeconds!.Value))
        {
            return PushRelayAnswer.Refused(401, PushRelayErrors.TimeOutsideWindow);
        }

        var parsed = PushRelayContent.ParseRegistration(request.Body);
        if (parsed.Value is not { } body)
        {
            return PushRelayAnswer.Refused(400, parsed.Error!, parsed.Problems);
        }

        if (!string.Equals(body.KeyId, h.KeyId, StringComparison.Ordinal)
            || !PushRelayProtocol.Verify(body.PublicKey, PushRelayProtocol.StringToSign(request.Method, request.Path, h.KeyId, h.Time, h.Nonce, request.Body), h.Signature))
        {
            return PushRelayAnswer.Refused(401, PushRelayErrors.SignatureInvalid);
        }

        await using var c = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var licence = await VerifyLicenceAsync(c, tx, body.Licence, now, cancellationToken).ConfigureAwait(false);
        if (licence.Error is { } licenceError)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return PushRelayAnswer.Refused(licenceError == PushRelayErrors.NotOnPremises ? 403 : 400, licenceError);
        }

        var facts = licence.Facts!;
        // One registration of a licence at a time: the row is made if it is new, then locked.
        var isNewLicence = await PlatformDb.ExecuteAsync(c, tx, """
            insert into cp.push_relay_licences (id, licence_code, licence_version, mobile_apps, licence_ends_on, licence_checked_at, status, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, $4, $5, $6, 'active', $6, $7, $6, $7, 1)
            on conflict (licence_code) do nothing
            """, cancellationToken, Guid.CreateVersion7(now), facts.Code, facts.Version, facts.MobileApps, facts.EndsOn, now, BaselineSeed.SystemUserId).ConfigureAwait(false) == 1;
        var row = (await PlatformDb.ReadAsync(c, tx, "select id, licence_version, status from cp.push_relay_licences where licence_code = $1 for update",
            r => (Id: r.GetGuid(0), Version: r.GetInt32(1), Status: r.GetString(2)), cancellationToken, facts.Code).ConfigureAwait(false)).Single();
        if (isNewLicence && PushRelayRules.LicenceRefusal(false, facts.MobileApps, facts.EndsOn, now) is { } firstRefusal)
        {
            // A licence the relay has never seen and that may not send (no add-on, or ended) leaves nothing behind.
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return PushRelayAnswer.Refused(403, firstRefusal);
        }

        if (facts.Version < row.Version)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return PushRelayAnswer.Refused(409, PushRelayErrors.LicenceOlder);
        }

        if (row.Status == "blocked")
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return PushRelayAnswer.Refused(403, PushRelayErrors.LicenceBlocked);
        }

        var existing = (await PlatformDb.ReadAsync(c, tx, """
            select id, push_relay_licence_id, public_key, revoked_at, retires_at from cp.push_relay_installations where key_id = $1 for update
            """, r => (Id: r.GetGuid(0), Licence: r.GetGuid(1), Key: r.GetFieldValue<byte[]>(2), Revoked: At(r, 3), Retires: At(r, 4)), cancellationToken, body.KeyId).ConfigureAwait(false)).FirstOrDefault();
        Guid installationId;
        string? replaced = null;
        DateTimeOffset? replacedRetires = null;
        if (existing.Id != Guid.Empty)
        {
            if (existing.Licence != row.Id || !existing.Key.AsSpan().SequenceEqual(body.PublicKey))
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return PushRelayAnswer.Refused(409, PushRelayErrors.KeyTaken);
            }

            if (PushRelayRules.KeyRefusal(existing.Revoked, existing.Retires, now) is { } keyRefusal)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return PushRelayAnswer.Refused(401, keyRefusal);
            }

            installationId = existing.Id;
        }
        else
        {
            var current = await PlatformDb.ReadAsync(c, tx, """
                select id, key_id, public_key from cp.push_relay_installations
                where push_relay_licence_id = $1 and revoked_at is null and retires_at is null
                """, r => (Id: r.GetGuid(0), KeyId: r.GetString(1), Key: r.GetFieldValue<byte[]>(2)), cancellationToken, row.Id).ConfigureAwait(false);
            if (current.Count > 0)
            {
                if (body.ReplacesKeyId is null || body.Endorsement is null)
                {
                    await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return PushRelayAnswer.Refused(409, PushRelayErrors.EndorsementRequired);
                }

                var endorser = current.FirstOrDefault(k => string.Equals(k.KeyId, body.ReplacesKeyId, StringComparison.Ordinal));
                if (endorser.KeyId is null
                    || !PushRelayProtocol.Verify(endorser.Key, PushRelayProtocol.EndorsementToSign(facts.Code, body.KeyId, body.PublicKey, h.Time, h.Nonce), body.Endorsement))
                {
                    await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return PushRelayAnswer.Refused(401, PushRelayErrors.EndorsementInvalid);
                }

                replaced = endorser.KeyId;
                replacedRetires = now + PushRelayRules.KeyOverlap;
                await PlatformDb.ExecuteAsync(c, tx, "update cp.push_relay_installations set retires_at = $2, updated_at = $3, row_version = row_version + 1 where id = $1",
                    cancellationToken, endorser.Id, replacedRetires, now).ConfigureAwait(false);
            }

            installationId = Guid.CreateVersion7(now);
            await PlatformDb.ExecuteAsync(c, tx, """
                insert into cp.push_relay_installations (id, push_relay_licence_id, key_id, public_key, registered_at, replaces_key_id, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, $3, $4, $5, $6, $5, $7, $5, $7, 1)
                """, cancellationToken, installationId, row.Id, body.KeyId, body.PublicKey, now, replaced, BaselineSeed.SystemUserId).ConfigureAwait(false);
        }

        if (!await UseNonceAsync(c, tx, installationId, h.Nonce, now, cancellationToken).ConfigureAwait(false))
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return PushRelayAnswer.Refused(401, PushRelayErrors.Replayed);
        }

        await PlatformDb.ExecuteAsync(c, tx, """
            update cp.push_relay_licences set licence_version = $2, mobile_apps = $3, licence_ends_on = $4, licence_checked_at = $5, updated_at = $5, row_version = row_version + 1 where id = $1
            """, cancellationToken, row.Id, facts.Version, facts.MobileApps, facts.EndsOn, now).ConfigureAwait(false);
        if (existing.Id == Guid.Empty || facts.Version != row.Version || isNewLicence)
        {
            // A new key, a rotation or a newer licence is a vendor-side event: the platform audit records it (no person; the address of the caller).
            await PlatformAudit.WriteAsync(c, tx, clock, null, existing.Id == Guid.Empty ? "push_relay.key_registered" : "push_relay.licence_refreshed", null,
                new { licence = facts.Code, key = body.KeyId, replaces = replaced, licence_version = facts.Version }, PlatformAudit.Success, request.IpAddress, request.CorrelationId,
                cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        var result = new PushRelayRegistrationResult(facts.Code, body.KeyId, facts.Version, facts.EndsOn, replaced, replacedRetires);
        // The key is registered; a licence that no longer carries the add-on, or has ended, is recorded (sending stops) and said so.
        return PushRelayRules.LicenceRefusal(false, facts.MobileApps, facts.EndsOn, now) is { } refusal
            ? new PushRelayAnswer(403, refusal, result)
            : new PushRelayAnswer(existing.Id == Guid.Empty ? 201 : 200, Body: result);
    }

    private sealed record LicenceFacts(string Code, int Version, bool MobileApps, DateOnly? EndsOn);

    /// <summary>The licence file checked as the platform checks any entitlement it applies, then the relay's own rules: on-premises, in force, not a SaaS customer here.</summary>
    private static async Task<(LicenceFacts? Facts, string? Error)> VerifyLicenceAsync(NpgsqlConnection c, NpgsqlTransaction tx, string licenceJson, DateTimeOffset now, CancellationToken ct)
    {
        SignedEntitlement signed;
        EntitlementClaims claims;
        try
        {
            signed = SignedEntitlement.Parse(licenceJson);
            claims = await EntitlementVerifier.VerifyAsync(c, tx, signed, now, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException or System.Text.Json.JsonException or FormatException or KeyNotFoundException)
        {
            return (null, PushRelayErrors.LicenceInvalid); // the reason is not echoed: a refused file says only that it is not a valid licence
        }

        var code = signed.Payload.Tenant;
        if (!PushRelayRules.MayUseRelay(claims.Deployment))
        {
            return (null, PushRelayErrors.NotOnPremises);
        }

        if (signed.Payload.EffectiveFrom > DateOnly.FromDateTime(now.UtcDateTime) || code.Length > 40)
        {
            return (null, PushRelayErrors.LicenceInvalid);
        }

        // A customer this platform runs (any registry row that is not an on-premises one) sends directly, never through the relay.
        var registered = await PlatformDb.ScalarAsync<string?>(c, tx, "select deployment_type from cp.tenants where code = $1", ct, code).ConfigureAwait(false);
        if (registered is not null && !PushRelayRules.MayUseRelay(registered))
        {
            return (null, PushRelayErrors.NotOnPremises);
        }

        return (new LicenceFacts(code, signed.Payload.Version, claims.HasAddon(Erp.Kernel.Contracts.Identity.MobileCodes.Entitlement), signed.Payload.ExpiresAt), null);
    }

    // ------------------------------------------------------------------ shared

    private sealed record SignedHeaders(string KeyId, long Time, string Nonce, byte[] Signature);

    /// <summary>The four headers in their shapes, or null when any is missing or malformed (nothing is looked up for such a request).</summary>
    private static SignedHeaders? Headers(PushRelayRequest request) =>
        PushRelayProtocol.IsKeyId(request.KeyId) && long.TryParse(request.Time, NumberStyles.None, CultureInfo.InvariantCulture, out var time) && PushRelayProtocol.IsNonce(request.Nonce)
            && PushRelayProtocol.FromBase64(request.Signature) is { Length: 64 } signature
            ? new SignedHeaders(request.KeyId!, time, request.Nonce!, signature)
            : null;

    /// <summary>Records the nonce of a key; false when the key already used it (a replay). Nonces are purged after the window, when their time can no longer pass.</summary>
    private static async Task<bool> UseNonceAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid installationId, string nonce, DateTimeOffset now, CancellationToken ct) =>
        await PlatformDb.ExecuteAsync(c, tx, """
            insert into cp.push_relay_nonces (id, push_relay_installation_id, nonce, seen_at, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, $4, $4, $5, $4, $5, 1)
            on conflict (push_relay_installation_id, nonce) do nothing
            """, ct, Guid.CreateVersion7(now), installationId, nonce, now, BaselineSeed.SystemUserId).ConfigureAwait(false) == 1;

    /// <summary>The refusal of a relay that is switched off or not set up: its own login, the time window, and (for sending) a provider.</summary>
    private PushRelayAnswer? NotReady(bool needsProvider = true)
    {
        if (!options.Enabled || options.ConnectionString is null || options.NonceWindowSeconds is null || (needsProvider && upstream.Provider is null))
        {
            return PushRelayAnswer.Refused(503, PushRelayErrors.NotConfigured);
        }

        return null;
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        var c = new NpgsqlConnection(options.ConnectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        return c;
    }

    private static DateTimeOffset? At(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetFieldValue<DateTimeOffset>(i);
}
