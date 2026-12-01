using System.Text.Json;
using Erp.BuildingBlocks.Domain.Time;
using Npgsql;
using NpgsqlTypes;

namespace Erp.Kernel.Infrastructure.ControlPlane.Platform;

/// <summary>The vendor staff member an operator action is attributed to (cp.platform_users, FR-ADM-PLT-10).</summary>
public sealed record PlatformActor(Guid Id, string Email, string Role);

/// <summary>
/// Writes cp.platform_audit, the append-only record of every vendor-side action (FR-ADM-PLT-10, FR-ADM-PLT-11). Slice S1.17a:
/// also every sign-in and failure, with the caller's address and the request's correlation id, and the outcome (success,
/// refused by a role or rule, failed sign-in step). A failed sign-in with an e-mail that is no platform user has no person.
/// </summary>
public static class PlatformAudit
{
    public const string Success = "success";
    public const string Refused = "refused";
    public const string Failed = "failed";

    public static Task WriteAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, IClock clock, PlatformActor actor, string action, Guid? tenantId, object details, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return WriteAsync(connection, transaction, clock, actor.Id, action, tenantId, details, Success, null, null, cancellationToken);
    }

    /// <summary>One audit row; <paramref name="platformUserId"/> is null only for a sign-in with an unknown e-mail.</summary>
    public static async Task WriteAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, IClock clock, Guid? platformUserId, string action, Guid? tenantId, object details,
        string outcome, string? ipAddress, Guid? correlationId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(clock);
        var now = clock.UtcNow;
        var id = Guid.CreateVersion7(now);
        await using var command = Sql.Command(connection, transaction, """
            insert into cp.platform_audit (id, platform_user_id, action, tenant_id, occurred_at, details, ip_address, correlation_id, outcome, created_at, created_by)
            values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $5, $10)
            """, [id, platformUserId, action, tenantId, now, null, null, correlationId, outcome, platformUserId ?? id]);
        command.Parameters[5] = new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = JsonSerializer.Serialize(details) };
        command.Parameters[6] = new NpgsqlParameter
        {
            NpgsqlDbType = NpgsqlDbType.Inet,
            Value = ipAddress is not null && System.Net.IPAddress.TryParse(ipAddress, out var ip) ? ip : DBNull.Value,
        };
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
