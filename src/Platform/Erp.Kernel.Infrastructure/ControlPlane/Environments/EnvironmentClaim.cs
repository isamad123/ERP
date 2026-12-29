using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Environments;

/// <summary>
/// Holds one copy (a customer's UAT or its sandbox) for one process while it is made or retired (G31, line A37): a session advisory lock of the control plane on a
/// connection of its own, so a host that stops lets go of it. Who gets the claim of a copy whose row still says <c>creating</c> knows that nobody is making it any more.
/// </summary>
internal sealed class EnvironmentClaim : IAsyncDisposable
{
    private readonly NpgsqlConnection _connection;

    private EnvironmentClaim(NpgsqlConnection connection) => _connection = connection;

    /// <summary>The claim, or null while another process holds it.</summary>
    public static async Task<EnvironmentClaim?> TryAsync(ControlPlaneOptions options, string runtimeCode, CancellationToken cancellationToken)
    {
        var builder = new NpgsqlConnectionStringBuilder(options.ConnectionString) { Pooling = false, KeepAlive = 30, ApplicationName = "erp-environment" };
        var connection = new NpgsqlConnection(builder.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            if (await Sql.ScalarAsync<bool>(connection, null, "select pg_try_advisory_lock(hashtextextended('cp.environment:' || $1::text, 0))", cancellationToken, runtimeCode).ConfigureAwait(false))
            {
                return new EnvironmentClaim(connection);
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

    /// <summary>Fails when the claim's connection is gone: the lock went with it, and another process may be working on the copy.</summary>
    public Task CheckAsync(CancellationToken cancellationToken) => Sql.ExecuteAsync(_connection, null, "select 1", cancellationToken);

    /// <summary>Closing the connection (never pooled) lets go of the lock.</summary>
    public ValueTask DisposeAsync() => _connection.DisposeAsync();
}
