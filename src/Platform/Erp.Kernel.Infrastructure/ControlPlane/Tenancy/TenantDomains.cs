using System.Security.Cryptography;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Tenancy;

/// <summary>
/// The anonymous custom-domain check over the control plane (S1.74a-r1). Review S1.74a2 L4 (R-1254 as amended): the set of pending tokens is read at most once a second, by
/// one caller at a time, so a flood of made-up tokens costs no control-plane connection each; a token found in the set is confirmed in the control plane (only
/// the holder of a real token gets that far), so a domain verified or removed stops answering at once.
/// </summary>
public sealed class DomainCheck(ControlPlaneOptions options) : IDomainCheck
{
    private static readonly TimeSpan ReloadEvery = TimeSpan.FromSeconds(1);
    private HashSet<string> pending = new(StringComparer.Ordinal);
    private long loadedAt;
    private int reading;

    public async Task<bool> IsPendingTokenAsync(string token, CancellationToken cancellationToken)
    {
        if (token.Length != 48 || !token.All(Uri.IsHexDigit))
        {
            return false;
        }

        if (!Volatile.Read(ref pending).Contains(token))
        {
            if (!await ReloadAsync(cancellationToken).ConfigureAwait(false) || !Volatile.Read(ref pending).Contains(token))
            {
                return false;
            }
        }

        return await TenantDomains.IsPendingTokenAsync(options, token, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads the pending tokens again unless they were read within the last second or another caller is reading them; true when this call read them.</summary>
    private async Task<bool> ReloadAsync(CancellationToken cancellationToken)
    {
        var last = Interlocked.Read(ref loadedAt);
        if ((last != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(last) < ReloadEvery) || Interlocked.CompareExchange(ref reading, 1, 0) != 0)
        {
            return false;
        }

        try
        {
            var tokens = new HashSet<string>(StringComparer.Ordinal);
            await using (var cp = new NpgsqlConnection(options.ConnectionString))
            {
                await cp.OpenAsync(cancellationToken).ConfigureAwait(false);
                await using var command = Sql.Command(cp, null, "select verification_token from cp.tenant_domains where domain_state = 'pending' and verification_token is not null", []);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    tokens.Add(reader.GetString(0));
                }
            }

            Volatile.Write(ref pending, tokens);
            Interlocked.Exchange(ref loadedAt, System.Diagnostics.Stopwatch.GetTimestamp());
            return true;
        }
        finally
        {
            Volatile.Write(ref reading, 0);
        }
    }
}

/// <summary>One host name of a customer.</summary>
public sealed record TenantDomain(string Host, bool IsPrimary, string State, DateTimeOffset CreatedAt, DateTimeOffset? VerifiedAt, DateTimeOffset? RemovedAt);

/// <summary>What adding a custom domain gives the operator: the address that must answer with the token before the domain is served.</summary>
public sealed record PendingDomain(string Host, string Token, string CheckAddress);

/// <summary>
/// Custom domains of a customer (S1.74a-r1, FR-KRN-TEN-08, ruling R-1254). A domain added by the operator (<c>tenant domain add</c>) is <c>pending</c> with a random
/// token; it is served only after <c>tenant domain verify</c> fetched <c>http://&lt;host&gt;/.well-known/erp-domain/&lt;token&gt;</c> and got the token back,
/// which proves the name reaches this installation (the anonymous answer comes from <c>DomainCheckEndpoints</c>, only for a pending token, never with customer
/// data). A removed domain is never served again and its name cannot be added again (the host stays unique). The primary host and the last served host are
/// never removed. Hosts provisioned before S1.74a stay <c>active</c>. SPF and DKIM of the sender remain the operator's DNS step (runbook).
/// </summary>
public sealed class TenantDomains(ControlPlaneOptions options, IClock clock, Func<Uri, CancellationToken, Task<string?>> fetch)
{
    public const string Pending = "pending";
    public const string Active = "active";
    public const string Removed = "removed";

