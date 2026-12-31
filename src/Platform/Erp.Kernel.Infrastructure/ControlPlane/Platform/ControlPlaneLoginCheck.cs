using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Platform;

/// <summary>What a host's control-plane login may do beyond a narrow role (review R-578 L2).</summary>
/// <param name="Login">The login the connection runs as.</param>
/// <param name="Superuser">The login is a superuser.</param>
/// <param name="CreateRole">The login may create roles.</param>
/// <param name="OwnsSchema">The login is, or is a member of, the owner of schema <c>cp</c> (as the migrator's owner login is).</param>
public sealed record ControlPlaneLoginVerdict(string Login, bool Superuser, bool CreateRole, bool OwnsSchema)
{
    /// <summary>True when the login can do more than a narrow host role: superuser, role creation or owner of the control plane.</summary>
    public bool TooBroad => Superuser || CreateRole || OwnsSchema;
}

/// <summary>
/// Review R-578 L2: asks the control plane what the host's own login may do, so a worker still started on the migrator's owner
/// login after an upgrade says so in its log (R-593) instead of running silently with rights it does not need. Read only.
/// </summary>
public static class ControlPlaneLoginCheck
{
    /// <summary>The references of the registered database servers' administrator credentials (slice X2, R-3340).</summary>
    public static async Task<IReadOnlyList<string>> AdministratorReferencesAsync(ControlPlaneOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        await using var connection = new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Sql.Command(connection, null, "select admin_secret_ref from cp.db_clusters", []);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var references = new List<string>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            references.Add(reader.GetString(0));
        }

        return references;
    }

    public static async Task<ControlPlaneLoginVerdict> InspectAsync(ControlPlaneOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        await using var connection = new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Sql.Command(connection, null, """
            select current_user::text, r.rolsuper, r.rolcreaterole,
                   coalesce((select pg_has_role(current_user, n.nspowner, 'MEMBER') from pg_namespace n where n.nspname = 'cp'), false)
            from pg_roles r where r.rolname = current_user
            """, []);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The control-plane login is not in pg_roles.");
        }

        return new ControlPlaneLoginVerdict(reader.GetString(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetBoolean(3));
    }
}
