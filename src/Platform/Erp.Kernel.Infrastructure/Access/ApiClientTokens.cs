using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Identity;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Generated;
using Erp.Kernel.Infrastructure.Identity;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>
/// The OAuth client-credentials grant over the API clients (FR-KRN-IAM-05; slice S1.74a, R-1261). Issuing runs the very key check of an API key call
/// (<see cref="IApiKeyAuthenticator"/>: client known, active, not expired, caller inside the allow list, secret or the previous secret in its grace time), adds the request
/// to the client's usage (its calls are counted against the rate limit by the gate, like a key's), and signs a token with the customer tokens' signing key that lives <c>iam.api_client.token_minutes</c> (5 by default). Requested scopes
/// can only narrow the client's. Every later call with the token is checked against the client as it is then, so revoking a client or narrowing its scopes acts at once.
/// </summary>
public sealed class ApiClientTokenService(
    ITenantConnectionProvider tenant,
    ITenantContext tenantContext,
    IClock clock,
    IApiKeyAuthenticator authenticator,
    IApiClientMeter meter,
    JwtAccessTokenIssuer issuer,
    IPasswordHasher hasher) : IApiClientTokens
{
    private const int DefaultMinutes = 5;

    /// <summary>The security event of an issued token (client id and scopes only).</summary>
    public const string TokenIssuedEvent = "iam.api_client_token_issued";

    public async Task<ApiClientToken> IssueAsync(string clientId, string secret, IReadOnlyList<string>? requestedScopes, string? callerAddress, CancellationToken cancellationToken)
    {
        var result = await authenticator.AuthenticateAsync(clientId + "." + secret, callerAddress, cancellationToken).ConfigureAwait(false);
        if (result.Principal is not { } principal)
        {
            return new ApiClientToken(null, 0, [], "invalid_client", result.Failure, result.ClientRowId);
        }

        var scopes = requestedScopes is null || requestedScopes.Count == 0 ? principal.Scopes : requestedScopes.Distinct(StringComparer.Ordinal).ToList();
        if (scopes.Except(principal.Scopes, StringComparer.Ordinal).Any())
        {
            return new ApiClientToken(null, 0, [], "invalid_scope", ApiKeyFailure.None, principal.Id);
        }

        int minutes;
        string generation;
        await using (var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false))
        await using (var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            minutes = await AccessDb.SettingIntAsync(c, tx, KernelSettingKeys.IamApiClientTokenMinutes, DefaultMinutes, cancellationToken).ConfigureAwait(false);
            // Which secret issued the token (review S1.74a1 M6): the current one, else the previous one in its grace time (the key check accepted one of them).
            var hashes = (await ApiClientService.ReadAsync(c, tx, "select secret_hash, previous_secret_hash from iam.api_clients where id = $1", r => (Current: r.GetString(0),
                Previous: r.IsDBNull(1) ? null : r.GetString(1)), cancellationToken, principal.Id).ConfigureAwait(false)).Single();
            generation = Generation(hasher.Verify(secret, hashes.Current, hasher.Algorithm, out _) || hashes.Previous is null ? hashes.Current : hashes.Previous);
            minutes = Math.Clamp(minutes, 1, 60);

            // Every issued token is recorded (review S1.74a1 L2, R-1250): which client, which scopes, how long; never the token or the secret.
            await Erp.Kernel.Infrastructure.Audit.AuditDb.AppendSecurityEventAsync(c, tx, new Erp.Kernel.Infrastructure.Audit.SecurityEventRecord(clock.UtcNow, TokenIssuedEvent, principal.ClientId,
                principal.Id.ToString(), Erp.Kernel.Infrastructure.Audit.Severities.Info,
                new System.Text.Json.Nodes.JsonObject { ["scopes"] = new System.Text.Json.Nodes.JsonArray([.. scopes.Select(x => (System.Text.Json.Nodes.JsonNode)x)]), ["minutes"] = minutes, ["ip_address"] = callerAddress },
                Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId), cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        var (token, _) = issuer.IssueClient(principal.Id, principal.ClientId, principal.Name, tenantContext.TenantCode, scopes, clock.UtcNow, TimeSpan.FromMinutes(minutes), generation);
        meter.Record(principal.Id, 200, 0, false); // the token request is in the client's usage; its calls are counted against the limit by the gate
        return new ApiClientToken(token, minutes * 60, scopes, null, ApiKeyFailure.None, principal.Id);
    }

    public async Task<ApiKeyResult> RecheckAsync(Guid clientRowId, string? secretGeneration, IReadOnlyList<string> tokenScopes, string? callerAddress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tokenScopes);
        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var row = (await ApiClientService.ReadAsync(c, null, """
            select client_id, name, scopes, ip_allow, rate_limit_per_minute, expires_at, status, secret_hash, previous_secret_hash, previous_valid_until
            from iam.api_clients where id = $1 and not is_deleted
            """, r => (ClientId: r.GetString(0), Name: r.GetString(1), Scopes: r.GetFieldValue<string[]>(2), IpAllow: r.GetFieldValue<string[]>(3), Rate: r.GetInt32(4),
                ExpiresAt: r.IsDBNull(5) ? (DateTimeOffset?)null : r.GetFieldValue<DateTimeOffset>(5), Status: r.GetString(6), Current: r.GetString(7),
                Previous: r.IsDBNull(8) ? null : r.GetString(8), PreviousUntil: r.IsDBNull(9) ? (DateTimeOffset?)null : r.GetFieldValue<DateTimeOffset>(9)),
            cancellationToken, clientRowId).ConfigureAwait(false)).SingleOrDefault();
        if (row.ClientId is null)
        {
            return new ApiKeyResult(null, ApiKeyFailure.Unknown, null);
        }

        // Review S1.74a1 M6: a token of a rotated secret lives only as long as that secret's grace time, like a key of it.
        var ofCurrent = string.Equals(secretGeneration, Generation(row.Current), StringComparison.Ordinal);
        var ofPrevious = row.Previous is not null && string.Equals(secretGeneration, Generation(row.Previous), StringComparison.Ordinal) && row.PreviousUntil is { } until && until > now;
        if (!ofCurrent && !ofPrevious)
        {
            return new ApiKeyResult(null, ApiKeyFailure.SecretInvalid, clientRowId);
        }

        if (row.Status != "active")
        {
            return new ApiKeyResult(null, row.Status == "expired" ? ApiKeyFailure.Expired : ApiKeyFailure.Revoked, clientRowId);
        }

        if (row.ExpiresAt is { } expires && expires <= now)
        {
            return new ApiKeyResult(null, ApiKeyFailure.Expired, clientRowId);
        }

        if (!System.Net.IPAddress.TryParse(callerAddress, out var caller) || !IpRanges.Allows(row.IpAllow, caller))
        {
            return new ApiKeyResult(null, ApiKeyFailure.IpNotAllowed, clientRowId);
        }

        // The token's scopes that the client still has and that are still API scopes.
        var scopes = await ApiClientService.ReadAsync(c, null, "select code from iam.permissions where is_api_client and retired_at is null and code = any($1) and code = any($2) order by code",
            r => r.GetString(0), cancellationToken, (object)row.Scopes, tokenScopes.ToArray()).ConfigureAwait(false);
        return new ApiKeyResult(new ApiKeyPrincipal(clientRowId, row.ClientId, row.Name, scopes, row.Rate), ApiKeyFailure.None, clientRowId);
    }

    /// <summary>A short fingerprint of a stored secret hash (the hash, never the secret): names which secret issued a token.</summary>
    private static string Generation(string storedHash) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(storedHash)))[..16].ToLowerInvariant();
}