    public async Task<PendingDomain> AddAsync(PlatformActor actor, string code, string host, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var name = HostNames.Normalize(host) ?? throw new ArgumentException($"'{host}' is not a valid host name.", nameof(host));
        var now = clock.UtcNow;
        await using var cp = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await cp.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var tenantId = await TenantIdAsync(cp, tx, code, cancellationToken).ConfigureAwait(false);
        if (await Sql.ScalarAsync<bool>(cp, tx, "select exists (select 1 from cp.tenant_domains where host = $1)", cancellationToken, name).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"The host {name} is already registered (a removed host is never registered again).");
        }

        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        await Sql.ExecuteAsync(cp, tx, """
            insert into cp.tenant_domains (id, tenant_id, host, is_primary, domain_state, verification_token, requested_by, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, false, 'pending', $4, $5, $6, $5, $6, $5)
            """, cancellationToken, Guid.CreateVersion7(now), tenantId, name, token, actor.Id, now).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(cp, tx, clock, actor, "tenant.domain_add", tenantId, new { code, host = name }, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PendingDomain(name, token, CheckAddress(name, token).ToString());
    }

    /// <summary>Fetches the check address; the domain is served only when it answered the token exactly.</summary>
    public async Task<bool> VerifyAsync(PlatformActor actor, string code, string host, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var name = HostNames.Normalize(host) ?? throw new ArgumentException($"'{host}' is not a valid host name.", nameof(host));
        await using var cp = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var tenantId = await TenantIdAsync(cp, null, code, cancellationToken).ConfigureAwait(false);
        var token = await Sql.ScalarAsync<string?>(cp, null,
            "select verification_token from cp.tenant_domains where tenant_id = $1 and host = $2 and domain_state = 'pending'", cancellationToken, tenantId, name).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"{name} is not a pending domain of {code}.");
        string? answer;
        try
        {
            answer = await fetch(CheckAddress(name, token), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
        {
            answer = null;
        }

        var ok = answer is not null && CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(answer.Trim()), System.Text.Encoding.UTF8.GetBytes(token));
        var now = clock.UtcNow;
        await using var tx = await cp.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (ok)
        {
            await Sql.ExecuteAsync(cp, tx, """
                update cp.tenant_domains set domain_state = 'active', verification_token = null, verified_at = $3, updated_at = $3, updated_by = $4, row_version = row_version + 1
                where tenant_id = $1 and host = $2 and domain_state = 'pending'
                """, cancellationToken, tenantId, name, now, actor.Id).ConfigureAwait(false);
        }

        await PlatformAudit.WriteAsync(cp, tx, clock, actor, "tenant.domain_verify", tenantId, new { code, host = name, verified = ok }, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ok;
    }

    public async Task RemoveAsync(PlatformActor actor, string code, string host, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var name = HostNames.Normalize(host) ?? throw new ArgumentException($"'{host}' is not a valid host name.", nameof(host));
        var now = clock.UtcNow;
        await using var cp = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await cp.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var tenantId = await TenantIdAsync(cp, tx, code, cancellationToken).ConfigureAwait(false);
        await Sql.ExecuteAsync(cp, tx, "select id from cp.tenant_domains where tenant_id = $1 for update", cancellationToken, tenantId).ConfigureAwait(false);
        var primary = await Sql.ScalarAsync<bool?>(cp, tx, "select is_primary from cp.tenant_domains where tenant_id = $1 and host = $2 and coalesce(domain_state, 'active') <> 'removed'",
            cancellationToken, tenantId, name).ConfigureAwait(false) ?? throw new InvalidOperationException($"{name} is not a domain of {code}.");
        var served = await Sql.ScalarAsync<long>(cp, tx, "select count(*) from cp.tenant_domains where tenant_id = $1 and tenant_database_id is null and coalesce(domain_state, 'active') = 'active'",
            cancellationToken, tenantId).ConfigureAwait(false);
        if (primary)
        {
            throw new InvalidOperationException($"{name} is the customer's primary host; it is not removed.");
        }

        var isServed = await Sql.ScalarAsync<bool>(cp, tx, "select coalesce(domain_state, 'active') = 'active' from cp.tenant_domains where tenant_id = $1 and host = $2", cancellationToken, tenantId, name).ConfigureAwait(false);
        if (isServed && served <= 1)
        {
            throw new InvalidOperationException($"{name} is the customer's last served host; it is not removed.");
        }

        await Sql.ExecuteAsync(cp, tx, """
            update cp.tenant_domains set domain_state = 'removed', verification_token = null, removed_at = $3, updated_at = $3, updated_by = $4, row_version = row_version + 1
            where tenant_id = $1 and host = $2
            """, cancellationToken, tenantId, name, now, actor.Id).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(cp, tx, clock, actor, "tenant.domain_remove", tenantId, new { code, host = name }, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Makes a domain that is served already the customer's first one (R-3396): links in e-mails and the answer to a company code name it from now on. The one that was first stays served
    /// and may be removed afterwards. The hosts of a UAT or sandbox copy are not touched. Returns the host that was first before.
    /// </summary>
    public async Task<string?> MakeFirstAsync(PlatformActor actor, string code, string host, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var name = HostNames.Normalize(host) ?? throw new ArgumentException($"'{host}' is not a valid host name.", nameof(host));
        var now = clock.UtcNow;
        await using var cp = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await cp.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var tenantId = await TenantIdAsync(cp, tx, code, cancellationToken).ConfigureAwait(false);
        await Sql.ExecuteAsync(cp, tx, "select id from cp.tenant_domains where tenant_id = $1 for update", cancellationToken, tenantId).ConfigureAwait(false);
        var isFirst = await Sql.ScalarAsync<bool?>(cp, tx,
            "select is_primary from cp.tenant_domains where tenant_id = $1 and host = $2 and tenant_database_id is null and coalesce(domain_state, 'active') = 'active'",
            cancellationToken, tenantId, name).ConfigureAwait(false) ?? throw new InvalidOperationException($"{name} is not a served domain of {code}: add and verify it first.");
        if (isFirst)
        {
            throw new InvalidOperationException($"{name} is the customer's first domain already.");
        }

        var before = await Sql.ScalarAsync<string?>(cp, tx,
            "select host from cp.tenant_domains where tenant_id = $1 and tenant_database_id is null and is_primary order by host limit 1", cancellationToken, tenantId).ConfigureAwait(false);
        await Sql.ExecuteAsync(cp, tx, """
            update cp.tenant_domains set is_primary = (host = $2), updated_at = $3, updated_by = $4, row_version = row_version + 1
            where tenant_id = $1 and tenant_database_id is null and is_primary <> (host = $2)
            """, cancellationToken, tenantId, name, now, actor.Id).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(cp, tx, clock, actor, "tenant.domain_make_first", tenantId, new { code, host = name, before }, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return before;
    }

    public async Task<IReadOnlyList<TenantDomain>> ListAsync(string code, CancellationToken cancellationToken)
    {
        await using var cp = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Sql.Command(cp, null, """
            select h.host, h.is_primary, coalesce(h.domain_state, 'active'), h.created_at, h.verified_at, h.removed_at
            from cp.tenant_domains h join cp.tenants t on t.id = h.tenant_id where t.code = $1 and h.tenant_database_id is null order by h.is_primary desc, h.host
            """, [code]);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<TenantDomain>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new TenantDomain(reader.GetString(0), reader.GetBoolean(1), reader.GetString(2), reader.GetFieldValue<DateTimeOffset>(3),
                reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4), reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5)));
        }

        return rows;
    }

