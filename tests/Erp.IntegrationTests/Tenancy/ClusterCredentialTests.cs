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

        // Nothing is taken out of a store while the server takes neither; the one it takes is kept, whichever store held it (review point R-3778).
        await hosts.PutAsync(reference, new DatabaseCredential("nobody_" + fx.Suffix, "wrong too").ToSecret(), Ct);
        Assert.True(Assert.Single(await arrange.ArrangeAsync(takeFromHosts: true, name, Ct)) is { Refused: true, Taken: false, StillWithHosts: true });
        Assert.NotNull(await hosts.GetAsync(reference, Ct));
        await hosts.PutAsync(reference, credential.ToSecret(), Ct);
        Assert.True(Assert.Single(await arrange.ArrangeAsync(takeFromHosts: true, name, Ct)) is { Refused: false, Taken: true });
        Assert.Equal(credential, DatabaseCredential.Parse((await operators.GetAsync(reference, Ct))!));
        Assert.Null(await hosts.GetAsync(reference, Ct));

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
        await using var console = await new ClusterAdministrator(new HostSecretStore(fx.Secrets)).OpenServerAsync(cluster, Ct);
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

    /// <summary>The folders of one customer or copy are counted and removed through every view of the store, and never those of a server.</summary>
    [Fact]
    public async Task X2_FR_KRN_TEN_10_a_folder_is_counted_and_removed_through_every_view_of_the_store()
    {
        using var hosts = new EncryptedFileSecretStore(fx.TempFile("x2-folder.bin"), RandomNumberGenerator.GetBytes(32));
        using var operators = new EncryptedFileSecretStore(fx.TempFile("x2-folder-operator.bin"), RandomNumberGenerator.GetBytes(32), ownerOnly: true);
        foreach (var view in new Erp.BuildingBlocks.Application.Tenancy.ISecretStore[] { new HostSecretStore(hosts), new OperatorSecretStore(hosts, operators) })
        {
            await view.PutAsync("tenants/acme-uat/a", "1", Ct);
            await view.PutAsync("tenants/acme-uat/b", "2", Ct);
            await view.PutAsync("tenants/acme/a", "3", Ct);
            Assert.Equal(2, await view.CountFolderAsync("tenants/acme-uat/", Ct));
            await view.RemoveFolderAsync("tenants/acme-uat/", Ct);
            Assert.Equal((0, 1), (await view.CountFolderAsync("tenants/acme-uat/", Ct), await view.CountFolderAsync("tenants/acme/", Ct)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => view.RemoveFolderAsync("cluster/", Ct));
        }
    }

    /// <summary>The right of a masking that was cut short goes with the login, whichever program gave it and whichever removes the login.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task X2_FR_KRN_TEN_05_a_login_is_removed_with_the_right_a_masking_left_to_it(bool operatorGives)
    {
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        var cluster = await TenantProvisioner.ReadClusterAsync(cp, null, fx.ClusterName, Ct);
        await using var byOperator = await new ClusterAdministrator(fx.Secrets).OpenServerAsync(cluster, Ct);
        await using var byConsole = await new ClusterAdministrator(new HostSecretStore(fx.Secrets)).OpenServerAsync(cluster, Ct);
        var login = $"x2_masked_{fx.Suffix}_{(operatorGives ? "o" : "c")}";
        await TenancyFixture.ExecAsync(byConsole, $"create role {login} login", Ct);
        var (gives, removes) = operatorGives ? (byOperator, byConsole) : (byConsole, byOperator);
        await ClusterAdministrator.MayHoldTriggersAsync(gives, fx.ClusterName, login, allow: true, Ct);
        Assert.Equal(1L, await TenancyFixture.CountAsync(byOperator, "select count(*) from pg_roles where rolname = $1 and has_parameter_privilege(oid, 'session_replication_role', 'set')", Ct, login));
        await ClusterAdministrator.DropLoginAsync(removes, fx.ClusterName, login, Ct);
        Assert.Equal(0L, await TenancyFixture.CountAsync(byOperator, "select count(*) from pg_roles where rolname = $1", Ct, login));
    }

    [Fact]
    public async Task X2_R3778_a_store_written_by_root_keeps_its_owner_group_and_rights()
    {
        if (OperatingSystem.IsWindows() || !Environment.IsPrivilegedProcess)
        {
            Assert.Skip("only root can give a file away");
            return;
        }

        var path = fx.TempFile("x2-owner.bin");
        using var store = new EncryptedFileSecretStore(path, RandomNumberGenerator.GetBytes(32));
        await store.PutAsync("a", "1", Ct);
        await RunAsync("chown", "nobody:nogroup", path);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        File.Delete(path + ".lock");
        await store.PutAsync("a", "2", Ct);
        Assert.Equal("nobody nogroup 640", await StatAsync(path));
        Assert.StartsWith("nobody nogroup", await StatAsync(path + ".lock"), StringComparison.Ordinal);
        Assert.Equal("2", await store.GetAsync("a", Ct));
    }

    private static Task<string> StatAsync(string path) => RunAsync("stat", "-c", "%U %G %a", path);

    private static async Task<string> RunAsync(string program, params string[] arguments)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(program, arguments) { RedirectStandardOutput = true })!;
        var text = await process.StandardOutput.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct);
        Assert.Equal(0, process.ExitCode);
        return text.Trim();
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
