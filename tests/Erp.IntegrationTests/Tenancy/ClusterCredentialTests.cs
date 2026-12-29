using System.Security.Cryptography;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.ControlPlane.Secrets;
using Npgsql;

namespace Erp.IntegrationTests.Tenancy;

/// <summary>Slice X2 (R-3340; FR-KRN-TEN-02, FR-KRN-TEN-03): the administrator's credential of a database server is the operator's, the console works with a login of its own.</summary>
[Collection(TenancyGroup.Name)]
public sealed class ClusterCredentialTests(TenancyFixture fx)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task X2_FR_KRN_TEN_02_the_operator_s_store_takes_the_administrator_credential_over_and_the_hosts_store_keeps_none()
    {
        var name = "Second server " + fx.Suffix;
        fx.DropConsoleLoginOf(name);
        var reference = ClusterSecretRefs.Administrator(name);
        using var hosts = new EncryptedFileSecretStore(fx.TempFile("x2-hosts.bin"), RandomNumberGenerator.GetBytes(32));
        using var operators = new EncryptedFileSecretStore(fx.TempFile("x2-operator.bin"), RandomNumberGenerator.GetBytes(32), ownerOnly: true);
        var server = new NpgsqlConnectionStringBuilder(fx.AdminConnectionString);
        var credential = new DatabaseCredential(server.Username!, server.Password!);

        // As an installation of an older release has it: the credential stands with the hosts.
        await new ControlPlaneAdmin(fx.Options, hosts, fx.Clock).AddClusterAsync(fx.Admin, name, "pk-9", server.Host!, server.Port, 5, credential, Ct);
        var arrange = new ClusterCredentials(fx.Options, hosts, operators);

        // Beside hosts of the release before: copied, not taken.
        var beside = Assert.Single(await arrange.ArrangeAsync(takeFromHosts: false, name, Ct));
        Assert.True(beside is { Missing: false, Refused: false, Taken: false, StillWithHosts: true });
        Assert.Equal(credential, DatabaseCredential.Parse((await operators.GetAsync(reference, Ct))!));
        Assert.NotNull(await hosts.GetAsync(reference, Ct));
        Assert.True(await new HostSecretStore(hosts).HoldsAdministratorAsync([reference], Ct));

        var done = Assert.Single(await arrange.ArrangeAsync(takeFromHosts: true, name, Ct));
        Assert.True(done is { Missing: false, Refused: false, Taken: true, StillWithHosts: false });
        Assert.Null(await hosts.GetAsync(reference, Ct));
        Assert.False(await new HostSecretStore(hosts).HoldsAdministratorAsync([reference], Ct));
        Assert.Equal(credential, DatabaseCredential.Parse((await operators.GetAsync(reference, Ct))!));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(fx.TempFile("x2-operator.bin")));
        }

        // Once more changes nothing, and a password the server does not take is said, not thrown.
        Assert.True(Assert.Single(await arrange.ArrangeAsync(takeFromHosts: true, name, Ct)) is { Taken: false, Refused: false });
        await operators.PutAsync(reference, new DatabaseCredential("nobody_" + fx.Suffix, "wrong").ToSecret(), Ct);
        Assert.True(Assert.Single(await arrange.ArrangeAsync(takeFromHosts: true, name, Ct)).Refused);
        await operators.RemoveAsync(reference, Ct);
        Assert.True(Assert.Single(await arrange.ArrangeAsync(takeFromHosts: true, name, Ct)).Missing);

        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        await TenancyFixture.ExecAsync(cp, "delete from cp.db_clusters where name = $1", Ct, name);
    }

    [Fact]
    public async Task X2_FR_KRN_TEN_02_a_host_neither_reads_nor_writes_an_administrator_credential()
    {
        var reference = ClusterSecretRefs.Administrator(fx.ClusterName);
        Assert.NotNull(await fx.Secrets.GetAsync(reference, Ct)); // this fixture's operator view
        var host = new HostSecretStore(fx.Secrets);
        Assert.Null(await host.GetAsync(reference, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.PutAsync(reference, "x", Ct));

        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        var cluster = await TenantProvisioner.ReadClusterAsync(cp, null, fx.ClusterName, Ct);
        Assert.Equal(ClusterConsoleLogin.NameOf(fx.ClusterName), (await new ClusterAdministrator(host).CredentialAsync(cluster, Ct)).Username);
    }

    [Fact]
    public async Task X2_FR_KRN_TEN_03_the_console_login_is_no_superuser_and_works_only_with_the_customers_logins()
    {
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        var cluster = await TenantProvisioner.ReadClusterAsync(cp, null, fx.ClusterName, Ct);
        await using var console = await new ClusterAdministrator(new HostSecretStore(fx.Secrets)).OpenAdminAsync(cluster, "postgres", Ct);
        Assert.Equal(0L, await TenancyFixture.CountAsync(console, "select count(*) from pg_roles where rolname = current_user and (rolsuper or rolreplication or rolbypassrls)", Ct));
        // The customers an operator command made (this fixture's) are its to work with; it is no member of the shared group roles.
        Assert.Equal(1L, await TenancyFixture.CountAsync(console, $"select count(*) from pg_roles where rolname = '{TenantLogins.LoginName(fx.CodeA, TenantLogins.Owner)}' and pg_has_role(current_user, oid, 'SET')", Ct));
        Assert.Equal(0L, await TenancyFixture.CountAsync(console, "select count(*) from pg_auth_members m join pg_roles g on g.oid = m.roleid join pg_roles r on r.oid = m.member where r.rolname = current_user and g.rolname = any($1) and (m.inherit_option or m.set_option)",
            Ct, (object)TenantLogins.GroupRoles.ToArray()));

        foreach (var refused in new[]
        {
            $"alter role {fx.WorkerLogin} password 'x'",
            $"alter role {new NpgsqlConnectionStringBuilder(fx.AdminConnectionString).Username} password 'x'",
            $"create role x2_super_{fx.Suffix} superuser",
            $"grant pg_read_server_files to {TenantLogins.LoginName(fx.CodeA, TenantLogins.Owner)}",
            "copy (select 1) to program 'true'",
        })
        {
            var ex = await Assert.ThrowsAsync<PostgresException>(() => TenancyFixture.ExecAsync(console, refused, Ct));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, ex.SqlState);
        }
    }

    [Theory]
    [InlineData("main", "erp_console_main")]
    [InlineData("prod", "erp_console_prod")]
    public void X2_the_console_login_is_named_after_the_server(string cluster, string login) => Assert.Equal(login, ClusterConsoleLogin.NameOf(cluster));

    [Fact]
    public void X2_two_server_names_that_read_alike_have_two_logins()
    {
        Assert.NotEqual(ClusterConsoleLogin.NameOf("pk-1"), ClusterConsoleLogin.NameOf("pk_1"));
        Assert.True(ClusterConsoleLogin.NameOf(new string('a', 200)).Length <= 63);
    }
}