    /// <summary>The anonymous check (<c>GET /.well-known/erp-domain/{token}</c>): true only for the token of a pending domain.</summary>
    public static async Task<bool> IsPendingTokenAsync(ControlPlaneOptions options, string token, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (token.Length != 48 || !token.All(Uri.IsHexDigit))
        {
            return false;
        }

        await using var cp = new NpgsqlConnection(options.ConnectionString);
        await cp.OpenAsync(cancellationToken).ConfigureAwait(false);
        return await Sql.ScalarAsync<bool>(cp, null, "select exists (select 1 from cp.tenant_domains where domain_state = 'pending' and verification_token = $1)", cancellationToken, token).ConfigureAwait(false);
    }

    public static Uri CheckAddress(string host, string token) => new($"http://{host}/.well-known/erp-domain/{token}");

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var cp = new NpgsqlConnection(options.ConnectionString);
        await cp.OpenAsync(cancellationToken).ConfigureAwait(false);
        return cp;
    }

    private static async Task<Guid> TenantIdAsync(NpgsqlConnection cp, NpgsqlTransaction? tx, string code, CancellationToken cancellationToken) =>
        await Sql.ScalarAsync<Guid?>(cp, tx, "select id from cp.tenants where code = $1", cancellationToken, code).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Customer {code} is not registered.");
}
