using Npgsql;

namespace Erp.IntegrationTests.Tenancy;

/// <summary>
/// Who works in a customer's database (slice X2, review point R-3771): always a login of the customer. The check these tests put into the database holds for every login but the server's
/// administrator, so a restore, a move, a copy or a rollback that worked there with the login of the server stops at it.
/// </summary>
internal static class OwnWork
{
    /// <summary>The user name every test customer has: its row passes the check at each load, and the masking of a copy changes it.</summary>
    public static async Task AskedForAsync(NpgsqlConnection owner, CancellationToken ct)
    {
        await TenancyFixture.ExecAsync(owner, """
            create function meta.x2_own_work(v text) returns text language plpgsql immutable as $f$
            begin
              if current_setting('is_superuser') = 'on' or (select r.rolsuper from pg_catalog.pg_roles r where r.rolname = session_user) then
                raise exception 'the login of the server works in a customer''s database';
              end if;
              return v;
            end $f$;
            alter table iam.users add constraint ck_x2_own_work check (meta.x2_own_work(username) is not null);
            create index ix_x2_own_work on iam.users (meta.x2_own_work(username));
            """, ct);
        Assert.True(await TenancyFixture.CountAsync(owner, "select count(*) from iam.users", ct) > 0, "no user whose row asks");
    }

    /// <summary>The check stands in the copy, and it does stop the login of the server: the restore was done by somebody else.</summary>
    public static async Task StandsInAsync(string adminConnectionString, string database, CancellationToken ct)
    {
        await using var server = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(adminConnectionString) { Database = database, Pooling = false }.ConnectionString);
        await server.OpenAsync(ct);
        Assert.Equal(1L, await TenancyFixture.CountAsync(server, "select count(*) from pg_constraint where conname = 'ck_x2_own_work' and convalidated", ct));
        var stopped = await Assert.ThrowsAsync<PostgresException>(() => TenancyFixture.ExecAsync(server, "update iam.users set username = username", ct));
        Assert.Contains("the login of the server", stopped.MessageText, StringComparison.Ordinal);
    }
}
