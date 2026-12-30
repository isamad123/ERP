using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Entitlements;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.Entitlements;

namespace Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;

/// <summary>
/// Drafting an entitlement change (FR-ADM-PLT-03; slice S1.17b Build item 8, ruling Q7). A change (modules, limits, term, maintenance date,
/// add-ons, edition) starts from the entitlement in force, becomes the next version with an effective date, is shown as a difference and, when
/// asked for, waits for a second platform user in <c>cp.platform_requests</c>. Applying needs the issuer's signed file (the private key is never
/// on the platform), see <see cref="PlatformRequests.ApplyAsync"/>. Nothing here changes a customer.
/// </summary>
public sealed class PlatformEntitlements(ControlPlaneOptions options, IClock clock) : IPlatformEntitlements
{
    public async Task<PlatformEntitlementDraftResult> PreviewAsync(PlatformCaller caller, PlatformEntitlementChange change, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var built = await BuildAsync(change, cancellationToken).ConfigureAwait(false);
        return built.Error is null
            ? new PlatformEntitlementDraftResult(true, Payload: JsonSerializer.SerializeToElement(built.Payload!.ToJson()), Differences: built.Differences)
            : new PlatformEntitlementDraftResult(false, built.Error, built.Errors);
    }

    public async Task<PlatformEntitlementDraftResult> AskAsync(PlatformCaller caller, PlatformEntitlementChange change, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        var built = await BuildAsync(change, cancellationToken).ConfigureAwait(false);
        await using var c = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        var error = built.Error ?? (string.IsNullOrWhiteSpace(change.Reason) || change.Reason.Length > 500 ? PlatformErrors.ReasonRequired : null);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var tenantId = built.TenantId;
        if (error is null)
        {
            await PlatformRequestStore.LockCustomerAsync(c, tx, tenantId, cancellationToken).ConfigureAwait(false); // G31 (A34)
            if (await PlatformDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from cp.platform_requests where tenant_id = $1 and kind = 'entitlement_change' and (status = 'approved' or (status = 'pending' and expires_at > $2)))",
                    cancellationToken, tenantId, clock.UtcNow).ConfigureAwait(false))
            {
                error = PlatformRequestErrors.AlreadyOpen;
            }
        }

        if (error is not null)
        {
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            await PlatformAudit.WriteAsync(c, null, clock, caller.UserId, "platform.entitlements.ask", tenantId == Guid.Empty ? null : tenantId, new { code = change.Code, error }, PlatformAudit.Refused, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
            return new PlatformEntitlementDraftResult(false, error, built.Errors);
        }

        // G31 (A35): the file's licence number (FR-KRN-ENT-10) is part of what is approved. `entitlement sign` keeps a number the payload has and gives one only to a
        // payload without, so the signed file carries exactly the approved text. Every asked change gets a number of its own; a preview has none.
        var now = clock.UtcNow;
        var payload = built.Payload! with { LicenceId = Guid.CreateVersion7(now) };
        var id = await PlatformRequestStore.InsertAsync(c, tx, now, caller.UserId, PlatformRequestKinds.EntitlementChange, tenantId, null, change.Reason!.Trim(), payload.ToJson(), cancellationToken).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(c, tx, clock, caller.UserId, "platform.entitlements.ask", tenantId, new { request = id, code = change.Code, version = payload.Version, licence_id = payload.LicenceId, effective_from = Day(payload.EffectiveFrom), reason = change.Reason.Trim() },
            PlatformAudit.Success, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        var row = await PlatformRequestStore.GetAsync(c, null, id, now, false, cancellationToken).ConfigureAwait(false);
        return new PlatformEntitlementDraftResult(true, Payload: JsonSerializer.SerializeToElement(payload.ToJson()), Differences: built.Differences, Request: row);
    }

    private sealed record Built(string? Error, IReadOnlyList<string>? Errors, Guid TenantId, EntitlementPayload? Payload, IReadOnlyList<PlatformEntitlementDiffLine>? Differences);

    private async Task<Built> BuildAsync(PlatformEntitlementChange change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        var code = change.Code?.Trim().ToLowerInvariant();
        await using var c = await PlatformDb.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        var tenantId = code is null ? null : await PlatformDb.ScalarAsync<Guid?>(c, null, "select id from cp.tenants where code = $1", cancellationToken, code).ConfigureAwait(false);
        if (tenantId is null)
        {
            return new Built(PlatformErrors.TenantUnknown, null, Guid.Empty, null, null);
        }

        var today = DateOnly.FromDateTime(clock.UtcNow.UtcDateTime);
        var current = (await PlatformDb.ReadAsync(c, null, """
            select edition, effective_from, expires_at, claims::text from cp.entitlements
            where tenant_id = $1 and status <> 'superseded' and (status <> 'scheduled' or effective_from <= $2) order by version desc limit 1
            """, r => (Edition: r.GetString(0), From: r.GetFieldValue<DateOnly>(1), To: r.IsDBNull(2) ? (DateOnly?)null : r.GetFieldValue<DateOnly>(2), Claims: r.GetString(3)), cancellationToken, tenantId, today).ConfigureAwait(false)).FirstOrDefault();
        if (current.Claims is null)
        {
            return new Built(PlatformErrors.EntitlementInvalid, ["no entitlement is installed"], tenantId.Value, null, null);
        }

        var highest = await PlatformDb.ScalarAsync<int?>(c, null, "select max(version) from cp.entitlements where tenant_id = $1", cancellationToken, tenantId).ConfigureAwait(false) ?? 0;
        try
        {
            var claims = JsonNode.Parse(current.Claims) as JsonObject ?? throw new InvalidDataException("The stored claims are not an object.");
            var before = (JsonObject)claims.DeepClone();
            var catalog = EntitlementCatalogs.Keys;
            if (change.Modules is { } modules)
            {
                var wanted = modules.Select(m => m.Trim()).Where(m => m.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
                var unknown = wanted.Where(m => !catalog.ModuleBaseKeys.ContainsKey(m)).ToList();
                if (unknown.Count > 0)
                {
                    return new Built(PlatformErrors.EntitlementInvalid, [$"unknown module: {string.Join(", ", unknown)}"], tenantId.Value, null, null);
                }

                var features = (claims["features"] as JsonArray ?? []).Select(f => f!.GetValue<string>()).ToList();
                foreach (var module in catalog.ModuleBaseKeys.Keys)
                {
                    var keys = catalog.KeysOf(module);
                    if (wanted.Contains(module, StringComparer.Ordinal))
                    {
                        if (!features.Contains(catalog.ModuleBaseKeys[module], StringComparer.Ordinal))
                        {
                            features.Add(catalog.ModuleBaseKeys[module]);
                        }
                    }
                    else
                    {
                        features.RemoveAll(f => keys.Contains(f, StringComparer.Ordinal));
                    }
                }

                claims["modules"] = new JsonArray(wanted.Select(m => (JsonNode)m).ToArray());
                claims["features"] = new JsonArray(features.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(f => (JsonNode)f).ToArray());
            }

            if (change.Limits is { Count: > 0 } limits)
            {
                var target = claims["limits"] as JsonObject ?? [];
                foreach (var (key, value) in limits)
                {
                    if (value < 0 || !catalog.Limits.Contains(key))
                    {
                        return new Built(PlatformErrors.EntitlementInvalid, [$"unknown or negative limit: {key}"], tenantId.Value, null, null);
                    }

                    target[key] = value;
                }

                claims["limits"] = target;
            }

            if (change.Addons is { } addons)
            {
                claims["addons"] = new JsonArray(addons.Select(a => a.Trim()).Where(a => a.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(a => (JsonNode)a).ToArray());
            }

            if (change.MaintenanceExpiresAt is not null || change.ClearMaintenance)
            {
                var term = claims["term"] as JsonObject ?? [];
                if (change.ClearMaintenance)
                {
                    term.Remove("maintenance_expires_at");
                }
                else
                {
                    term["maintenance_expires_at"] = Day(change.MaintenanceExpiresAt!.Value);
                }

                claims["term"] = term;
            }

            var edition = string.IsNullOrWhiteSpace(change.Edition) ? current.Edition : change.Edition.Trim();
            var from = change.EffectiveFrom ?? today;
            if (from < today)
            {
                return new Built(PlatformErrors.EntitlementInvalid, ["the effective date is in the past"], tenantId.Value, null, null);
            }

            var expires = change.ClearExpiry ? null : change.ExpiresAt ?? current.To;
            var payload = EntitlementPayload.FromJson(new JsonObject
            {
                ["tenant"] = code, ["version"] = highest + 1, ["edition"] = edition, ["effective_from"] = Day(from), ["expires_at"] = expires is { } e ? Day(e) : null, ["claims"] = claims,
            });
            _ = EntitlementCatalogs.Parse(payload.Claims);
            return new Built(null, null, tenantId.Value, payload, Differences(current.Edition, current.From, current.To, before, edition, payload));
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or InvalidOperationException or FormatException or ArgumentException)
        {
            return new Built(PlatformErrors.EntitlementInvalid, [ex.Message], tenantId.Value, null, null);
        }
    }

    /// <summary>The fields that differ between the entitlement in force and the proposed one, one line each.</summary>
    internal static List<PlatformEntitlementDiffLine> Differences(string currentEdition, DateOnly currentFrom, DateOnly? currentTo, JsonObject currentClaims, string proposedEdition, EntitlementPayload proposed)
    {
        var lines = new List<PlatformEntitlementDiffLine>();
        void Add(string field, string? now, string? next)
        {
            if (!string.Equals(now, next, StringComparison.Ordinal))
            {
                lines.Add(new PlatformEntitlementDiffLine(field, now, next));
            }
        }

        static string List(JsonNode? node) => node is JsonArray a ? string.Join(", ", a.Select(x => x!.GetValue<string>()).Order(StringComparer.Ordinal)) : string.Empty;
        Add("edition", currentEdition, proposedEdition);
        Add("effective_from", Day(currentFrom), Day(proposed.EffectiveFrom));
        Add("expires_at", currentTo is { } t ? Day(t) : null, proposed.ExpiresAt is { } p ? Day(p) : null);
        Add("modules", List(currentClaims["modules"]), List(proposed.Claims["modules"]));
        Add("features", List(currentClaims["features"]), List(proposed.Claims["features"]));
        Add("addons", List(currentClaims["addons"]), List(proposed.Claims["addons"]));
        var oldLimits = currentClaims["limits"] as JsonObject ?? [];
        var newLimits = proposed.Claims["limits"] as JsonObject ?? [];
        foreach (var key in oldLimits.Select(l => l.Key).Concat(newLimits.Select(l => l.Key)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            Add("limits." + key, oldLimits[key]?.ToJsonString(), newLimits[key]?.ToJsonString());
        }

        Add("term.maintenance_expires_at", (currentClaims["term"] as JsonObject)?["maintenance_expires_at"]?.GetValue<string>(), (proposed.Claims["term"] as JsonObject)?["maintenance_expires_at"]?.GetValue<string>());
        return lines;
    }

    private static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
