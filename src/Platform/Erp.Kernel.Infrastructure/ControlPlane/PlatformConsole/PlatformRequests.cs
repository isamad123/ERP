using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Entitlements;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;

/// <summary>
/// Requests held for a second platform user (FR-ADM-PLT-03, -10, -11; slice S1.17b, rulings Q7, Q8; FR-XM-32 by analogy). The asker's reason is
/// kept; the approver is never the asker and never a person whose account the asker created or reset (S1.17a review finding 4); a request
/// ends after seven days; suspend, resume and the held user changes happen when the approval is given, an entitlement change when the issuer's
/// signed file with exactly the approved payload is applied. <paramref name="apiOptions"/> is the console's login for requests and users; suspend, resume and
/// entitlements use the services' own login (the second control-plane login, R-099).
/// </summary>
/// <remarks>Slice S1.63a: the fleet kinds (<c>fleet_run</c>, <c>tenant_maintenance</c>, <c>fleet_rollback</c>) are carried out by <paramref name="fleet"/> as the approver.</remarks>
/// <remarks>Slice G19 (R-3372): <paramref name="offboarding"/> closes a customer on approval and judges a deletion before it is approved; the approved deletion is started by itself afterwards.</remarks>
/// <remarks>Slice S1.77a (R-778): an approved <c>push_relay_unblock</c> is carried out by <paramref name="pushRelay"/> as the approver.</remarks>
public sealed class PlatformRequests(ControlPlaneOptions apiOptions, IClock clock, IPlatformUsers users, TenantLifecycle lifecycle, EntitlementApplier entitlements, Fleet.FleetService? fleet = null,
    PushRelay.PushRelayConsole? pushRelay = null, Func<Offboarding.OffboardingService>? offboarding = null) : IPlatformRequests
{
    public async Task<IReadOnlyList<PlatformRequestRow>> ListAsync(PlatformCaller caller, string? view, string? tenantCode, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        return await PlatformRequestStore.ListAsync(c, view is "mine" or "all" ? view : "open", caller.UserId, tenantCode?.Trim().ToLowerInvariant(), clock.UtcNow, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PlatformRequestRow?> GetAsync(PlatformCaller caller, Guid id, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        return await PlatformRequestStore.GetAsync(c, null, id, clock.UtcNow, false, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PlatformRequestResult> AskLifecycleAsync(PlatformCaller caller, string kind, string? tenantCode, string? reason, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        var action = "platform.request.ask." + kind;
        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var code = tenantCode?.Trim().ToLowerInvariant();
        var tenantId = code is null ? null : await PlatformDb.ScalarAsync<Guid?>(c, tx, "select id from cp.tenants where code = $1", cancellationToken, code).ConfigureAwait(false);
        (Guid Id, string Status)? tenant = null;
        if (tenantId is { } customer)
        {
            // G31 (A34): the lock first, then the state in a statement of its own, so it is the state after another request about this customer ended.
            await PlatformRequestStore.LockCustomerAsync(c, tx, customer, cancellationToken).ConfigureAwait(false);
            tenant = (customer, await PlatformDb.ScalarAsync<string>(c, tx, "select status from cp.tenants where id = $1", cancellationToken, customer).ConfigureAwait(false) ?? string.Empty);
        }

        string? error = kind is not (PlatformRequestKinds.TenantSuspend or PlatformRequestKinds.TenantResume) ? PlatformErrors.InvalidRequest
            : tenant is null ? PlatformErrors.TenantUnknown
            : string.IsNullOrWhiteSpace(reason) || reason.Length > 500 ? PlatformErrors.ReasonRequired
            // G19 (R-3372): a closed customer is opened again by the same request as a suspended one, until the deletion began (judged again when it is approved).
            : tenant.Value.Status != (kind == PlatformRequestKinds.TenantSuspend ? "active" : "suspended") && !(kind == PlatformRequestKinds.TenantResume && tenant.Value.Status == "offboarding") ? PlatformErrors.TenantState
            : null;
        if (error is null && await PlatformDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from cp.platform_requests where tenant_id = $1 and kind = $2 and status in ('pending', 'approved') and (status = 'approved' or expires_at > $3))",
                cancellationToken, tenant!.Value.Id, kind, clock.UtcNow).ConfigureAwait(false))
        {
            error = PlatformRequestErrors.AlreadyOpen;
        }

        if (error is not null)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            await AuditAsync(c, null, caller.UserId, action, tenant?.Id, new { tenant = code, error }, PlatformAudit.Refused, request, cancellationToken).ConfigureAwait(false);
            return PlatformRequestResult.Refused(error);
        }

        var now = clock.UtcNow;
        var id = await PlatformRequestStore.InsertAsync(c, tx, now, caller.UserId, kind, tenant!.Value.Id, null, reason!.Trim(), new { tenant = code }, cancellationToken).ConfigureAwait(false);
        await AuditAsync(c, tx, caller.UserId, action, tenant.Value.Id, new { request = id, reason = reason.Trim() }, PlatformAudit.Success, request, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PlatformRequestResult(true, Request: await PlatformRequestStore.GetAsync(c, null, id, now, false, cancellationToken).ConfigureAwait(false));
    }

    public async Task<PlatformRequestResult> ApproveAsync(PlatformCaller caller, Guid id, string? note, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        if (offboarding is not null && await RefusedDeletionAsync(caller, id, request, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var decided = await DecideAsync(caller, id, note, approve: true, request, cancellationToken).ConfigureAwait(false);
        // S1.74a-r1 (R-1252): an approved tenant move is carried out by the operator's `tenant move`, which needs the database tools and runs for long.
        if (!decided.Done || decided.Request is not { } row || row.Kind is PlatformRequestKinds.EntitlementChange || StartedByItself(row.Kind))
        {
            return decided;
        }

        return await RunAsync(caller, row, null, request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Kinds whose approval changes nothing: a person starts them afterwards, with the operator's command or on their own page (G19: the deletion of a customer).</summary>
    private static bool StartedByItself(string kind) => kind is PlatformRequestKinds.TenantMove or PlatformRequestKinds.LicenceClockReset or PlatformRequestKinds.TenantDelete;

    /// <summary>G19 (R-3372): a deletion whose conditions no longer hold is not approved. The request stays: it can be approved once they hold again, or withdrawn.</summary>
    private async Task<PlatformRequestResult?> RefusedDeletionAsync(PlatformCaller caller, Guid id, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        var row = await PlatformRequestStore.GetAsync(c, null, id, clock.UtcNow, false, cancellationToken).ConfigureAwait(false);
        if (row is not { Kind: PlatformRequestKinds.TenantDelete, Status: PlatformRequestStatuses.Pending } || await offboarding!().CheckApprovalAsync(row, cancellationToken).ConfigureAwait(false) is not { } error)
        {
            return null;
        }

        await AuditAsync(c, null, caller.UserId, "platform.request.approve", null, new { request = id, kind = row.Kind, error }, PlatformAudit.Refused, request, cancellationToken).ConfigureAwait(false);
        return PlatformRequestResult.Refused(error);
    }

    public Task<PlatformRequestResult> RejectAsync(PlatformCaller caller, Guid id, string? note, PlatformRequestInfo request, CancellationToken cancellationToken) =>
        DecideAsync(caller, id, note, approve: false, request, cancellationToken);

    public async Task<PlatformRequestResult> WithdrawAsync(PlatformCaller caller, Guid id, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        var row = await PlatformRequestStore.GetAsync(c, tx, id, now, true, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return PlatformRequestResult.Missing;
        }

        var error = row.RequestedBy != caller.UserId ? PlatformErrors.Forbidden : row.Status is not (PlatformRequestStatuses.Pending or PlatformRequestStatuses.Approved) ? PlatformRequestErrors.NotPending : null;
        if (error is not null)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            await AuditAsync(c, null, caller.UserId, "platform.request.withdraw", null, new { request = id, error }, PlatformAudit.Refused, request, cancellationToken).ConfigureAwait(false);
            return PlatformRequestResult.Refused(error);
        }

        await PlatformRequestStore.SetStatusAsync(c, tx, id, PlatformRequestStatuses.Withdrawn, caller.UserId, now, cancellationToken).ConfigureAwait(false);
        await AuditAsync(c, tx, caller.UserId, "platform.request.withdraw", null, new { request = id, kind = row.Kind }, PlatformAudit.Success, request, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PlatformRequestResult(true, Request: await PlatformRequestStore.GetAsync(c, null, id, now, false, cancellationToken).ConfigureAwait(false));
    }

    public async Task<PlatformRequestResult> ApplyAsync(PlatformCaller caller, Guid id, string? signedEntitlementJson, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        var row = await PlatformRequestStore.GetAsync(c, null, id, clock.UtcNow, false, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return PlatformRequestResult.Missing;
        }

        var allowed = row.Kind == PlatformRequestKinds.EntitlementChange ? PlatformRoles.Allows(caller.Role, PlatformPermissions.EntitlementsManage) : PlatformRequestRules.MayApprove(row.Kind, caller.Role);
        var error = !allowed ? PlatformErrors.Forbidden : row.Status != PlatformRequestStatuses.Approved ? PlatformRequestErrors.NotApproved
            : StartedByItself(row.Kind) ? PlatformErrors.InvalidRequest : null; // G19: not carried out here, and not spoiled by the attempt
        if (error is not null)
        {
            await AuditAsync(c, null, caller.UserId, "platform.request.apply", null, new { request = id, error }, PlatformAudit.Refused, request, cancellationToken).ConfigureAwait(false);
            return PlatformRequestResult.Refused(error);
        }

        return await RunAsync(caller, row, signedEntitlementJson, request, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PlatformRequestResult> DecideAsync(PlatformCaller caller, Guid id, string? note, bool approve, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        var action = approve ? "platform.request.approve" : "platform.request.reject";
        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        var row = await PlatformRequestStore.GetAsync(c, tx, id, now, true, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return PlatformRequestResult.Missing;
        }

        var touched = await PlatformRequestStore.TouchedAsync(c, tx, row.RequestedBy, caller.UserId, cancellationToken).ConfigureAwait(false);
        var error = PlatformRequestRules.Refusal(row.Kind, row.Status, row.RequestedBy, row.TargetUserId, row.ExpiresAt, caller.UserId, caller.Role, touched, now)
            ?? (note is { Length: > 500 } ? PlatformErrors.InvalidRequest : null);
        if (error is not null)
        {
            if (error == PlatformRequestErrors.Expired)
            {
                await PlatformRequestStore.SetStatusAsync(c, tx, id, PlatformRequestStatuses.Expired, caller.UserId, now, cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            }

            await AuditAsync(c, null, caller.UserId, action, null, new { request = id, kind = row.Kind, error }, PlatformAudit.Refused, request, cancellationToken).ConfigureAwait(false);
            return PlatformRequestResult.Refused(error);
        }

        await PlatformDb.ExecuteAsync(c, tx, """
            update cp.platform_requests set status = $2, decided_by = $3, decided_at = $4, decision_note = $5, updated_at = $4, updated_by = $3, row_version = row_version + 1 where id = $1
            """, cancellationToken, id, approve ? PlatformRequestStatuses.Approved : PlatformRequestStatuses.Rejected, caller.UserId, now, note?.Trim()).ConfigureAwait(false);
        await AuditAsync(c, tx, caller.UserId, action, null, new { request = id, kind = row.Kind, asked_by = row.RequestedBy, note = note?.Trim() }, PlatformAudit.Success, request, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PlatformRequestResult(true, Request: await PlatformRequestStore.GetAsync(c, null, id, now, false, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Carries out an approved request and records applied or failed; the request keeps the words of a refusal (never a secret).</summary>
    private async Task<PlatformRequestResult> RunAsync(PlatformCaller applier, PlatformRequestRow row, string? signedJson, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        string? error = null;
        object result = new { };
        try
        {
            switch (row.Kind)
            {
                case PlatformRequestKinds.UserCreate or PlatformRequestKinds.UserReset or PlatformRequestKinds.UserRole:
                    var done = await users.ApplyApprovedAsync(row.RequestedBy, row.Kind, row.Payload, row.Id, request, cancellationToken).ConfigureAwait(false);
                    error = done.Done ? null : done.Error ?? PlatformErrors.NotFound;
                    result = new { user = done.User?.Id, link_sent = done.LinkSent };
                    break;
                case PlatformRequestKinds.TenantSuspend or PlatformRequestKinds.TenantResume:
                    var actor = new PlatformActor(applier.UserId, applier.Email, applier.Role);
                    var text = $"{row.Reason} (request {row.Id}, asked by {row.RequestedByEmail})";
                    if (row.Kind == PlatformRequestKinds.TenantSuspend)
                    {
                        await lifecycle.SuspendAsync(actor, row.TenantCode!, text, cancellationToken).ConfigureAwait(false);
                    }
                    else if (offboarding is not null && await ClosedAsync(row.TenantCode!, cancellationToken).ConfigureAwait(false))
                    {
                        error = await offboarding().CancelAsync(actor, row, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await lifecycle.ResumeAsync(actor, row.TenantCode!, text, cancellationToken).ConfigureAwait(false);
                    }

                    result = new { tenant = row.TenantCode };
                    break;
                case PlatformRequestKinds.TenantClose when offboarding is not null:
                    (error, result) = await offboarding().ApplyCloseAsync(new PlatformActor(applier.UserId, applier.Email, applier.Role), row, cancellationToken).ConfigureAwait(false);
                    break;
                case PlatformRequestKinds.EntitlementChange:
                    (error, result) = await ApplyEntitlementAsync(applier, row, signedJson, cancellationToken).ConfigureAwait(false);
                    break;
                case PlatformRequestKinds.FleetRun or PlatformRequestKinds.TenantMaintenance or PlatformRequestKinds.FleetRollback when fleet is not null:
                    (error, result) = await fleet.ApplyApprovedAsync(new PlatformActor(applier.UserId, applier.Email, applier.Role), row, cancellationToken).ConfigureAwait(false);
                    break;
                case PlatformRequestKinds.PushRelayUnblock when pushRelay is not null:
                    (error, result) = await pushRelay.ApplyUnblockAsync(applier.UserId, row.Id, row.Payload, cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    error = PlatformErrors.InvalidRequest;
                    break;
            }
        }
        catch (InvalidOperationException ex)
        {
            error = row.Kind is PlatformRequestKinds.TenantSuspend or PlatformRequestKinds.TenantResume ? PlatformErrors.TenantState : PlatformErrors.EntitlementInvalid;
            result = new { error, detail = ex.Message };
        }

        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        // A signed file that does not match leaves the request approved so the right file can be sent; any other refusal ends it as failed.
        var keepOpen = error is PlatformErrors.EntitlementMismatch or PlatformErrors.EntitlementInvalid && row.Kind == PlatformRequestKinds.EntitlementChange;
        if (!keepOpen)
        {
            await PlatformDb.ExecuteAsync(c, null, """
                update cp.platform_requests set status = $2, applied_by = $3, applied_at = $4, result = $5, updated_at = $4, updated_by = $3, row_version = row_version + 1 where id = $1
                """, cancellationToken, row.Id, error is null ? PlatformRequestStatuses.Applied : PlatformRequestStatuses.Failed, applier.UserId, now, PlatformDb.Json.Of(error is null ? result : new { error })).ConfigureAwait(false);
        }

        var about = row.TenantCode is null ? (Guid?)null : await PlatformDb.ScalarAsync<Guid?>(c, null, "select id from cp.tenants where code = $1", cancellationToken, row.TenantCode).ConfigureAwait(false);
        await AuditAsync(c, null, applier.UserId, "platform.request.apply", about, new { request = row.Id, kind = row.Kind, error }, error is null ? PlatformAudit.Success : PlatformAudit.Failed, request, cancellationToken).ConfigureAwait(false);
        var fresh = await PlatformRequestStore.GetAsync(c, null, row.Id, now, false, cancellationToken).ConfigureAwait(false);
        return error is null ? new PlatformRequestResult(true, Request: fresh) : new PlatformRequestResult(false, error, Request: fresh);
    }

    private async Task<bool> ClosedAsync(string tenantCode, CancellationToken cancellationToken)
    {
        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        return await PlatformDb.ScalarAsync<bool>(c, null, "select exists (select 1 from cp.tenants where code = $1 and status = 'offboarding')", cancellationToken, tenantCode).ConfigureAwait(false);
    }

    private async Task<(string? Error, object Result)> ApplyEntitlementAsync(PlatformCaller applier, PlatformRequestRow row, string? signedJson, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(signedJson))
        {
            return (PlatformErrors.EntitlementInvalid, new { });
        }

        SignedEntitlement signed;
        try
        {
            signed = SignedEntitlement.Parse(signedJson);
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException or FormatException or InvalidOperationException)
        {
            return (PlatformErrors.EntitlementInvalid, new { detail = ex.Message });
        }

        // What was approved is what is applied: the issuer's file must carry exactly the approved payload (canonical JSON, byte for byte), its licence number included,
        // which the payload has since the change was asked for (G31, A35).
        var approved = EntitlementPayload.FromJson(System.Text.Json.Nodes.JsonNode.Parse(row.Payload.GetRawText()) as System.Text.Json.Nodes.JsonObject ?? throw new InvalidDataException("The request holds no payload."));
        if (!CanonicalJson.Bytes(approved.ToJson()).AsSpan().SequenceEqual(CanonicalJson.Bytes(signed.Payload.ToJson())) || !string.Equals(signed.Payload.Tenant, row.TenantCode, StringComparison.Ordinal))
        {
            return (PlatformErrors.EntitlementMismatch, new { });
        }

        try
        {
            var done = await entitlements.ApplyAsync(new PlatformActor(applier.UserId, applier.Email, applier.Role), row.TenantCode!, signedJson, cancellationToken).ConfigureAwait(false);
            return (null, new { version = done.Version, status = done.Status, effective_from = done.EffectiveFrom.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) });
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException)
        {
            // The applier refuses with its reason (unknown or revoked key, wrong signature, version not higher, expired, unknown module).
            return (PlatformErrors.EntitlementInvalid, new { detail = ex.Message });
        }
    }

    private Task AuditAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid user, string action, Guid? tenantId, object details, string outcome, PlatformRequestInfo request, CancellationToken ct) =>
        PlatformAudit.WriteAsync(c, tx, clock, user, action, tenantId, details, outcome, request.IpAddress, request.CorrelationId, ct);
}
