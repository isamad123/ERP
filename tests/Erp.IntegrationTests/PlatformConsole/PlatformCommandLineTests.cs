using System.Net;
using System.Text.Json;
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
        await using var cp = await h.OpenControlPlaneAsync(ct);
        await TenancyFixture.ExecAsync(cp, "update cp.platform_users set created_by = $2 where id = $1", ct, id, admin.Id); // added on the console by a colleague, not made by migrate (G31)
        await Assert.ThrowsAsync<InvalidOperationException>(() => authority.IssueAdminLinkAsync(email, null, ct)); // an admin can sign in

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
    private static readonly string[] SetupVariables =
        [.. Variables, "ERP_PLATFORM_ADMIN_EMAIL", "ERP_PLATFORM_ADMIN_NAME", "ERP_PLATFORM_ADMIN2_EMAIL", "ERP_PLATFORM_ADMIN2_NAME", "ERP_PLATFORM_ACTOR"];

    /// <summary>
    /// G31 (R-3471, line A36): a new installation, as the installer makes it: `migrate` with two people, one link each, on a control plane of its own served with the installation's two logins.
    /// From the first day one asks and the other approves; before, a second administrator had to be approved by a second administrator.
    /// </summary>
    [Fact]
    public async Task FR_ADM_PLT_10_G31_an_installation_starts_with_two_administrators_who_approve_each_others_requests()
    {
        var ct = TestContext.Current.CancellationToken;
        const string First = "first.admin@vendor.test", Second = "second.admin@vendor.test";
        var scratch = await Erp.CodeGen.Dictionary.ScratchDatabase.CreateAsync(fx.AdminConnectionString, "erp_it_cp2_" + Guid.NewGuid().ToString("N")[..8], ct);
        string At(string login) => new Npgsql.NpgsqlConnectionStringBuilder(login) { Database = new Npgsql.NpgsqlConnectionStringBuilder(scratch.ConnectionString).Database }.ConnectionString;
        try
        {
            Task<(int Exit, string Output, string Errors)> Run(string? secondEmail, params string[] args) => SetupAsync(scratch.ConnectionString, First, secondEmail, ct, args);

            // The same person twice is refused before anything is made; one person alone works, with a warning.
            var same = await Run(" First.Admin@Vendor.test ", "migrate", "--control-plane-only", "yes");
            Assert.Equal(2, same.Exit);
            Assert.Contains("two different people", same.Errors, StringComparison.Ordinal);
            var alone = await Run(null, "migrate", "--control-plane-only", "yes");
            Assert.True(alone.Exit == 0, alone.Errors);
            Assert.Contains("nobody can approve", alone.Output, StringComparison.Ordinal);

            // Review L3: the address belongs to somebody with another role, or to somebody switched off. Nobody is made, and the warning says why instead of asking for what is set.
            await using var cp = new Npgsql.NpgsqlConnection(scratch.ConnectionString);
            await cp.OpenAsync(ct);
            await TenancyFixture.ExecAsync(cp, """
                insert into cp.platform_users (id, email, display_name, role, mfa_enrolled, status, created_at, created_by, updated_at, updated_by)
                select gen_random_uuid(), x.email, 'Somebody', x.role, false, x.status, now(), u.id, now(), u.id
                from cp.platform_users u, (values ('provider@vendor.test', 'provisioning', 'active'), ('left@vendor.test', 'platform_admin', 'disabled')) x(email, role, status) where u.email = $1
                """, ct, First);
            foreach (var (taken, why) in new[] { ("Provider@vendor.test", "already has the role provisioning"), ("left@vendor.test", "is switched off") })
            {
                var other = await Run(taken, "migrate", "--control-plane-only", "yes");
                Assert.True(other.Exit == 0, other.Errors);
                Assert.Contains(why, other.Output, StringComparison.Ordinal);
                Assert.Contains("name another person", other.Output, StringComparison.Ordinal);
            }

            var both = await Run(Second, "migrate", "--control-plane-only", "yes");
            Assert.True(both.Exit == 0, both.Errors);
            Assert.Contains("platform administrators: 2", both.Output, StringComparison.Ordinal);

            await using var host = await PlatformHarness.StartAsync(fx, ct, settings: new Dictionary<string, string?>
            {
                ["ConnectionStrings:ControlPlane"] = At(fx.ApiControlPlane), ["ConnectionStrings:ControlPlaneConsole"] = At(fx.ConsoleControlPlane),
            });
            async Task<PlatformPerson> LinkAndActivate(string email)
            {
                var link = await Run(Second, "platform", "admin-link", "--email", email, "--host", TenancyFixture.ConsoleHost);
                Assert.True(link.Exit == 0, link.Errors);
                var token = Uri.UnescapeDataString(System.Text.RegularExpressions.Regex.Match(link.Output, @"token=(\S+)").Groups[1].Value);
                return await host.ActivateAsync(Guid.Empty, email, token, ct);
            }

            var one = await LinkAndActivate(First);

            // Review M2: a new link from the colleague would bar the second from approving anything the first asks for, and nobody else could: the page offers none and the server refuses it.
            async Task<JsonElement> SeenBy(PlatformPerson reader, string email) =>
                (await host.GetConsoleAsync("/api/platform/users", reader.AccessToken, ct)).Json.EnumerateArray().Single(u => u.GetProperty("email").GetString() == email);
            var waiting = await SeenBy(one, Second);
            Assert.True(waiting.GetProperty("linkOnServer").GetBoolean());
            var refusedLink = await host.PostConsoleAsync($"/api/platform/users/{waiting.GetProperty("id").GetGuid()}/activation-link", new { }, one.AccessToken, ct);
            Assert.Equal((HttpStatusCode.BadRequest, "errors.platform.link_on_server"), (refusedLink.Status, refusedLink.Text("title")));
            _ = await Run(Second, "platform", "admin-link", "--email", Second, "--host", TenancyFixture.ConsoleHost); // a lost link: the next one takes its place
            var two = await LinkAndActivate(Second); // the first can sign in already; no "recovery" needed
            Assert.Equal(2, (await Run(Second, "platform", "admin-link", "--email", Second, "--host", TenancyFixture.ConsoleHost)).Exit); // who has activated is recovered, with a reason

            // Each asks for a held person, nobody approves their own request, the other one does.
            foreach (var (asker, approver, role) in new[] { (one, two, PlatformRoles.Licensing), (two, one, PlatformRoles.PlatformAdmin) })
            {
                var asked = await host.PostConsoleAsync("/api/platform/users", new { email = role + "@vendor.test", displayName = "New Person", role }, asker.AccessToken, ct);
                Assert.True(asked.Status is HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.Accepted, asked.Body);
                var request = asked.Json.GetProperty("requestId").GetGuid();
                Assert.Equal("errors.platform.request_own", (await host.PostConsoleAsync($"/api/platform/requests/{request}/approve", new { }, asker.AccessToken, ct)).Text("title"));
                var approved = await host.PostConsoleAsync($"/api/platform/requests/{request}/approve", new { }, approver.AccessToken, ct);
                Assert.True(approved.Status == HttpStatusCode.OK && approved.Text("status") == "applied", approved.Body);
            }

            Assert.False((await SeenBy(one, Second)).GetProperty("linkOnServer").GetBoolean());

            // The way back of the runbook, when it happened all the same (here: written into the audit): the barred one asks for a third administrator, the first approves, and the third approves the first.
            var system = await TenancyFixture.ScalarTextAsync(cp, "select id::text from cp.platform_users where email = $1", ct, First);
            var barred = await TenancyFixture.ScalarTextAsync(cp, "select id::text from cp.platform_users where email = $1", ct, Second);
            await TenancyFixture.ExecAsync(cp, """
                insert into cp.platform_audit (id, platform_user_id, action, outcome, occurred_at, details, created_at, created_by)
                values (gen_random_uuid(), $1::uuid, 'platform.users.activation_link', 'success', now(), jsonb_build_object('change', jsonb_build_object('user', $2::text)), now(), $1::uuid)
                """, ct, system, barred);
            var third = await host.ActivateAsync(Guid.Empty, PlatformRoles.PlatformAdmin + "@vendor.test", host.TokenMailedTo(PlatformRoles.PlatformAdmin + "@vendor.test")!, ct);
            var wanted = await host.PostConsoleAsync("/api/platform/users", new { email = "wanted@vendor.test", displayName = "Wanted", role = PlatformRoles.Licensing }, one.AccessToken, ct);
            var its = wanted.Json.GetProperty("requestId").GetGuid();
            Assert.Equal(HttpStatusCode.Forbidden, (await host.PostConsoleAsync($"/api/platform/requests/{its}/approve", new { }, two.AccessToken, ct)).Status);
            Assert.Equal(HttpStatusCode.OK, (await host.PostConsoleAsync($"/api/platform/requests/{its}/approve", new { }, third.AccessToken, ct)).Status);

            // The settings still name the second person after they were disabled and another came: `migrate` does not bring them back.
            await TenancyFixture.ExecAsync(cp, "update cp.platform_users set status = 'disabled', is_deleted = true where email = $1", ct, Second);
            Assert.Equal(0, (await Run(Second, "migrate", "--control-plane-only", "yes")).Exit);
            Assert.Equal(0, await TenancyFixture.CountAsync(cp, "select count(*) from cp.platform_users where email = $1 and not is_deleted", ct, Second));
            Assert.Equal(1, await TenancyFixture.CountAsync(cp, "select count(*) from cp.platform_audit where action = 'platform.setup.second_admin'", ct));
        }
        finally
        {
            await scratch.DropAsync(CancellationToken.None);
        }
    }

    /// <summary>Runs a set-up command of the migrator as the installer does, against a control plane of the test's own.</summary>
    private async Task<(int Exit, string Output, string Errors)> SetupAsync(string controlPlane, string first, string? second, CancellationToken ct, params string[] args)
    {
        var saved = SetupVariables.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var (name, value) in new (string, string?)[]
            {
                ("ERP_CONTROL_PLANE", controlPlane), ("ERP_SECRETS_FILE", fx.SecretsFile), ("ERP_SECRETS_KEY", fx.SecretsKeyBase64), ("ERP_OPERATOR_SECRETS_FILE", fx.SecretsFile), ("ERP_OPERATOR_SECRETS_KEY", fx.SecretsKeyBase64), ("ERP_MIGRATIONS_ROOT", Infrastructure.MigratedDatabases.Root),
                ("ERP_PLATFORM_ADMIN_EMAIL", first), ("ERP_PLATFORM_ADMIN_NAME", "First Admin"), ("ERP_PLATFORM_ADMIN2_EMAIL", second), ("ERP_PLATFORM_ADMIN2_NAME", second is null ? null : "Second Admin"),
                ("ERP_PLATFORM_ACTOR", null),
            })
            {
                Environment.SetEnvironmentVariable(name, value);
            }

            using var output = new StringWriter();
            using var errors = new StringWriter();
            var exit = await OperatorCommands.RunAsync(args, output, errors, ct);
            return (exit, output.ToString(), errors.ToString());
        }
        finally
        {
            foreach (var (k, v) in saved)
            {
                Environment.SetEnvironmentVariable(k, v);
            }
        }
    }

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
