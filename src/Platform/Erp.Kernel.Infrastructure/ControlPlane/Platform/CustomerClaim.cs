using Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Platform;

/// <summary>
/// One process at a time works on a customer: a session lock of the control database, held on a connection of its own for as long as the work runs. A process that stops, however it stops, lets go of it, so
/// "nobody holds it" is the one proof that the work was cut off; no process can say that of another from its own memory (G19, R-3720).
/// </summary>
internal sealed class CustomerClaim : IAsyncDisposable
{
    /// <summary>The deletion of a customer who left.</summary>
    public const string Leaving = "cp.offboarding";

    /// <summary>The move of a customer to another server, by the console or by the command.</summary>
    public const string Move = "cp.tenant_move";

    private readonly NpgsqlConnection _connection;

    private CustomerClaim(NpgsqlConnection connection) => _connection = connection;

    /// <summary>The claim, or null when another process (or this one) already holds it.</summary>
    public static async Task<CustomerClaim?> TryAsync(ControlPlaneOptions options, string work, string code, CancellationToken ct)
    {
        var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(options.ConnectionString) { Pooling = false, KeepAlive = 30, ApplicationName = "erp-" + work[3..] }.ConnectionString);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            if (await Sql.ScalarAsync<bool>(connection, null, "select pg_try_advisory_lock(hashtextextended($1::text || ':' || $2::text, 0))", ct, work, code).ConfigureAwait(false))
            {
                return new CustomerClaim(connection);
            }
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        await connection.DisposeAsync().ConfigureAwait(false);
        return null;
    }

    /// <summary>Whether any process holds the claim at this moment. It only looks: a page that is read never takes the lock from somebody who is about to begin.</summary>
    public static Task<bool> HeldAsync(NpgsqlConnection control, string work, string code, CancellationToken ct) => PlatformDb.ScalarAsync<bool>(control, null, """
        with k as (select hashtextextended($1::text || ':' || $2::text, 0) as key)
        select exists (select 1 from pg_locks l, k where l.locktype = 'advisory' and l.granted and l.objsubid = 1 and l.database = (select oid from pg_database where datname = current_database())
            and l.classid::bigint = ((k.key >> 32) & 4294967295) and l.objid::bigint = (k.key & 4294967295))
        """, ct, work, code);

    /// <summary>Fails when the claim's connection is gone: the lock went with it, and another process may be at work.</summary>
    public Task CheckAsync(CancellationToken ct) => Sql.ExecuteAsync(_connection, null, "select 1", ct);

    public ValueTask DisposeAsync() => _connection.DisposeAsync();
}
