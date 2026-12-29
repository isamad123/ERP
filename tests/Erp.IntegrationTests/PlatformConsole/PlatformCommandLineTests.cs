using System.Net;
using Erp.Host.Migrator;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Domain.Identity;
using Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;

namespace Erp.IntegrationTests.PlatformConsole;

/// <summary>
/// Slice S1.17a, Build item 5 (R-037, ruling Q5): operator commands that change customers or entitlements need <c>--as</c>
/// and a current authenticator code of a platform user whose role allows the command; every attempt is in the platform audit.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PlatformCommandLineTests(TenancyFixture fx) : IAsyncLifetime
{
    private PlatformHarness h = null!;

    public async ValueTask InitializeAsync() => h = await PlatformHarness.StartAsync(fx, TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync() => await h.DisposeAsync();

    [Fact]
    public async Task FR_KRN_ENT_02_R1255_licence_trust_needs_no_control_plane_setting()
    {
        var saved = Environment.GetEnvironmentVariable("ERP_CONTROL_PLANE");
        Environment.SetEnvironmentVariable("ERP_CONTROL_PLANE", null);
        try
        {
            using var output = new StringWriter();
            using var errors = new StringWriter();
            var exit = await OperatorCommands.RunAsync(["licence", "trust"], output, errors, TestContext.Current.CancellationToken);

            // 3 = no vendor key in a test build (install.sh then refuses); before the fix it was 2, "ERP_CONTROL_PLANE must be set".
            Assert.Equal(3, exit);
            Assert.Contains("vendor licence keys built into this release: 0", output.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ERP_CONTROL_PLANE", saved);
        }
    }

    [Fact]
    public async Task FR_ADM_PLT_10_R037_entitlement_apply_without_as_and_a_valid_code_is_refused_and_with_them_it_is_audited()
    {
        var ct = TestContext.Current.CancellationToken;
        var licensing = await h.PersonAsync(PlatformRoles.Licensing, ct);
        var support = await h.PersonAsync(PlatformRoles.Support, ct);
        await ForgetCodesAsync(ct, licensing.Id, support.Id); // the command line runs on the real clock; the harness clock ran ahead
        var file = fx.TempFile("cli-" + Guid.NewGuid().ToString("N")[..6] + ".json");
        await File.WriteAllTextAsync(file, "{}", ct);
        var code = "zz" + fx.Suffix; // no such customer: the apply itself fails after the identity check, nothing changes
        var before = await CountAsync("select count(*) from cp.platform_audit where action = 'platform.cli'", ct);

        var (noAs, noAsErrors) = await RunAsync(ct, "entitlement", "apply", "--tenant", code, "--file", file);
        Assert.Equal(2, noAs);
        Assert.Contains("--as", noAsErrors, StringComparison.Ordinal);

        var (wrongCode, _) = await RunAsync(ct, "entitlement", "apply", "--tenant", code, "--file", file, "--as", licensing.Email, "--code", "000000");
        Assert.Equal(2, wrongCode);

        var (wrongRole, roleErrors) = await RunAsync(ct, "entitlement", "apply", "--tenant", code, "--file", file, "--as", support.Email, "--code", Now(support.Secret));
        Assert.Equal(2, wrongRole);
        Assert.Contains("support", roleErrors, StringComparison.Ordinal);

        var (allowed, allowedErrors) = await RunAsync(ct, "entitlement", "apply", "--tenant", code, "--file", file, "--as", licensing.Email, "--code", Now(licensing.Secret));
        Assert.Equal(2, allowed); // the identity passed; the made-up customer and empty file are refused by the applier
        Assert.DoesNotContain("--as", allowedErrors, StringComparison.Ordinal);

        Assert.Equal(before + 4, await CountAsync("select count(*) from cp.platform_audit where action = 'platform.cli'", ct));
        var mine = await h.AuditOfAsync(licensing.Id, ct);
        Assert.Contains(mine, a => a is ("platform.cli", "failed", _, _));
        Assert.Contains(mine, a => a is ("platform.cli", "success", _, _));
        Assert.Contains(await h.AuditOfAsync(support.Id, ct), a => a is ("platform.cli", "refused", _, _));
    }

    /// <summary>CR-229 (R-3216): before it, nothing wrote the password the hosts read through <c>Mail:Smtp:PasswordRef</c>, so a relay that needs a login could not be set up.</summary>
    [Fact]
    public async Task FR_KRN_NTF_07_R3216_the_relays_password_goes_into_the_secret_store_where_the_hosts_read_it_and_is_never_printed()
    {
        var ct = TestContext.Current.CancellationToken;
        const string Password = "relay-test-only-Aa1";
        var saved = (Mail: Environment.GetEnvironmentVariable("ERP_MAIL_PASSWORD"), Actor: Environment.GetEnvironmentVariable("ERP_PLATFORM_ACTOR"));
        try
        {
            Environment.SetEnvironmentVariable("ERP_PLATFORM_ACTOR", (await h.PersonAsync(PlatformRoles.PlatformAdmin, ct)).Email);
            Environment.SetEnvironmentVariable("ERP_MAIL_PASSWORD", null);
            var (missing, missingErrors) = await RunAsync(ct, "mail", "relay-password");
            Assert.Equal(2, missing);
            Assert.Contains("ERP_MAIL_PASSWORD", missingErrors, StringComparison.Ordinal);

            Environment.SetEnvironmentVariable("ERP_MAIL_PASSWORD", Password);
            var (exit, errors) = await RunAsync(ct, "mail", "relay-password");
            Assert.True(exit == 0, errors);
            Assert.DoesNotContain(Password, errors, StringComparison.Ordinal);
            using var store = Erp.Kernel.Infrastructure.ControlPlane.Secrets.EncryptedFileSecretStore.FromSettings(fx.SecretsFile, fx.SecretsKeyBase64);
            Assert.Equal(Password, await store.GetAsync(Erp.Kernel.Infrastructure.Notifications.Email.MailSetup.RelayPasswordReference, ct));
        }
        finally
        {
            Environment.SetEnvironmentVariable("ERP_MAIL_PASSWORD", saved.Mail);
            Environment.SetEnvironmentVariable("ERP_PLATFORM_ACTOR", saved.Actor);
        }
    }

    [Fact]
    public async Task S153b_R_541_a_tenant_command_names_the_customer_with_code_and_takes_the_authenticator_code_from_otp()
    {
        var ct = TestContext.Current.CancellationToken;
        var provisioning = await h.PersonAsync(PlatformRoles.Provisioning, ct);
        await ForgetCodesAsync(ct, provisioning.Id); // the command line runs on the real clock; the harness clock ran ahead
        var customer = "zz" + fx.Suffix; // no such customer: the command fails after the identity check, nothing changes

        // Before R-541 the customer's --code was also read as the authenticator code, so no tenant command could ever pass the identity check.
        var (without, withoutErrors) = await RunAsync(ct, "tenant", "suspend", "--code", customer, "--reason", "test", "--as", provisioning.Email);
        Assert.Equal(2, without);
        Assert.Contains("--as", withoutErrors, StringComparison.Ordinal); // no authenticator code given: --code is the customer here

        var (with, withErrors) = await RunAsync(ct, "tenant", "suspend", "--code", customer, "--reason", "test", "--as", provisioning.Email, "--otp", Now(provisioning.Secret));
        Assert.Equal(2, with);
        Assert.DoesNotContain("--as", withErrors, StringComparison.Ordinal); // the identity passed; the made-up customer is refused after it
        Assert.Contains(customer, withErrors, StringComparison.Ordinal);
        Assert.Contains(await h.AuditOfAsync(provisioning.Id, ct), a => a is ("platform.cli", "success", _, _));
        Assert.Contains("tenant provision", Erp.Host.Migrator.OperatorCommands.CustomerByCode);
    }

    [Fact]
    public async Task FR_ADM_PLT_10_R037_suspend_needs_the_provisioning_role_and_a_code_works_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var provisioning = await h.PersonAsync(PlatformRoles.Provisioning, ct);
        var licensing = await h.PersonAsync(PlatformRoles.Licensing, ct);
        var authority = new PlatformCommandAuthority(fx.Options, fx.Secrets, h.Clock);

        var code = h.Code(provisioning.Secret);
        var actor = await authority.AuthorizeAsync(provisioning.Email, code, PlatformPermissions.TenantsLifecycle, "tenant suspend", ct);
        Assert.Equal(provisioning.Id, actor.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => authority.AuthorizeAsync(provisioning.Email, code, PlatformPermissions.TenantsLifecycle, "tenant suspend", ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => authority.AuthorizeAsync(licensing.Email, h.Code(licensing.Secret), PlatformPermissions.TenantsLifecycle, "tenant suspend", ct));

        // Five wrong codes lock the person for the console and the command line alike.
        for (var i = 0; i < 5; i++)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => authority.AuthorizeAsync(provisioning.Email, "123456", PlatformPermissions.TenantsLifecycle, "tenant suspend", ct));
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => authority.AuthorizeAsync(provisioning.Email, h.Code(provisioning.Secret), PlatformPermissions.TenantsLifecycle, "tenant suspend", ct));
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await h.PostConsoleAsync("/api/platform/auth/sign-in", new { email = provisioning.Email, password = provisioning.Password }, ct: ct)).Status);
    }

    [Fact]
    public async Task FR_ADM_PLT_10_the_admin_link_is_issued_only_while_no_platform_admin_can_sign_in()
    {
        // The first set-up: a control plane where no platform admin has activated. The shared test control plane has many, so they are
        // hidden for the length of this test; the recovery of an admin who lost their authenticator needs no such step (next test).
        var ct = TestContext.Current.CancellationToken;
        var admin = await h.PersonAsync(PlatformRoles.PlatformAdmin, ct);
        var authority = new PlatformCommandAuthority(fx.Options, fx.Secrets, h.Clock);
        var (id, email, _) = await h.InviteAsync(PlatformRoles.PlatformAdmin, ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => authority.IssueAdminLinkAsync(email, null, ct)); // an admin can sign in

        await using var cp = await h.OpenControlPlaneAsync(ct);
        var hidden = new List<Guid>();
        await using (var command = new Npgsql.NpgsqlCommand("select id from cp.platform_users where role = 'platform_admin' and status = 'active' and mfa_enrolled", cp))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                hidden.Add(reader.GetGuid(0));
            }
        }

        Assert.Contains(admin.Id, hidden);
        try
        {
            await TenancyFixture.ExecAsync(cp, "update cp.platform_users set mfa_enrolled = false where id = any($1)", ct, hidden.ToArray());
            var link = await authority.IssueAdminLinkAsync(email, null, ct);
            Assert.Equal(id, link.UserId);
            await Assert.ThrowsAsync<InvalidOperationException>(() => authority.IssueAdminLinkAsync("nobody@vendor.test", null, ct));
            var person = await h.ActivateAsync(id, email, link.Token, ct);
            Assert.Equal(System.Net.HttpStatusCode.OK, (await h.GetConsoleAsync("/api/platform/users", person.AccessToken, ct)).Status);
        }
        finally
        {
            await TenancyFixture.ExecAsync(cp, "update cp.platform_users set mfa_enrolled = true where id = any($1)", ct, hidden.ToArray());
        }

        Assert.Contains(await h.AuditOfAsync(id, ct), a => a.Action == "platform.admin_link");
    }

    private static readonly string[] Variables = ["ERP_CONTROL_PLANE", "ERP_SECRETS_FILE", "ERP_SECRETS_KEY", "ERP_OPERATOR_SECRETS_FILE", "ERP_OPERATOR_SECRETS_KEY", "ERP_MIGRATIONS_ROOT"];

    [Fact]
    public async Task FR_ADM_PLT_10_review3_an_admin_who_lost_their_authenticator_is_recovered_from_the_migrator_host()
    {
        var ct = TestContext.Current.CancellationToken;
        var lost = await h.PersonAsync(PlatformRoles.PlatformAdmin, ct); // their phone is gone: nothing changes in the database
        var authority = new PlatformCommandAuthority(fx.Options, fx.Secrets, h.Clock);
        await Assert.ThrowsAsync<InvalidOperationException>(() => authority.IssueAdminLinkAsync(lost.Email, null, ct)); // other admins can sign in
        await Assert.ThrowsAsync<ArgumentException>(() => authority.IssueAdminLinkAsync(lost.Email, " ", ct)); // a reason is required

        var link = await authority.IssueAdminLinkAsync(lost.Email, "phone replaced, authenticator lost", ct);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.GetConsoleAsync("/api/platform/me", lost.AccessToken, ct)).Status); // sessions ended
        var again = await h.ActivateAsync(lost.Id, lost.Email, link.Token, ct);
        Assert.Equal(HttpStatusCode.OK, (await h.GetConsoleAsync("/api/platform/users", again.AccessToken, ct)).Status);

        // The lost authenticator no longer signs in; the audit says it was a recovery and why.
        var first = await h.PostConsoleAsync("/api/platform/auth/sign-in", new { email = lost.Email, password = again.Password }, ct: ct);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.PostConsoleAsync("/api/platform/auth/mfa", new { challengeToken = first.Text("challengeToken"), code = h.Code(lost.Secret) }, ct: ct)).Status);
        await using var cp = await h.OpenControlPlaneAsync(ct);
        Assert.Equal(1, await TenancyFixture.CountAsync(cp, "select count(*) from cp.platform_audit where platform_user_id = $1 and action = 'platform.admin_link' and details->>'recover' = 'true' and details->>'reason' like 'phone replaced%'", ct, lost.Id));
    }

    [Fact]
    public async Task FR_ADM_PLT_10_review5_after_a_lock_ends_the_command_line_starts_a_fresh_count()
    {
        var ct = TestContext.Current.CancellationToken;
        var person = await h.PersonAsync(PlatformRoles.Provisioning, ct);
        var authority = new PlatformCommandAuthority(fx.Options, fx.Secrets, h.Clock);
        for (var i = 0; i < 5; i++)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => authority.AuthorizeAsync(person.Email, "123456", PlatformPermissions.TenantsLifecycle, "tenant suspend", ct));
        }

        h.Clock.Advance(TimeSpan.FromMinutes(16));
        await Assert.ThrowsAsync<InvalidOperationException>(() => authority.AuthorizeAsync(person.Email, "123456", PlatformPermissions.TenantsLifecycle, "tenant suspend", ct));
        var actor = await authority.AuthorizeAsync(person.Email, h.Code(person.Secret), PlatformPermissions.TenantsLifecycle, "tenant suspend", ct); // one mistake does not lock again
        Assert.Equal(person.Id, actor.Id);
    }

    private static string Now(byte[] secret) => Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow));

    private async Task ForgetCodesAsync(CancellationToken ct, params Guid[] users)
    {
        await using var cp = await h.OpenControlPlaneAsync(ct);
        await TenancyFixture.ExecAsync(cp, "update cp.platform_mfa_devices set last_used_at = null where platform_user_id = any($1)", ct, users);
    }

    private async Task<long> CountAsync(string sql, CancellationToken ct)
    {
        await using var cp = await h.OpenControlPlaneAsync(ct);
        return await TenancyFixture.CountAsync(cp, sql, ct);
    }

    /// <summary>Runs the migrator's command line in-process against this fixture's control plane and secret store.</summary>
    private async Task<(int Exit, string Errors)> RunAsync(CancellationToken ct, params string[] args)
    {
        var saved = Variables.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        Environment.SetEnvironmentVariable("ERP_CONTROL_PLANE", fx.Options.ConnectionString);
        Environment.SetEnvironmentVariable("ERP_SECRETS_FILE", fx.SecretsFile);
        Environment.SetEnvironmentVariable("ERP_SECRETS_KEY", fx.SecretsKeyBase64);
        // X2: this fixture keeps both in one file; ClusterCredentialTests has them apart, as an installation does.
        Environment.SetEnvironmentVariable("ERP_OPERATOR_SECRETS_FILE", fx.SecretsFile);
        Environment.SetEnvironmentVariable("ERP_OPERATOR_SECRETS_KEY", fx.SecretsKeyBase64);
        Environment.SetEnvironmentVariable("ERP_MIGRATIONS_ROOT", Infrastructure.MigratedDatabases.Root);
        try
        {
            using var output = new StringWriter();
            using var errors = new StringWriter();
            var exit = await OperatorCommands.RunAsync(args, output, errors, ct);
            return (exit, errors.ToString());
        }
        finally
        {
            foreach (var (k, v) in saved)
            {
                Environment.SetEnvironmentVariable(k, v);
            }
        }
    }
}
