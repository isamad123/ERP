#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Erp.BuildingBlocks.Domain.Time;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Documents;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Workflow;
using Erp.Kernel.Domain.Identity;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Documents.Templates;
using Erp.Kernel.Infrastructure.Identity;
using Erp.Kernel.Infrastructure.Workflow;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Erp.IntegrationTests.Web;

/// <summary>
/// Browser end-to-end tests of slices S1.12a (ruling Q19; FR-KRN-IAM-01, FR-KRN-IAM-02, FR-KRN-IAM-04, FR-ADM-USR-02,
/// FR-ADM-USR-24, FR-KRN-LOC-01) and S1.12b (shell: FR-KRN-ENT-03, FR-KRN-ENT-04, FR-KRN-TEN-09, FR-ADM-ORG-06, FR-HRM-NTF-07,
/// FR-HRM-NTF-09, NFR-11, NFR-12): the real API host on Kestrel over HTTPS (the refresh cookie is Secure) serving the built
/// application, a freshly provisioned customer on real PostgreSQL, and Playwright with the preinstalled Chromium. Time is a
/// test clock: the browser tests move it together with the browser's clock through the control server, so 30 minutes of
/// activity take seconds. The control server is test machinery only (clock, e-mailed links and codes, settings); the
/// application talks only to the API host. Needs the test build of the web application:
/// <c>pnpm -C web install --frozen-lockfile &amp;&amp; pnpm -C web build:e2e</c>.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Suite", "WebE2E")]
public sealed class WebEndToEndTests(TenancyFixture fx)
{
    /// <summary>The file store of the API host and of the worker passes.</summary>
    private readonly string _files = Path.Combine(Path.GetTempPath(), "erp-e2e-files-" + Guid.NewGuid().ToString("N"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int _seedBase = 700_000;

    /// <summary>
    /// The first value number of a seeding call of the control server (R-597). The seeds make rows with the row factory, whose codes come from the value number (a currency is
    /// three letters: 17,576 of them); a random start could give two seedings of one customer the same code (duplicate key, flaky). Every call gets the next thousand, so no two collide in a run.
    /// </summary>
    private static int NextSeedBase() => Interlocked.Add(ref _seedBase, 1_000);

    [Fact]
    public async Task S112a_S112b_FR_KRN_IAM_01_02_04_FR_KRN_ENT_03_04_FR_HRM_NTF_09_sign_in_and_shell_work_end_to_end_in_a_real_browser()
    {
        var repo = RepositoryRoot();
        var webRoot = Path.Combine(repo, "web", "apps", "web", "dist-e2e");
        Assert.True(File.Exists(Path.Combine(webRoot, "index.html")),
            $"The web test build is missing ({webRoot}). Run: pnpm -C web install --frozen-lockfile && pnpm -C web build:e2e");

        var code = "e" + fx.Suffix;
        await fx.ProvisionAsync(code, Ct);

        // The browser reaches the customer as <code>.localhost: a loopback name every browser treats as a secure context,
        // and one that sandboxed build machines let through (they may filter TLS by server name).
        var host = code + ".localhost";
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            await TenancyFixture.ExecAsync(cp, """
                insert into cp.tenant_domains (id, tenant_id, host, is_primary, created_at, created_by, updated_at, updated_by)
                select $1, t.id, $2, false, now(), $3, now(), $3 from cp.tenants t where t.code = $4
                """, Ct, Guid.CreateVersion7(), host, BaselineSeed.SystemUserId, code);
        }

        // S1.12d: the test workflow module (document types, outcome handlers and its start endpoint), as a module would
        // register them, so the inbox has real requests to decide; its routes are seeded like provisioning seeds a module's.
        await using (var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct))
        {
            await WorkflowSetup.EnsureAsync(owner, null, WorkflowRig.Types, DateTimeOffset.UtcNow, Ct);
        }

        var clock = new TestClock();
        var files = _files;
        using var certificate = SelfSigned(host);
        var api = await fx.StartAppAsync(WorkflowRig.MapModule, Ct,
            services =>
            {
                WorkflowRig.RegisterTestModule(services);
                // S1.15a: the login logo is a stored file; the browser tests use a folder store and a scanner that finds nothing.
                DocumentTestServices.Register(services, files);
                services.RemoveAll<IClock>();
                services.AddSingleton<IClock>(clock);
                // Access tokens are checked against the same test clock (the real time is also accepted, for the
                // administrator token the control server makes).
                services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o => o.TokenValidationParameters.LifetimeValidator =
                    (notBefore, expires, _, _) => Valid(notBefore, expires, clock.UtcNow) || Valid(notBefore, expires, DateTimeOffset.UtcNow));
            },
            realAccess: true, // S1.13b (ruling Q10, R-072, R-082): the browser tests run on the real access engine
            // S1.17a: the vendor console answers on a host name of its own (a loopback name like the customer's), never on the customer's.
            settings: new Dictionary<string, string?> { ["Web:Root"] = webRoot, ["Platform:HostNames"] = $"{TenancyFixture.ConsoleHost},{ConsoleHostOf(code)}" },
            realServer: web => web.UseKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.UseHttps(certificate))));
        var control = await StartControlAsync(code, host, api, clock, files);
        try
        {
            var apiPort = new Uri(api.Urls.Single()).Port;
            var exit = await RunPlaywrightAsync(Path.Combine(repo, "web", "apps", "web"), new Dictionary<string, string>
            {
                ["E2E_BASE_URL"] = $"https://{host}:{apiPort}",
                ["E2E_HOST"] = host,
                ["E2E_CONTROL_URL"] = control.Urls.Single(),
                ["E2E_CONSOLE_URL"] = $"https://{ConsoleHostOf(code)}:{apiPort}",
            });
            Assert.True(exit == 0, "Playwright end-to-end tests failed; see the output above and web/apps/web/test-results.");
        }
        finally
        {
            await control.DisposeAsync();
            await api.DisposeAsync();
        }
    }

    /// <summary>The platform console's host name of a browser run (slice S1.17a): a loopback name, like the customer's.</summary>
    private static string ConsoleHostOf(string code) => "console-" + code + ".localhost";

    private static bool Valid(DateTime? notBefore, DateTime? expires, DateTimeOffset now) =>
        (notBefore is null || notBefore.Value <= now.UtcDateTime) && expires is { } e && e > now.UtcDateTime;

    /// <summary>The control server of the browser tests (loopback only, test process only).</summary>
    private async Task<WebApplication> StartControlAsync(string code, string host, WebApplication api, TestClock clock, string files)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel(o => o.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var apiUrl = new Uri(api.Urls.Single());

        // S1.13b (ruling Q10): the control server acts as a real tenant administrator (a person with the baseline role), not as the
        // system user, because the browser tests run on the real access engine.
        var controlAdmin = Guid.CreateVersion7(clock.UtcNow);
        await using (var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct))
        {
            await IdentityHarness.ExecAsync(owner, """
                insert into iam.users (id, username, email, display_name, language, time_zone, is_system, status, created_at, created_by, updated_at, updated_by)
                values ($1, 'control.admin', 'control.admin@example.test', 'Control administrator', 'en', 'Asia/Karachi', false, 'active', $2, $3, $2, $3)
                """, Ct, controlAdmin, clock.UtcNow, BaselineSeed.SystemUserId);
            await IdentityHarness.ExecAsync(owner, """
                insert into iam.user_roles (id, user_id, role_id, company_id, reason, valid_from, created_at, created_by, updated_at, updated_by)
                select $1, $2, r.id, null, 'browser test control server', $3, now(), $4, now(), $4 from iam.roles r where r.code = 'tenant_admin' and not r.is_deleted
                """, Ct, Guid.CreateVersion7(), controlAdmin, DateOnly.FromDateTime(clock.UtcNow.UtcDateTime).AddDays(-1), BaselineSeed.SystemUserId);
        }

        app.MapGet("/clock", () => Results.Ok(new { now = clock.UtcNow.ToUnixTimeMilliseconds() }));

        // S1.17b: the customer these scenarios run on, as the platform console's customer list shows it.
        app.MapGet("/customer", () => Results.Ok(new { code, name = "Customer " + code.ToUpperInvariant() }));
        // G21 (R-3831): the words of a page as the browser prints it, sheet by sheet.
        app.MapPost("/pdf/text", (PdfBody body) =>
        {
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(Convert.FromBase64String(body.Pdf));
            return Results.Ok(new { pages = pdf.GetPages().Select(p => string.Join(' ', p.GetWords().Select(w => w.Text))).ToList() });
        });

        app.MapPost("/clock/advance", (Advance body) =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(body.Milliseconds));
            return Results.Ok(new { now = clock.UtcNow.ToUnixTimeMilliseconds() });
        });

        // A new invited person, with the invitation e-mailed by the real endpoint (as a tenant administrator would). S1.12b:
        // the person holds the baseline business user role for all companies (the shell reads their own permissions); the
        // language and display name can be chosen.
        app.MapPost("/users", async (HttpRequest request) =>
        {
            var body = request.ContentLength > 0 ? await request.ReadFromJsonAsync<UserBody>(Ct) : null;
            var username = "e2e" + Guid.NewGuid().ToString("N")[..8];
            var id = Guid.CreateVersion7(clock.UtcNow);
            await using (var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct))
            {
                await IdentityHarness.ExecAsync(owner, """
                    insert into iam.users (id, username, email, display_name, language, time_zone, is_system, status, created_at, created_by, updated_at, updated_by)
                    values ($1, $2, $2 || '@example.test', $5, $6, 'Asia/Karachi', false, 'invited', $3, $4, $3, $4)
                    """, Ct, id, username, clock.UtcNow, BaselineSeed.SystemUserId, body?.DisplayName ?? username, body?.Language ?? "en");
                await IdentityHarness.ExecAsync(owner, """
                    insert into iam.user_roles (id, user_id, role_id, company_id, reason, valid_from, created_at, created_by, updated_at, updated_by)
                    select $1, $2, r.id, null, 'browser test', $3, now(), $4, now(), $4 from iam.roles r where r.code = 'business_user' and not r.is_deleted
                    """, Ct, Guid.CreateVersion7(), id, DateOnly.FromDateTime(clock.UtcNow.UtcDateTime).AddDays(-1), BaselineSeed.SystemUserId);
            }

            using var client = ApiClient(apiUrl, host, fx.Token(code, user: controlAdmin));
            using var invited = await client.PostAsJsonAsync($"/api/iam/users/{id}/invitation", new { }, Ct);
            return invited.IsSuccessStatusCode ? Results.Ok(new { userId = id, username, email = username + "@example.test" }) : Results.Problem($"invitation {(int)invited.StatusCode}");
        });

        // The link or code of the person's latest identity e-mail of the event, decrypted as the sender job does.
        app.MapGet("/mail/{eventCode}", async (string eventCode, string username) =>
        {
            await using var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
            await using var command = new NpgsqlCommand("""
                select m.secret from ntf.outbound_messages m join iam.users u on u.id = m.user_id
                where lower(u.username) = lower($1) and m.event_code = $2 order by m.created_at desc, m.xmin::text::bigint desc limit 1
                """, owner);
            command.Parameters.Add(new NpgsqlParameter { Value = username });
            command.Parameters.Add(new NpgsqlParameter { Value = eventCode });
            if (await command.ExecuteScalarAsync(Ct) is not byte[] secret)
            {
                return Results.NotFound();
            }

            var key = await fx.Secrets.GetAsync(TenantFieldKeys.Reference(code), Ct) ?? throw new InvalidOperationException("no field key");
            var plain = new AesGcmFieldEncryptor(Convert.FromBase64String(key), TenantFieldKeys.KeyVersion).Decrypt(secret, Kernel.Infrastructure.Notifications.Email.EmailOutbox.SecretPurpose);
            return Results.Text(plain, "application/json");
        });

        // The authenticator code of a secret at the server's (test) time.
        app.MapGet("/totp", (string secret, int? offsetSeconds) =>
            Results.Ok(new { code = Totp.Code(Base32.Decode(secret), Totp.StepAt(clock.UtcNow + TimeSpan.FromSeconds(offsetSeconds ?? 0))) }));

        // S1.17a: a platform user of the role with a one-time activation link, as an administrator's "add" leaves it (the console's own scenarios).
        app.MapPost("/platform/invite", async (PlatformInviteBody body) =>
        {
            var email = "staff-" + Guid.NewGuid().ToString("N")[..8] + "@vendor.test";
            var id = Guid.CreateVersion7(clock.UtcNow);
            var token = OpaqueTokens.New();
            await using var cp = await fx.OpenControlPlaneAsync(Ct);
            await TenancyFixture.ExecAsync(cp, """
                insert into cp.platform_users (id, email, display_name, role, mfa_enrolled, status, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, false, 'active', $5, $1, $5, $1)
                """, Ct, id, email, body.DisplayName ?? "Staff " + body.Role, body.Role, clock.UtcNow);
            await TenancyFixture.ExecAsync(cp, """
                insert into cp.platform_tokens (id, platform_user_id, purpose, token_hash, expires_at, used_at, created_at, created_by, updated_at, updated_by)
                values ($1, $2, 'activation', $3, $4, null, $5, $2, $5, $2)
                """, Ct, Guid.CreateVersion7(clock.UtcNow), id, OpaqueTokens.Hash(token), clock.UtcNow.AddHours(72), clock.UtcNow);
            return Results.Ok(new { email, link = "/activate?token=" + Uri.EscapeDataString(token) });
        });

        // A customer-level setting (as the settings centre will set it, S1.15).
        app.MapPost("/settings", async (SettingBody body) =>
        {
            await using var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
            await IdentityHarness.ExecAsync(owner, """
                insert into cfg.setting_values (id, setting_key, layer, scope_id, value, created_at, created_by, updated_at, updated_by)
                values ($1, $2, 'tenant', null, $3::jsonb, $4, $5, $4, $5)
                on conflict (setting_key, layer, scope_id) do update set value = excluded.value, updated_at = excluded.updated_at, row_version = cfg.setting_values.row_version + 1
                """, Ct, Guid.CreateVersion7(), body.Key, body.Json, clock.UtcNow, BaselineSeed.SystemUserId);
            return Results.NoContent();
        });

        // S1.12b: a customer role with exactly these permissions (scope "all"), given to the person for all companies or for
        // the companies named by code (as the admin console will, S1.13).
        app.MapPost("/roles", async (RoleBody body) =>
        {
            await using var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
            var role = Guid.CreateVersion7();
            await IdentityHarness.ExecAsync(owner, """
                insert into iam.roles (id, code, name_i18n, source, created_at, created_by, updated_at, updated_by)
                values ($1, $2, '{"en":"Browser test role"}', 'tenant', now(), $3, now(), $3)
                """, Ct, role, "e2e" + Guid.NewGuid().ToString("N")[..10], BaselineSeed.SystemUserId);
            await IdentityHarness.ExecAsync(owner, "insert into iam.role_permissions (role_id, permission_id) select $1, id from iam.permissions where code = any($2)", Ct, role, body.Permissions);
            await IdentityHarness.ExecAsync(owner, "insert into iam.role_data_scopes (role_id, resource_type, data_scope_id) select $1, '*', id from iam.data_scopes where code = 'all'", Ct, role);
            await IdentityHarness.ExecAsync(owner, """
                insert into iam.user_roles (id, user_id, role_id, company_id, reason, valid_from, created_at, created_by, updated_at, updated_by)
                select gen_random_uuid(), u.id, $2, c.id, 'browser test', $3, now(), $4, now(), $4
                from iam.users u left join org.companies c on $5::text[] is not null and c.code = any($5)
                where lower(u.username) = lower($1) and ($5::text[] is null or c.id is not null)
                """, Ct, body.Username, role, DateOnly.FromDateTime(clock.UtcNow.UtcDateTime).AddDays(-1), BaselineSeed.SystemUserId, (object?)body.Companies ?? DBNull.Value);
            if (body.BaselineRole is not null)
            {
                // a shipped role by code, so a route that names the role reaches the person (the role's own permissions come with it)
                await IdentityHarness.ExecAsync(owner, """
                    insert into iam.user_roles (id, user_id, role_id, company_id, reason, valid_from, created_at, created_by, updated_at, updated_by)
                    select gen_random_uuid(), u.id, r.id, c.id, 'browser test', $3, now(), $4, now(), $4
                    from iam.users u cross join iam.roles r left join org.companies c on $5::text[] is not null and c.code = any($5)
                    where lower(u.username) = lower($1) and r.code = $2 and ($5::text[] is null or c.id is not null)
                    """, Ct, body.Username, body.BaselineRole, DateOnly.FromDateTime(clock.UtcNow.UtcDateTime).AddDays(-1), BaselineSeed.SystemUserId, (object?)body.Companies ?? DBNull.Value);
            }

            if (body.RemoveBaseline)
            {
                await IdentityHarness.ExecAsync(owner, """
                    delete from iam.user_roles ur using iam.users u, iam.roles r
                    where ur.user_id = u.id and lower(u.username) = lower($1) and ur.role_id = r.id and r.code = 'business_user'
                    """, Ct, body.Username);
            }

            return Results.NoContent();
        });

        // S1.15b: a field rule on every role of the person (a custom field is `custom.<key>`), written as the field matrix of S1.13b writes it.
        app.MapPost("/field-policy", async (FieldPolicyBody body) =>
        {
            await using var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
            await IdentityHarness.ExecAsync(owner, """
                delete from iam.field_policies fp using iam.user_roles ur, iam.users u
                where ur.user_id = u.id and lower(u.username) = lower($1) and fp.role_id = ur.role_id and fp.resource_type = $2 and fp.field_key = $3
                """, Ct, body.Username, body.Resource, body.Field);
            await IdentityHarness.ExecAsync(owner, """
                insert into iam.field_policies (id, role_id, resource_type, field_key, access, created_at, created_by, updated_at, updated_by)
                select gen_random_uuid(), ur.role_id, $2, $3, $4, now(), $5, now(), $5
                from iam.user_roles ur join iam.users u on u.id = ur.user_id join iam.roles r on r.id = ur.role_id
                where lower(u.username) = lower($1) and r.source = 'tenant'
                """, Ct, body.Username, body.Resource, body.Field, body.Access, BaselineSeed.SystemUserId);
            return Results.NoContent();
        });

        // S1.12b: another company of the customer (as the organization screens will add one, S1.14); the database adds its branch.
        app.MapPost("/companies", async (CompanyBody body) =>
        {
            await using var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
            var id = Guid.CreateVersion7();
            await IdentityHarness.ExecAsync(owner, """
                insert into org.companies (id, code, name_i18n, legal_name, country_code, base_currency_code, default_language, cost_center_model, status, created_at, created_by, updated_at, updated_by)
                values ($1, $2, jsonb_build_object('en', $3::text, 'ur', $4::text), $3, 'PK', 'PKR', 'en', 'none', 'active', now(), $5, now(), $5)
                """, Ct, id, body.Code, body.En, body.Ur, BaselineSeed.SystemUserId);
            return Results.Ok(new { id });
        });

        // S1.14a: reference rows the country pack installs later (S1.23): the US dollar and a bank, for the organization screens.
        app.MapPost("/reference", async () =>
        {
            await using var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
            await IdentityHarness.ExecAsync(owner, "insert into ref.currencies (code, name_i18n, symbol, decimals, is_active) values ('USD', '{\"en\":\"US dollar\"}', '$', 2, true) on conflict do nothing", Ct);
            await IdentityHarness.ExecAsync(owner, """
                insert into ref.banks (id, code, name_i18n, country_code, created_at, created_by, updated_at, updated_by)
                values ($1, 'TESTBANK', '{"en":"Test Bank"}', 'PK', now(), $2, now(), $2) on conflict do nothing
                """, Ct, Guid.CreateVersion7(), BaselineSeed.SystemUserId);
            return Results.NoContent();
        });

        // S1.12b: the licence in force: days after its end on the test clock's day (null: no end), licensed features, the
        // company limit (as the licence loop and `entitlement apply` change them, S1.09b).
        app.MapPost("/licence", async (LicenceBody body) =>
        {
            await using var cp = await fx.OpenControlPlaneAsync(Ct);
            var before = await TenancyFixture.ScalarTextAsync(cp, "select e.claims::text from cp.entitlements e join cp.tenants t on t.id = e.tenant_id where t.code = $1 and e.status not in ('superseded', 'scheduled')", Ct, code);
            if (body.SetEnd)
            {
                var today = Erp.Kernel.Domain.Entitlements.LicenceStates.Today(clock.UtcNow, Erp.Kernel.Domain.Entitlements.LicenceStates.Zone("Asia/Karachi"));
                await TenancyFixture.ExecAsync(cp, """
                    update cp.entitlements e set expires_at = $2, effective_from = least(e.effective_from, coalesce($2, e.effective_from))
                    from cp.tenants t where t.id = e.tenant_id and t.code = $1 and e.status not in ('superseded', 'scheduled')
                    """, Ct, code, body.DaysAfterEnd is { } d ? today.AddDays(-d) : DBNull.Value);
                await fx.ResignAsync(code, Ct); // S1.74a-r1: the stored file is verified again by the worker
            }

            if (body.Features is { } features)
            {
                await fx.SetClaimAsync(code, "features", new System.Text.Json.Nodes.JsonArray([.. features.Select(f => (System.Text.Json.Nodes.JsonNode?)f)]), Ct);
            }

            if (body.Addons is { } addons)
            {
                await fx.SetClaimAsync(code, "addons", new System.Text.Json.Nodes.JsonArray([.. addons.Select(a => (System.Text.Json.Nodes.JsonNode?)a)]), Ct); // S1.99: the phone app's add-on
            }

            if (body.CompaniesLimit is { } limit)
            {
                await fx.SetClaimAsync(code, "limits,companies", limit, Ct);
            }

            if (body.UsersLimit is { } users)
            {
                await fx.SetClaimAsync(code, "limits,users.named", users, Ct); // S1.13a: the named-user limit
            }

            return Results.Ok(new { claims = before });
        });

        // S1.12b: puts back the claims a test changed (the answer of /licence).
        app.MapPost("/licence/claims", async (ClaimsBody body) =>
        {
            await fx.RestoreClaimsAsync(code, body.Claims, Ct);
            return Results.NoContent();
        });

        // S1.12b: in-app notifications of a person, as the notification consumer writes them (S1.11b1).
        app.MapPost("/notifications", async (NotificationsBody body) =>
        {
            await using var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
            var at = clock.UtcNow;
            foreach (var item in body.Items)
            {
                at = at.AddSeconds(1);
                await IdentityHarness.ExecAsync(owner, """
                    insert into ntf.in_app_items (id, user_id, event_code, title, body, link, event_group, dedup_key, created_at, created_by, updated_at, updated_by)
                    select $1, u.id, $3, $4, $5, $6, $7, $1::text, $8, $9, $8, $9 from iam.users u where lower(u.username) = lower($2)
                    """, Ct, Guid.CreateVersion7(at), body.Username, item.EventCode, item.Title, item.Body, (object?)item.Link ?? DBNull.Value, item.Group, at, BaselineSeed.SystemUserId);
            }

            return Results.NoContent();
        });

        // S1.12c: branches of a company (default: the customer's first company), as the branch screen would add them one by
        // one, for the list's paging and its first-page timing (Acceptance: 100 rows within 1 second).
        app.MapPost("/branches", async (BranchesBody body) =>
        {
            await using var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
            await IdentityHarness.ExecAsync(owner, """
                insert into org.branches (id, company_id, code, name_i18n, is_active, created_at, created_by, updated_at, updated_by)
                select gen_random_uuid(), c.id, $2 || '-' || lpad(n::text, 3, '0'), jsonb_build_object('en', 'Branch ' || $2 || ' ' || n, 'ur', 'برانچ ' || $2 || ' ' || n),
                       n % 7 <> 0, now(), $4, now(), $4
                from (select id from org.companies where ($1::text is null and lower(code) = lower($5)) or lower(code) = lower($1) limit 1) c, generate_series(1, $3) n
                """, Ct, (object?)body.Company ?? DBNull.Value, body.Prefix, body.Count, BaselineSeed.SystemUserId, code);
            return Results.NoContent();
        });

        // S1.14b: a reporting hierarchy with a five-level structure in the customer's first company, linked from 1 January 2026:
        // <prefix>-ROOT, under it <prefix>-DIVA and <prefix>-DIVB, <prefix>-DEPT under DIVA, <prefix>-TEAM under DEPT, and
        // <prefix>-LOOSE that is in no place. Answers the hierarchy id.
        app.MapPost("/org-structure", async (OrgStructureBody body) =>
        {
            await using var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
            var system = BaselineSeed.SystemUserId;
            var hierarchy = Guid.CreateVersion7();
            var type = Guid.CreateVersion7();
            await using var find = new NpgsqlCommand("select id from org.companies where lower(code) = lower($1)", owner) { Parameters = { new NpgsqlParameter { Value = code } } };
            var company = (Guid)(await find.ExecuteScalarAsync(Ct))!;
            await IdentityHarness.ExecAsync(owner, "insert into org.org_hierarchies (id, code, name_i18n, kind, created_at, created_by, updated_at, updated_by) values ($1, $2, $3::jsonb, 'reporting', now(), $4, now(), $4)", Ct,
                hierarchy, body.Prefix + "-reporting", "{\"en\":\"Reporting " + body.Prefix + "\",\"ur\":\"رپورٹنگ " + body.Prefix + "\"}", system);
            await IdentityHarness.ExecAsync(owner, "insert into org.org_unit_types (id, code, name_i18n, created_at, created_by, updated_at, updated_by) values ($1, $2, $3::jsonb, now(), $4, now(), $4)", Ct,
                type, body.Prefix + "-TYPE", "{\"en\":\"Department\",\"ur\":\"شعبہ\"}", system);
            var ids = new Dictionary<string, Guid>();
            foreach (var (name, parent) in new (string, string?)[] { ("ROOT", null), ("DIVA", "ROOT"), ("DIVB", "ROOT"), ("DEPT", "DIVA"), ("TEAM", "DEPT"), ("LOOSE", "-") })
            {
                var id = Guid.CreateVersion7();
                ids[name] = id;
                await IdentityHarness.ExecAsync(owner, "insert into org.org_units (id, company_id, code, name_i18n, unit_type_id, created_at, created_by, updated_at, updated_by) values ($1, $2, $3, $4::jsonb, $5, now(), $6, now(), $6)", Ct,
                    id, company, body.Prefix + "-" + name, "{\"en\":\"Unit " + name + "\",\"ur\":\"یونٹ " + name + "\"}", type, system);
                if (parent != "-")
                {
                    await IdentityHarness.ExecAsync(owner, "insert into org.org_unit_links (id, hierarchy_id, unit_id, parent_unit_id, valid_from, created_at, created_by, updated_at, updated_by) values ($1, $2, $3, $4, '2026-01-01', now(), $5, now(), $5)", Ct,
                        Guid.CreateVersion7(), hierarchy, id, parent is null ? null : ids[parent], system);
                }
            }

            // Gap part G2: departments past the first page of 200, to choose from on a form.
            for (var n = 1; n <= body.Extra; n++)
            {
                await IdentityHarness.ExecAsync(owner, "insert into org.org_units (id, company_id, code, name_i18n, unit_type_id, created_at, created_by, updated_at, updated_by) values ($1, $2, $3, $4::jsonb, $5, now(), $6, now(), $6)", Ct,
                    Guid.CreateVersion7(), company, body.Prefix + "-X" + n.ToString("000", System.Globalization.CultureInfo.InvariantCulture), "{\"en\":\"Unit " + body.Prefix + " " + n + "\"}", type, system);
            }

            return Results.Ok(new { hierarchy });
        });

        // S1.12c: a label override of the customer (cfg.labels, layer tenant), as the settings centre will write it (S1.15);
        // a null text removes it.
        app.MapPost("/labels", async (LabelBody body) =>
        {
            await using var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
            await IdentityHarness.ExecAsync(owner, "delete from cfg.labels where key = $1 and language = $2 and layer = 'tenant'", Ct, body.Key, body.Language);
            if (body.Text is { } text)
            {
                await IdentityHarness.ExecAsync(owner, """
                    insert into cfg.labels (id, key, language, layer, scope_id, text, created_at, created_by, updated_at, updated_by)
                    values (gen_random_uuid(), $1, $2, 'tenant', null, $3, now(), $4, now(), $4)
                    """, Ct, body.Key, body.Language, text, BaselineSeed.SystemUserId);
            }

            return Results.NoContent();
        });

        // S1.12d: a route for a test document type: one step decided by the named person, bulk approval allowed or not (as
        // the route editor will put one in force, S1.15), activated with the administrator token.
        app.MapPost("/workflow/route", async (RouteBody body) =>
        {
            var approver = await UserIdAsync(code, body.Approver);
            using var client = ApiClient(apiUrl, host, fx.Token(code, user: controlAdmin));
            await using var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
            var definition = await TenancyFixture.ScalarTextAsync(owner, "select id::text from wf.workflow_definitions where document_type = $1", Ct, body.DocumentType);
            var route = System.Text.Json.JsonSerializer.Serialize(new
            {
                route = new { steps = new[] { new { key = "manager", name = new { en = "Manager approval", ur = "مینیجر کی منظوری" }, approver = new { kind = "user", user_id = approver }, bulk_approval = body.Bulk } } },
            });
            using var draft = await client.PostAsync($"/api/wf/definitions/{definition}/versions", new StringContent(route, System.Text.Encoding.UTF8, "application/json"), Ct);
            if (!draft.IsSuccessStatusCode)
            {
                return Results.Problem($"draft {(int)draft.StatusCode} {await draft.Content.ReadAsStringAsync(Ct)}");
            }

            var version = (await draft.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(Ct)).GetProperty("id").GetGuid();
            using var activated = await client.PostAsJsonAsync($"/api/wf/versions/{version}/activate", new { rowVersion = 1 }, Ct);
            return activated.IsSuccessStatusCode ? Results.NoContent() : Results.Problem($"activate {(int)activated.StatusCode} {await activated.Content.ReadAsStringAsync(Ct)}");
        });

        // S1.12d: a request of the test module started by the named person in the customer's first company (as a module's
        // save starts one); answers the request and its open tasks.
        app.MapPost("/workflow/start", async (StartBody body) =>
        {
            var requester = await UserIdAsync(code, body.Requester);
            await using var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
            var company = Guid.Parse((await TenancyFixture.ScalarTextAsync(owner, "select id::text from org.companies where lower(code) = lower($1)", Ct, code))!);
            using var client = ApiClient(apiUrl, host, fx.Token(code, user: requester));
            using var started = await client.PostAsJsonAsync("/test/wf/start", new
            {
                documentType = body.DocumentType,
                documentId = Guid.CreateVersion7(),
                companyId = company,
                subjects = Array.Empty<Guid>(),
                values = new Dictionary<string, object> { ["company"] = company, ["amount"] = body.Amount, ["category"] = "travel" },
            }, Ct);
            if (!started.IsSuccessStatusCode)
            {
                return Results.Problem($"start {(int)started.StatusCode} {await started.Content.ReadAsStringAsync(Ct)}");
            }

            var instance = (await started.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(Ct)).GetProperty("instanceId").GetGuid();
            var tasks = await TenancyFixture.ScalarTextAsync(owner, "select string_agg(id::text, ',') from wf.workflow_tasks where instance_id = $1 and status = 'pending'", Ct, instance);
            return Results.Ok(new { instanceId = instance, taskIds = (tasks ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries) });
        });

        // S1.12d: the named person hands their approvals to another for a few days (self-service delegation, S1.26).
        app.MapPost("/delegations", async (DelegationBody body) =>
        {
            var from = await UserIdAsync(code, body.From);
            var to = await UserIdAsync(code, body.To);
            var today = DateOnly.FromDateTime(clock.UtcNow.ToOffset(TimeSpan.FromHours(5)).DateTime);
            using var client = ApiClient(apiUrl, host, fx.Token(code, user: from));
            using var created = await client.PostAsJsonAsync("/api/iam/me/delegations", new { toUserId = to, from = today, to = today.AddDays(5), reason = "leave" }, Ct);
            return created.IsSuccessStatusCode ? Results.NoContent() : Results.Problem($"delegation {(int)created.StatusCode} {await created.Content.ReadAsStringAsync(Ct)}");
        });

        // S1.12d: a customer setting that needs a second administrator, changed by the administrator token (held for
        // approval, 202); answers the key and the held request. GET answers the setting's customer value.
        app.MapPost("/changes/setting", async (HeldSettingBody body) =>
        {
            var key = "test.e2e_" + Guid.NewGuid().ToString("N")[..8];
            await using (var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct))
            {
                await IdentityHarness.ExecAsync(owner, """
                    insert into cfg.settings (key, module_id, data_type, default_value, validation, allowed_layers, requires_approval, description_i18n, name_i18n, is_visible, area, role_rule, self_service, tighten_only)
                    values ($1, 'test', 'int', '10', '{"min":1,"max":1000}', '{tenant}', true, '{"en":"Days to keep drafts","ur":"مسودے رکھنے کے دن"}', '{"en":"Days to keep drafts","ur":"مسودے رکھنے کے دن"}', true, 'test', 'highest', false, false)
                    """, Ct, key);
            }

            using var client = ApiClient(apiUrl, host, fx.Token(code, user: controlAdmin));
            using var held = await client.PutAsJsonAsync($"/api/cfg/settings/{key}", new { layer = "tenant", scopeId = (Guid?)null, value = body.Value, reason = body.Reason }, Ct);
            var text = await held.Content.ReadAsStringAsync(Ct);
            return held.StatusCode == HttpStatusCode.Accepted
                ? Results.Ok(new { key, requestId = System.Text.Json.JsonDocument.Parse(text).RootElement.GetProperty("requestId").GetGuid() })
                : Results.Problem($"setting {(int)held.StatusCode} {text}");
        });
        // S1.74d3: runs what the screens queued, as the worker would (the browser tests have no worker of their own), over the same files.
        app.MapPost("/jobs/run", async () =>
        {
            await using var jobs = await JobRig.ForExistingAsync(fx, code, clock, Ct);
            await jobs.RunUntilIdleAsync(jobs.Worker(extra: s => DocumentTestServices.Register(s, files)), Ct);
            // No worker serves this customer: the health page of a later scenario must go on saying so.
            await using var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
            await IdentityHarness.ExecAsync(owner, "update job.runs set started_at = started_at - interval '1 day' where started_at is not null", Ct);
            return Results.NoContent();
        });
        // Removes the customer-level value of a setting (back to the inherited or standard value); scenarios call it to restore what they changed.
        app.MapDelete("/settings", async (string key) =>
        {
            await using var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
            await IdentityHarness.ExecAsync(owner, "delete from cfg.setting_values where setting_key = $1 and layer = 'tenant'", Ct, key);
            return Results.NoContent();
        });
        app.MapGet("/settings/value", async (string key) =>
        {
            await using var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
            return Results.Ok(new { value = await TenancyFixture.ScalarTextAsync(owner, "select value::text from cfg.setting_values where setting_key = $1 and layer = 'tenant'", Ct, key) });
        });

        // S1.30b (R-162): the attendance of the person and three colleagues in the customer's first company, written as rows the HR services write (RowFactory):
        // the person is an employee (current assignment in a unit of its own) with an open exception two days ago, a waiting correction request and a waiting
        // duty request; today everyone works a shift from 00:00 to 23:59: the person and one colleague have punched, one colleague is on approved leave, one has no
        // punch yet. No attendance policy is assigned, so the dashboard shows those with a shift and no punch as "no policy" (no number has a default).
        // Answers the ids the browser tests look for.
        app.MapPost("/attendance/seed", async (AttendanceSeedBody body) =>
        {
            try
            {
            await using var c = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
            var catalog = Erp.IntegrationTests.Infrastructure.MigratedDatabases.Catalog;
            var user = (Guid)(await new NpgsqlCommand("select id from iam.users where lower(username) = lower($1)", c) { Parameters = { new NpgsqlParameter { Value = body.Username } } }.ExecuteScalarAsync(Ct))!;
            var company = (Guid)(await new NpgsqlCommand("select id from org.companies where lower(code) = lower($1)", c) { Parameters = { new NpgsqlParameter { Value = code } } }.ExecuteScalarAsync(Ct))!;
            var branch = (Guid)(await new NpgsqlCommand("select id from org.branches where company_id = $1 order by created_at, id limit 1", c) { Parameters = { new NpgsqlParameter { Value = company } } }.ExecuteScalarAsync(Ct))!;
            var zone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");
            var now = clock.UtcNow;
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
            await using var tx = await c.BeginTransactionAsync(Ct);
            var factory = new Erp.IntegrationTests.Infrastructure.RowFactory(c, tx, catalog, NextSeedBase(), company);
            async Task<IReadOnlyDictionary<string, object?>> Row(string table, params (string Column, object? Value)[] values) =>
                await factory.InsertAsync(catalog.Tables.Single(t => t.Database == "tenant" && t.FullName == table), values.ToDictionary(v => v.Column, v => v.Value, StringComparer.Ordinal), Ct);
            var unit = (Guid)(await Row("org.org_units"))["id"]!;
            async Task<Guid> Hire(Guid? account)
            {
                var employment = (Guid)(await Row("hrm.employments", ("company_id", company), ("user_ref", account), ("status", "active"), ("employee_type", "permanent"), ("is_primary", true),
                    ("joining_date", today.AddDays(-90)), ("service_start_date", today.AddDays(-90)), ("separation_date", null), ("previous_employment_id", null)))["id"]!;
                var change = (Guid)(await Row("hrm.employment_events", ("company_id", company), ("employment_id", employment)))["id"]!;
                await Row("hrm.employment_assignments", ("company_id", company), ("employment_id", employment), ("event_id", change), ("org_unit_id", unit), ("branch_id", branch),
                    ("valid_from", today.AddDays(-90)), ("valid_to", null), ("location_id", null), ("manager_employment_id", null), ("pay_group_id", null));
                return employment;
            }

            var me = await Hire(user);
            var punched = await Hire(null);
            var onLeave = await Hire(null);
            var silent = await Hire(null);
            var shiftRow = await Row("hrm.shifts", ("company_id", company), ("start_time", new TimeOnly(0, 0)), ("end_time", new TimeOnly(23, 59)), ("crosses_midnight", false), ("is_active", true), ("valid_from", null), ("valid_to", null), ("previous_shift_id", null));
            var (shift, shiftCode) = ((Guid)shiftRow["id"]!, (string)shiftRow["code"]!);
            var roster = (Guid)(await Row("hrm.rosters", ("company_id", company), ("org_unit_id", unit), ("status", "published"), ("period_start", today.AddDays(-1)), ("period_end", today.AddDays(1))))["id"]!;
            foreach (var e in new[] { me, punched, onLeave, silent })
            {
                await Row("hrm.roster_lines", ("company_id", company), ("roster_id", roster), ("employment_id", e), ("work_date", today), ("shift_id", shift), ("day_type", "working"), ("roster_status", "published"), ("reason", "Seeded for the browser tests"));
            }

            foreach (var e in new[] { me, punched })
            {
                await Row("hrm.attendance_events", ("company_id", company), ("employment_id", e), ("event_date", today), ("event_at", now.AddMinutes(-2)), ("direction", "in"), ("source", e == me ? "mobile" : "regularization"),
                    ("is_duplicate", false), ("supersedes_event_id", null), ("device_id", null), ("received_at", now.AddMinutes(-2)));
            }

            await Row("hrm.leave_request_days", ("company_id", company), ("employment_id", onLeave), ("leave_date", today), ("request_status", "approved"));
            var day = (Guid)(await Row("hrm.attendance_days", ("company_id", company), ("employment_id", me), ("work_date", today.AddDays(-2)), ("superseded_at", null), ("result", "incomplete")))["id"]!;
            var exception = (Guid)(await Row("hrm.attendance_exceptions", ("company_id", company), ("employment_id", me), ("attendance_day_id", day), ("work_date", today.AddDays(-2)), ("kind", "missing_out"), ("status", "open")))["id"]!;
            var correction = (Guid)(await Row("hrm.regularization_requests", ("company_id", company), ("employment_id", me), ("exception_id", null), ("work_date", today.AddDays(-3)), ("reason", "Seeded correction"), ("status", "submitted"),
                ("requested_in", now.AddDays(-3)), ("requested_out", null), ("workflow_instance_id", null), ("created_by", user)))["id"]!;
            var duty = (Guid)(await Row("hrm.duty_requests", ("company_id", company), ("employment_id", me), ("kind", "official_visit"), ("status", "submitted"), ("purpose", "Seeded visit"),
                ("start_at", now.AddDays(2)), ("end_at", now.AddDays(2).AddHours(8)), ("workflow_instance_id", null), ("created_by", user)))["id"]!;
            await tx.CommitAsync(Ct);
            var meNo = await TenancyFixture.ScalarTextAsync(c, "select employee_no from hrm.employments where id = $1", Ct, me); // S1.81d: the trail scenario names the person by number
            var punchedNo = await TenancyFixture.ScalarTextAsync(c, "select employee_no from hrm.employments where id = $1", Ct, punched); // a colleague by number: nobody plans their own days (R-3239)
            return Results.Ok(new { company, unit, me, meNo, punched, punchedNo, onLeave, silent, exception, correction, duty, shiftCode, today = today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) });
            }
            catch (Exception ex)
            {
                return Results.Text(ex.ToString(), statusCode: 500); // the seeding says why it failed (test machinery)
            }
        });

        // S1.64a: a location of the customer's company for an attendance site (the browser test makes the site, its boundary and its rule through the screens).
        app.MapPost("/sites/seed", async () =>
        {
            await using var c = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
            var company = (Guid)(await new NpgsqlCommand("select id from org.companies where lower(code) = lower($1)", c) { Parameters = { new NpgsqlParameter { Value = code } } }.ExecuteScalarAsync(Ct))!;
            var branch = (Guid)(await new NpgsqlCommand("select id from org.branches where company_id = $1 order by created_at, id limit 1", c) { Parameters = { new NpgsqlParameter { Value = company } } }.ExecuteScalarAsync(Ct))!;
            var id = Guid.CreateVersion7();
            var location = "SITE" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
            await new NpgsqlCommand("""
                insert into org.locations (id, company_id, code, name_i18n, branch_id, address, region_code, time_zone, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, '{"en":"Browser factory","ur":"براؤزر فیکٹری"}', $4, '{}', 'SD', 'Asia/Karachi', now(), $5, now(), $5)
                """, c) { Parameters = { new NpgsqlParameter { Value = id }, new NpgsqlParameter { Value = company }, new NpgsqlParameter { Value = location }, new NpgsqlParameter { Value = branch }, new NpgsqlParameter { Value = Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId } } }.ExecuteNonQueryAsync(Ct);
            return Results.Ok(new { company, location });
        });

        // S1.64c: one phone punch on the attendance map. An HR administrator makes a site with a circular boundary on a new location through the HR API (the server seals
        // the boundary), then an employment of the company, a phone punch of today, its location evidence judged outside and its open exception are written as rows. The
        // evidence keeps no position (a position is sealed with the customer's key, which the test does not hold), only the rounded map cell. Answers what the test looks for.
        // The site lies some 8 km from the boundary e2e/sites.spec.ts types, so the two scenarios never overlap whichever runs first in shard 6.
        app.MapPost("/location/seed", async () =>
        {
            try
            {
                var zone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");
                var now = clock.UtcNow;
                var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
                await using var c = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
                var catalog = Erp.IntegrationTests.Infrastructure.MigratedDatabases.Catalog;
                var company = (Guid)(await new NpgsqlCommand("select id from org.companies where lower(code) = lower($1)", c) { Parameters = { new NpgsqlParameter { Value = code } } }.ExecuteScalarAsync(Ct))!;
                var branch = (Guid)(await new NpgsqlCommand("select id from org.branches where company_id = $1 order by created_at, id limit 1", c) { Parameters = { new NpgsqlParameter { Value = company } } }.ExecuteScalarAsync(Ct))!;
                var suffix = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
                var hr = Guid.CreateVersion7(now);
                await IdentityHarness.ExecAsync(c, """
                    insert into iam.users (id, username, email, display_name, language, time_zone, is_system, status, created_at, created_by, updated_at, updated_by)
                    values ($1, $4, $5, 'Map HR', 'en', 'Asia/Karachi', false, 'active', $2, $3, $2, $3)
                    """, Ct, hr, now, BaselineSeed.SystemUserId, "map.hr." + suffix.ToLowerInvariant(), "map.hr." + suffix.ToLowerInvariant() + "@example.test");
                await IdentityHarness.ExecAsync(c, """
                    insert into iam.user_roles (id, user_id, role_id, company_id, reason, valid_from, created_at, created_by, updated_at, updated_by)
                    select $1, $2, r.id, null, 'browser test location seed', $3, now(), $4, now(), $4 from iam.roles r where r.code = 'hr_admin' and not r.is_deleted
                    """, Ct, Guid.CreateVersion7(), hr, today.AddDays(-1), BaselineSeed.SystemUserId);
                var location = Guid.CreateVersion7();
                await IdentityHarness.ExecAsync(c, """
                    insert into org.locations (id, company_id, code, name_i18n, branch_id, address, region_code, time_zone, created_at, created_by, updated_at, updated_by)
                    values ($1, $2, $3, '{"en":"Map factory","ur":"نقشہ فیکٹری"}', $4, '{}', 'SD', 'Asia/Karachi', now(), $5, now(), $5)
                    """, Ct, location, company, "MAP" + suffix, branch, BaselineSeed.SystemUserId);

                using var admin = ApiClient(apiUrl, host, fx.Token(code, user: hr));
                async Task<System.Text.Json.JsonElement> Send(HttpMethod method, string url, object? payload = null)
                {
                    using var request = new HttpRequestMessage(method, url) { Content = payload is null ? null : JsonContent.Create(payload) };
                    using var response = await admin.SendAsync(request, Ct);
                    var text = await response.Content.ReadAsStringAsync(Ct);
                    if (!response.IsSuccessStatusCode)
                    {
                        throw new InvalidOperationException($"{method} {url} {(int)response.StatusCode} {text}");
                    }

                    return text.Length == 0 ? default : System.Text.Json.JsonDocument.Parse(text).RootElement.Clone();
                }

                var site = (await Send(HttpMethod.Post, "/api/hrm/attendance/sites", new { companyId = company, locationId = location, kind = "factory" })).GetProperty("id").GetGuid();
                await Send(HttpMethod.Post, $"/api/hrm/attendance/sites/{site}/fences", new { shape = "circle", center = new { latitude = 24.9300m, longitude = 67.0800m }, radiusM = 150m, label = "Gate" });
                var version = (await Send(HttpMethod.Get, $"/api/hrm/attendance/sites/{site}")).GetProperty("site").GetProperty("rowVersion").GetInt64();
                await Send(HttpMethod.Post, $"/api/hrm/attendance/sites/{site}/activate", new { rowVersion = version });

                var joined = today.AddDays(-400);
                var employeeNo = "MAP-" + suffix;
                var punch = Guid.CreateVersion7(now);
                await using var tx = await c.BeginTransactionAsync(Ct);
                var factory = new Erp.IntegrationTests.Infrastructure.RowFactory(c, tx, catalog, NextSeedBase(), company);
                async Task<IReadOnlyDictionary<string, object?>> Row(string table, params (string Column, object? Value)[] values) =>
                    await factory.InsertAsync(catalog.Tables.Single(t => t.Database == "tenant" && t.FullName == table), values.ToDictionary(v => v.Column, v => v.Value, StringComparer.Ordinal), Ct);
                var unit = (Guid)(await Row("org.org_units"))["id"]!;
                var employment = (Guid)(await Row("hrm.employments", ("company_id", company), ("employee_no", employeeNo), ("user_ref", null), ("status", "active"), ("employee_type", "permanent"),
                    ("is_primary", true), ("joining_date", joined), ("service_start_date", joined), ("separation_date", null), ("previous_employment_id", null)))["id"]!;
                var change = (Guid)(await Row("hrm.employment_events", ("company_id", company), ("employment_id", employment)))["id"]!;
                await Row("hrm.employment_assignments", ("company_id", company), ("employment_id", employment), ("event_id", change), ("org_unit_id", unit), ("branch_id", branch),
                    ("valid_from", joined), ("valid_to", null), ("location_id", location), ("manager_employment_id", null), ("pay_group_id", null));
                await Row("hrm.attendance_events", ("id", punch), ("company_id", company), ("employment_id", employment), ("event_date", today), ("event_at", now), ("direction", "in"),
                    ("source", "mobile"), ("device_id", null), ("received_at", now), ("idempotency_key", "map-" + punch.ToString("N")), ("is_duplicate", false), ("supersedes_event_id", null),
                    ("location_result", "outside"), ("distance_band", "medium"), ("is_exception", true));
                // An attendance row names its mode and policy version and no task (S1.67a rule ck_location_evidence_subject); the version is a generated one of this company.
                var policyVersion = (Guid)(await Row("hrm.policy_versions", ("company_id", company)))["id"]!;
                await Row("hrm.location_evidence", ("company_id", company), ("event_id", punch), ("event_date", today), ("employment_id", employment), ("captured_at", now), ("device_time", now),
                    ("received_at", now), ("position", null), ("accuracy_m", 15m), ("grid_cell", "24.93,67.08"), ("location_status", "ok"), ("result", "outside"), ("mode", "B"), ("site_id", site),
                    ("policy_version_id", policyVersion), ("subject_kind", "attendance_event"), ("task_id", null), ("task_event_kind", null),
                    ("fence_id", null), ("distance_m", 420m), ("device_id", null), ("platform", "android"), ("app_version", "1.1.0"), ("network_status", "online"), ("risk_flags", "{}"),
                    ("reason", "Gate 2 was closed"), ("retention_until", null));
                await Row("hrm.attendance_exceptions", ("company_id", company), ("employment_id", employment), ("work_date", today), ("kind", "outside_fence"), ("attendance_day_id", null),
                    ("status", "open"), ("event_id", punch), ("event_date", today), ("severity", "medium"), ("route", "hr"), ("distance_m", 420m), ("reason", "Gate 2 was closed"),
                    ("file_ids", null), ("workflow_instance_id", null), ("decided_at", null));
                // S1.81a: the employee is on a field journey since yesterday (written by row: the service starts one tomorrow at the earliest).
                var journey = Guid.CreateVersion7(now);
                await Row("hrm.field_journeys", ("id", journey), ("company_id", company), ("series_id", journey), ("version_no", 1), ("target_kind", "employees"), ("rule", null), ("org_unit_id", null),
                    ("include_sub_units", false), ("people_count", 1), ("note", "Meter readers"), ("approved_by", null), ("approved_at", null), ("withdrawn_at", null), ("withdrawn_by", null),
                    ("valid_from", today.AddDays(-1)), ("valid_to", null), ("created_by", hr));
                await Row("hrm.field_journey_members", ("company_id", company), ("journey_id", journey), ("employment_id", employment));
                await tx.CommitAsync(Ct);
                return Results.Ok(new { company, employeeNo, site = "Map factory" });
            }
            catch (Exception ex)
            {
                return Results.Problem(ex.ToString());
            }
        });

        // S1.72e: every named person becomes an employee of the customer's first company (a current employment, so they can sit on a case team or be a party), and the opener, who
        // holds the case-type permission, makes two kinds of case through the API: a disciplinary one with an investigation and a decision stage, and a complaint the public
        // report page offers, taken in by the opener. Deadlines are test values. Answers each person's employee number.
        app.MapPost("/cases/seed", async (CasesSeedBody body) =>
        {
            try
            {
                var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi")).DateTime);
                var joined = today.AddDays(-400);
                await using var c = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
                var catalog = Erp.IntegrationTests.Infrastructure.MigratedDatabases.Catalog;
                var company = (Guid)(await new NpgsqlCommand("select id from org.companies where lower(code) = lower($1)", c) { Parameters = { new NpgsqlParameter { Value = code } } }.ExecuteScalarAsync(Ct))!;
                var branch = (Guid)(await new NpgsqlCommand("select id from org.branches where company_id = $1 order by created_at, id limit 1", c) { Parameters = { new NpgsqlParameter { Value = company } } }.ExecuteScalarAsync(Ct))!;
                var suffix = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
                var numbers = new Dictionary<string, string>(StringComparer.Ordinal);
                await using (var tx = await c.BeginTransactionAsync(Ct))
                {
                    var factory = new Erp.IntegrationTests.Infrastructure.RowFactory(c, tx, catalog, NextSeedBase(), company);
                    async Task<IReadOnlyDictionary<string, object?>> Row(string table, params (string Column, object? Value)[] values) =>
                        await factory.InsertAsync(catalog.Tables.Single(t => t.Database == "tenant" && t.FullName == table), values.ToDictionary(v => v.Column, v => v.Value, StringComparer.Ordinal), Ct);
                    var unit = (Guid)(await Row("org.org_units"))["id"]!;
                    foreach (var username in body.Usernames)
                    {
                        var number = $"CASE-{suffix}-{numbers.Count + 1}";
                        var user = await UserIdAsync(code, username);
                        var shown = (string)(await new NpgsqlCommand("select display_name from iam.users where id = $1", c, tx) { Parameters = { new NpgsqlParameter { Value = user } } }.ExecuteScalarAsync(Ct))!;
                        var person = (Guid)(await Row("hrm.persons", ("first_name", shown.Split(' ')[0]), ("middle_name", null), ("last_name", shown.Split(' ')[^1]), ("merged_into_person_id", null), ("anonymised_at", null)))["id"]!;
                        var employment = (Guid)(await Row("hrm.employments", ("company_id", company), ("person_id", person), ("employee_no", number), ("user_ref", user), ("status", "active"),
                            ("employee_type", "permanent"), ("is_primary", true), ("joining_date", joined), ("service_start_date", joined), ("separation_date", null), ("previous_employment_id", null)))["id"]!;
                        var change = (Guid)(await Row("hrm.employment_events", ("company_id", company), ("employment_id", employment)))["id"]!;
                        await Row("hrm.employment_assignments", ("company_id", company), ("employment_id", employment), ("event_id", change), ("org_unit_id", unit), ("branch_id", branch),
                            ("valid_from", joined), ("valid_to", null), ("location_id", null), ("manager_employment_id", null), ("pay_group_id", null));
                        numbers[username] = number;
                    }

                    await tx.CommitAsync(Ct);
                }

                var opener = await UserIdAsync(code, body.Opener);
                using var client = ApiClient(apiUrl, host, fx.Token(code, user: opener));
                async Task<string> TypeAsync(string typeCode, string kind, string en, string ur, bool anonymous)
                {
                    var name = $"{en} {suffix}";
                    using var made = await client.PostAsJsonAsync("/api/hrm/case-types", new
                    {
                        companyId = company, code = typeCode + suffix.ToLowerInvariant(), name = new { en = name, ur = $"{ur} {suffix}" }, kind, confidentiality = "restricted",
                        stages = new object[]
                        {
                            new { code = "intake", name = new { en = "Intake", ur = "وصولی" } },
                            new { code = "investigation", name = new { en = "Investigation", ur = "تفتیش" }, deadlineDays = 7, deadlineBasis = "calendar" },
                            new { code = "decision", name = new { en = "Decision", ur = "فیصلہ" }, decision = true },
                        },
                        outcomes = new object[] { new { code = "warning", name = new { en = "Written warning", ur = "تحریری تنبیہ" }, action = "warning" }, new { code = "cleared", name = new { en = "Cleared", ur = "بری" } } },
                        routing = new { intake = new[] { opener } }, anonymousAllowed = anonymous,
                    }, Ct);
                    return made.IsSuccessStatusCode ? name : throw new InvalidOperationException($"case type {(int)made.StatusCode} {await made.Content.ReadAsStringAsync(Ct)}");
                }

                var discipline = await TypeAsync("disc", "disciplinary", "Discipline", "تادیب", false);
                var complaint = await TypeAsync("comp", "complaint", "Complaint", "شکایت", true);
                return Results.Ok(new { numbers, discipline, complaint });
            }
            catch (Exception ex)
            {
                return Results.Problem(ex.ToString());
            }
        });

        // S1.89b: the named person as a current employee, and somebody who left 400 days ago with a contact row and no user: what a privacy request finds, and what may go once a period is set.
        app.MapPost("/privacy/seed", async (PeopleSeedBody body) =>
        {
            try
            {
                var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi")).DateTime);
                await using var c = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
                var catalog = Erp.IntegrationTests.Infrastructure.MigratedDatabases.Catalog;
                var company = (Guid)(await new NpgsqlCommand("select id from org.companies where lower(code) = lower($1)", c) { Parameters = { new NpgsqlParameter { Value = code } } }.ExecuteScalarAsync(Ct))!;
                var branch = (Guid)(await new NpgsqlCommand("select id from org.branches where company_id = $1 order by created_at, id limit 1", c) { Parameters = { new NpgsqlParameter { Value = company } } }.ExecuteScalarAsync(Ct))!;
                var mark = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
                var user = await UserIdAsync(code, body.Username);
                await using var tx = await c.BeginTransactionAsync(Ct);
                var factory = new Erp.IntegrationTests.Infrastructure.RowFactory(c, tx, catalog, NextSeedBase(), company);
                async Task<Guid> Row(string table, params (string Column, object? Value)[] values) =>
                    (Guid)(await factory.InsertAsync(catalog.Tables.Single(t => t.Database == "tenant" && t.FullName == table), values.ToDictionary(v => v.Column, v => v.Value, StringComparer.Ordinal), Ct))["id"]!;
                var unit = await Row("org.org_units");
                async Task<Guid> PersonAsync(string first, string number, Guid? signIn, DateOnly joined, DateOnly? left)
                {
                    var person = await Row("hrm.persons", ("first_name", first), ("middle_name", null), ("last_name", "Seed"), ("merged_into_person_id", null), ("anonymised_at", null));
                    var employment = await Row("hrm.employments", ("company_id", company), ("person_id", person), ("employee_no", number), ("user_ref", signIn), ("status", left is null ? "active" : "separated"),
                        ("employee_type", "permanent"), ("is_primary", true), ("joining_date", joined), ("service_start_date", joined), ("separation_date", left), ("previous_employment_id", null));
                    var change = await Row("hrm.employment_events", ("company_id", company), ("employment_id", employment));
                    await Row("hrm.employment_assignments", ("company_id", company), ("employment_id", employment), ("event_id", change), ("org_unit_id", unit), ("branch_id", branch),
                        ("valid_from", joined), ("valid_to", null), ("location_id", null), ("manager_employment_id", null), ("pay_group_id", null));
                    await Row("hrm.person_contacts", ("person_id", person));
                    return person;
                }

                await PersonAsync("Nida" + mark, "NOW-" + mark, user, today.AddDays(-400), null);
                var leaver = await PersonAsync("Laila" + mark, "LEFT-" + mark, null, today.AddDays(-900), today.AddDays(-400));
                await tx.CommitAsync(Ct);
                return Results.Ok(new { name = "Nida" + mark, number = "NOW-" + mark, leaver = "Laila" + mark, leaverId = leaver });
            }
            catch (Exception ex)
            {
                return Results.Problem(ex.ToString());
            }
        });
        // G30: the named employee under the named line manager, in probation, with a published review form that only this person's policy names; and leaving, with an offboarding checklist whose first
        // task is a published exit form. Every step on it is taken on the pages.
        app.MapPost("/review-form/seed", async (ReviewSeedBody body) =>
        {
            try
            {
                var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi")).DateTime);
                await using var c = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
                var catalog = Erp.IntegrationTests.Infrastructure.MigratedDatabases.Catalog;
                var company = (Guid)(await new NpgsqlCommand("select id from org.companies where lower(code) = lower($1)", c) { Parameters = { new NpgsqlParameter { Value = code } } }.ExecuteScalarAsync(Ct))!;
                var branch = (Guid)(await new NpgsqlCommand("select id from org.branches where company_id = $1 order by created_at, id limit 1", c) { Parameters = { new NpgsqlParameter { Value = company } } }.ExecuteScalarAsync(Ct))!;
                var mark = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
                var (manager, employee) = (await UserIdAsync(code, body.Manager), await UserIdAsync(code, body.Employee));
                await using var tx = await c.BeginTransactionAsync(Ct);
                var factory = new Erp.IntegrationTests.Infrastructure.RowFactory(c, tx, catalog, NextSeedBase(), company);
                async Task<Guid> Row(string table, params (string Column, object? Value)[] values) =>
                    (Guid)(await factory.InsertAsync(catalog.Tables.Single(t => t.Database == "tenant" && t.FullName == table), values.ToDictionary(v => v.Column, v => v.Value, StringComparer.Ordinal), Ct))["id"]!;
                var unit = await Row("org.org_units");
                async Task<Guid> PersonAsync(string first, string number, Guid user, string type, Guid? under)
                {
                    var person = await Row("hrm.persons", ("first_name", first), ("middle_name", null), ("last_name", "Seed"), ("merged_into_person_id", null), ("anonymised_at", null));
                    var joined = today.AddDays(-85);
                    var employment = await Row("hrm.employments", ("company_id", company), ("person_id", person), ("employee_no", number), ("user_ref", user), ("status", "active"), ("employee_type", type), ("is_primary", true),
                        ("joining_date", joined), ("service_start_date", joined), ("confirmation_date", null), ("separation_date", null), ("previous_employment_id", null));
                    var change = await Row("hrm.employment_events", ("company_id", company), ("employment_id", employment));
                    await Row("hrm.employment_assignments", ("company_id", company), ("employment_id", employment), ("event_id", change), ("org_unit_id", unit), ("branch_id", branch),
                        ("valid_from", joined), ("valid_to", null), ("location_id", null), ("manager_employment_id", under), ("pay_group_id", null));
                    return employment;
                }

                async Task SqlAsync(string sql, params object[] values)
                {
                    await using var command = new NpgsqlCommand(sql, c, tx);
                    foreach (var value in values)
                    {
                        command.Parameters.Add(new NpgsqlParameter { Value = value });
                    }

                    await command.ExecuteNonQueryAsync(Ct);
                }

                var by = BaselineSeed.SystemUserId;
                async Task FormAsync(string formCode, string name, string purpose, string schema)
                {
                    var (form, version) = (Guid.CreateVersion7(), Guid.CreateVersion7());
                    await SqlAsync("""
                        insert into hrm.form_definitions (id, company_id, code, name_i18n, purpose, is_active, created_at, created_by, updated_at, updated_by)
                        values ($1, $2, $3, jsonb_build_object('en', $4::text, 'ur', 'فارم'), $5, true, now(), $6, now(), $6)
                        """, form, company, formCode, name, purpose, by);
                    await SqlAsync("""
                        insert into hrm.form_versions (id, form_id, version, schema, status, created_at, created_by, updated_at, updated_by)
                        values ($1, $2, 1, $3::text::jsonb, 'draft', now(), $4, now(), $4)
                        """, version, form, schema, by);
                    await SqlAsync("update hrm.form_versions set status = 'active' where id = $1", version); // a version starts as a draft
                    await SqlAsync("update hrm.form_definitions set active_version_id = $2 where id = $1", form, version);
                }

                await FormAsync("RV" + mark, "Probation form " + mark, "probation_review", """
                    {"scales":[{"code":"five","name":{"en":"Five points","ur":"پانچ درجے"},"min":1,"max":5}],"blocks":[
                    {"id":"s1","kind":"section","label":{"en":"The work","ur":"کام"},"access":["manager"]},
                    {"id":"quality","kind":"competency","label":{"en":"Quality of work","ur":"کام کا معیار"},"scale":"five","weight":1,"mandatory":true},
                    {"id":"s2","kind":"section","label":{"en":"For HR","ur":"ایچ آر کے لیے"},"access":["hr"]},
                    {"id":"papers","kind":"yes_no","label":{"en":"Papers complete","ur":"کاغذات مکمل"},"mandatory":true}]}
                    """);
                await FormAsync("EX" + mark, "Exit form " + mark, "custom", """
                    {"blocks":[{"id":"why","kind":"long_text","label":{"en":"Why are you leaving?","ur":"آپ کیوں جا رہے ہیں؟"},"mandatory":true}]}
                    """);
                var type = "rv_" + mark;
                var policy = Guid.CreateVersion7();
                await SqlAsync("""
                    insert into hrm.policies (id, company_id, code, name_i18n, policy_type, source, is_active, created_at, created_by, updated_at, updated_by)
                    values ($1, $2, $3, jsonb_build_object('en', $3::text), 'probation', 'tenant', true, now(), $4, now(), $4)
                    """, policy, company, "RV" + mark, by);
                await SqlAsync("""
                    insert into hrm.policy_versions (id, policy_id, version, parameters, status, is_overridden, valid_from, created_at, created_by, updated_at, updated_by)
                    values (gen_random_uuid(), $1, 1, jsonb_build_object('months', 3, 'reviewForm', $2::text), 'active', false, date '2020-01-01', now(), $3, now(), $3)
                    """, policy, "RV" + mark, by);
                await SqlAsync("""
                    insert into hrm.policy_assignments (id, company_id, policy_id, precedence, rule, valid_from, created_at, created_by, updated_at, updated_by)
                    values (gen_random_uuid(), $1, $2, 1, jsonb_build_object('conditions', jsonb_build_array(jsonb_build_object('attribute', 'employee_type', 'operator', 'in', 'values', jsonb_build_array($3::text)))),
                        date '2020-01-01', now(), $4, now(), $4)
                    """, company, policy, type, by);
                var managers = await PersonAsync("Mahnoor" + mark, "MG-" + mark, manager, "permanent", null);
                var employment = await PersonAsync("Bilal" + mark, "PB-" + mark, employee, type, managers);
                await Row("hrm.probation_records", ("company_id", company), ("employment_id", employment), ("start_date", today.AddDays(-85)), ("end_date", today.AddDays(5)), ("extended_to", null), ("status", "in_progress"),
                    ("review_form_response_id", null), ("decision_date", null), ("proposed_outcome", null), ("proposed_extension_to", null), ("proposal_comments", null), ("proposed_by", null), ("proposed_at", null), ("workflow_instance_id", null));
                var template = Guid.CreateVersion7();
                var (separation, checklist) = (Guid.CreateVersion7(), Guid.CreateVersion7());
                await SqlAsync("""
                    insert into hrm.checklist_templates (id, company_id, code, name_i18n, kind, applies_rule, is_active, created_at, created_by, updated_at, updated_by)
                    values ($1, $2, $3, jsonb_build_object('en', 'Offboarding'), 'offboarding', '{"conditions":[]}', false, now(), $4, now(), $4)
                    """, template, company, "OF" + mark, by);
                await SqlAsync("""
                    insert into hrm.separations (id, company_id, employment_id, kind, submitted_on, notice_period_days, last_working_day, status, accepted_at, created_at, created_by, updated_at, updated_by)
                    values ($1, $2, $3, 'resignation', $4, 0, $5, 'accepted', now(), now(), $6, now(), $6)
                    """, separation, company, employment, today, today.AddDays(30), employee);
                await SqlAsync("""
                    insert into hrm.checklists (id, company_id, employment_id, template_id, kind, separation_id, anchor_date, status, created_at, created_by, updated_at, updated_by)
                    values ($1, $2, $3, $4, 'offboarding', $5, $6, 'open', now(), $7, now(), $7)
                    """, checklist, company, employment, template, separation, today.AddDays(30), by);
                var templateItem = Guid.CreateVersion7();
                await SqlAsync("""
                    insert into hrm.checklist_template_items (id, template_id, seq, title_i18n, owner_kind, due_offset_days, is_clearance, action_kind, action_ref, created_at, created_by, updated_at, updated_by)
                    values ($1, $2, 10, jsonb_build_object('en', 'Exit form', 'ur', 'رخصتی فارم'), 'employee', -2, true, 'form', $3, now(), $4, now(), $4)
                    """, templateItem, template, "EX" + mark, by);
                await SqlAsync("""
                    insert into hrm.checklist_items (id, checklist_id, template_item_id, seq, title_i18n, owner_kind, due_date, is_clearance, action_kind, action_ref, status, created_at, created_by, updated_at, updated_by)
                    select gen_random_uuid(), $1, t.id, t.seq, t.title_i18n, t.owner_kind, $3, t.is_clearance, t.action_kind, t.action_ref, 'pending', now(), $4, now(), $4 from hrm.checklist_template_items t where t.id = $2
                    """, checklist, templateItem, today.AddDays(28), by);
                await tx.CommitAsync(Ct);
                return Results.Ok(new { number = "PB-" + mark, form = "Probation form " + mark, exitForm = "Exit form " + mark });
            }
            catch (Exception ex)
            {
                return Results.Problem(ex.ToString());
            }
        });

        // S1.98: somebody who applied for a published job, as the careers page stores it; and what is left of them (the proof that erasing did what the page says).
        app.MapPost("/candidate/seed", async () =>
        {
            try
            {
                await using var c = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
                var company = (Guid)(await new NpgsqlCommand("select id from org.companies where lower(code) = lower($1)", c) { Parameters = { new NpgsqlParameter { Value = code } } }.ExecuteScalarAsync(Ct))!;
                var mark = Guid.NewGuid().ToString("N")[..6];
                var posting = await Erp.IntegrationTests.Recruitment.CareersSupport.PostingAsync(c, company, Ct, "published", "TEST clerk " + mark);
                var id = Guid.CreateVersion7();
                var email = $"cand-{mark}@probe.test";
                var by = Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId;
                await Erp.IntegrationTests.Recruitment.CareersSupport.ExecAsync(c, """
                    insert into hrm.candidates (id, first_name, last_name, email, email_hash, source, last_applied_at, created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, $2, 'Khan', $3, $4, 'careers_page', now(), now(), $5, now(), $5, 1)
                    """, Ct, id, "Zara" + mark, email, Guid.NewGuid().ToByteArray(), by);
                await Erp.IntegrationTests.Recruitment.CareersSupport.ExecAsync(c, """
                    insert into hrm.applications (id, company_id, candidate_id, posting_id, requisition_id, org_unit_id, source, submitted_at, review_needed, status, created_at, created_by, updated_at, updated_by, row_version)
                    select $1, p.company_id, $2, p.id, p.requisition_id, r.org_unit_id, 'careers_page', now(), false, 'active', now(), $3, now(), $3, 1 from hrm.job_postings p join hrm.requisitions r on r.id = p.requisition_id where p.id = $4
                    """, Ct, Guid.CreateVersion7(), id, by, posting.Posting);
                return Results.Ok(new { id, name = $"Zara{mark} Khan", email });
            }
            catch (Exception ex)
            {
                return Results.Problem(ex.ToString());
            }
        });
        app.MapGet("/candidate", async (Guid id) =>
        {
            await using var c = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
            await using var command = new NpgsqlCommand("select c.first_name, c.email, c.anonymised_at is not null, (select string_agg(a.status, ',') from hrm.applications a where a.candidate_id = c.id) from hrm.candidates c where c.id = $1", c) { Parameters = { new NpgsqlParameter { Value = id } } };
            await using var r = await command.ExecuteReaderAsync(Ct);
            await r.ReadAsync(Ct);
            return Results.Ok(new { firstName = r.GetString(0), email = r.GetString(1), erased = r.GetBoolean(2), applications = r.IsDBNull(3) ? null : r.GetString(3) });
        });

        // G15: an offer with pay that the candidate accepted and the company countersigned, and a salary structure that takes it. Nobody is hired and no salary is given: that is what the scenario does.
        app.MapPost("/offer/seed", async () =>
        {
            try
            {
                await using var c = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
                var by = BaselineSeed.SystemUserId;
                var company = Guid.Parse((await TenancyFixture.ScalarTextAsync(c, "select id::text from org.companies where lower(code) = lower($1)", Ct, code))!);
                var currency = await TenancyFixture.ScalarTextAsync(c, "select base_currency_code::text from org.companies where id = $1", Ct, company);
                var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi")).DateTime);
                var mark = Guid.NewGuid().ToString("N")[..6];
                var posting = await Erp.IntegrationTests.Recruitment.CareersSupport.PostingAsync(c, company, Ct, "published", "TEST officer " + mark);
                var catalog = Erp.IntegrationTests.Infrastructure.MigratedDatabases.Catalog;
                await using (var tx = await c.BeginTransactionAsync(Ct))
                {
                    var factory = new Erp.IntegrationTests.Infrastructure.RowFactory(c, tx, catalog, NextSeedBase(), company);
                    async Task<Guid> Row(string table, params (string Column, object? Value)[] values) =>
                        (Guid)(await factory.InsertAsync(catalog.Tables.Single(t => t.Database == "tenant" && t.FullName == table), values.ToDictionary(v => v.Column, v => v.Value, StringComparer.Ordinal), Ct))["id"]!;
                    var component = await Row("hrm.pay_components", ("company_id", company), ("code", "BAS" + mark.ToUpperInvariant()), ("kind", "earning"), ("is_active", true));
                    var structure = await Row("hrm.salary_structures", ("company_id", company), ("code", "OFF" + mark.ToUpperInvariant()), ("name_i18n", "{\"en\":\"Office staff " + mark + "\",\"ur\":\"دفتری عملہ\"}"), ("is_active", true));
                    await Row("hrm.salary_structure_components", ("company_id", company), ("structure_id", structure), ("component_id", component), ("currency_code", currency), ("is_mandatory", true), ("valid_from", today.AddYears(-1)), ("valid_to", null));

                    // Somebody who works here and applied on the careers page like everybody else: the application does not say so (R-3576).
                    var branch = Guid.Parse((await TenancyFixture.ScalarTextAsync(c, "select id::text from org.branches where company_id = $1 order by created_at, id limit 1", Ct, company))!);
                    var oldUnit = await Row("org.org_units", ("is_active", true));
                    var joined = today.AddYears(-1);
                    var staff = await Row("hrm.persons", ("first_name", "Omar" + mark), ("middle_name", null), ("last_name", "Staff"), ("merged_into_person_id", null), ("anonymised_at", null));
                    var works = await Row("hrm.employments", ("company_id", company), ("person_id", staff), ("employee_no", "OWN-" + mark.ToUpperInvariant()), ("user_ref", null), ("status", "active"), ("employee_type", "permanent"),
                        ("is_primary", true), ("joining_date", joined), ("service_start_date", joined), ("separation_date", null), ("previous_employment_id", null), ("confirmation_date", null), ("expected_end_date", null));
                    var job = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object> { ["assignment"] = new Dictionary<string, object>
                    {
                        ["org_unit_id"] = oldUnit, ["branch_id"] = branch, ["title"] = "Clerk", ["fte"] = 1, ["is_acting"] = false, ["cost_allocation"] = new[] { new { department = oldUnit, pct = 1 } },
                    } });
                    var began = await Row("hrm.employment_events", ("company_id", company), ("employment_id", works), ("kind", "hire"), ("reason_code", "new_position"), ("effective_date", joined), ("status", "effective"), ("changes", job), ("corrects_event_id", null), ("workflow_instance_id", null));
                    await Row("hrm.employment_assignments", ("company_id", company), ("employment_id", works), ("event_id", began), ("org_unit_id", oldUnit), ("branch_id", branch), ("title", "Clerk"), ("fte", 1m), ("is_acting", false),
                        ("cost_allocation", $"[{{\"department\":\"{oldUnit}\",\"pct\":1}}]"), ("valid_from", joined), ("valid_to", null), ("location_id", null), ("position_id", null), ("grade_id", null), ("manager_employment_id", null), ("pay_group_id", null), ("work_schedule", null));
                    await tx.CommitAsync(Ct);
                }

                var (candidate, application, offer) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
                await Erp.IntegrationTests.Recruitment.CareersSupport.ExecAsync(c, """
                    insert into hrm.candidates (id, first_name, last_name, email, email_hash, phone, city, profile, source, last_applied_at, created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, $2, 'Khan', $3, $4, '+923001234567', 'Lahore', '{"education":["BSc Accounting"],"experience":["Clerk, 3 years"],"skills":[]}'::jsonb, 'careers_page', now(), now(), $5, now(), $5, 1)
                    """, Ct, candidate, "Zara" + mark, $"offer-{mark}@probe.test", Guid.NewGuid().ToByteArray(), by);
                await Erp.IntegrationTests.Recruitment.CareersSupport.ExecAsync(c, """
                    insert into hrm.applications (id, company_id, candidate_id, posting_id, requisition_id, org_unit_id, source, submitted_at, review_needed, status, created_at, created_by, updated_at, updated_by, row_version)
                    select $1, p.company_id, $2, p.id, p.requisition_id, p.org_unit_id, 'careers_page', now(), false, 'active', now(), $3, now(), $3, 1 from hrm.job_postings p where p.id = $4
                    """, Ct, application, candidate, by, posting.Posting);
                await Erp.IntegrationTests.Recruitment.CareersSupport.ExecAsync(c, """
                    insert into hrm.offers (id, application_id, candidate_id, version, job_title, start_date, expires_at, terms_template_code, terms_text, language, status, created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, $2, $3, 1, $4, $5, $6, 'standard', 'TEST terms', 'en', 'draft', now(), $7, now(), $7, 1)
                    """, Ct, offer, application, candidate, "Officer " + mark, today.AddDays(14), clock.UtcNow.AddDays(5), by);
                await Erp.IntegrationTests.Recruitment.CareersSupport.ExecAsync(c, """
                    insert into hrm.offer_lines (id, offer_id, component_code, amount, currency_code, created_at, created_by, updated_at, updated_by, row_version) values (gen_random_uuid(), $1, $2, 150000, $3, now(), $4, now(), $4, 1)
                    """, Ct, offer, "BAS" + mark.ToUpperInvariant(), currency!, by);
                // Somebody else who applied for the same job and has no offer yet.
                var second = Guid.CreateVersion7();
                await Erp.IntegrationTests.Recruitment.CareersSupport.ExecAsync(c, """
                    insert into hrm.candidates (id, first_name, last_name, email, email_hash, profile, source, last_applied_at, created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, $2, 'Raza', $3, $4, '{"education":["Diploma in retail"],"experience":[],"skills":["Till"]}'::jsonb, 'careers_page', now(), now(), $5, now(), $5, 1)
                    """, Ct, second, "Bilal" + mark, $"second-{mark}@probe.test", Guid.NewGuid().ToByteArray(), by);
                await Erp.IntegrationTests.Recruitment.CareersSupport.ExecAsync(c, """
                    insert into hrm.applications (id, company_id, candidate_id, posting_id, requisition_id, org_unit_id, source, submitted_at, review_needed, status, created_at, created_by, updated_at, updated_by, row_version)
                    select $1, p.company_id, $2, p.id, p.requisition_id, p.org_unit_id, 'careers_page', now(), false, 'active', now(), $3, now(), $3, 1 from hrm.job_postings p where p.id = $4
                    """, Ct, Guid.CreateVersion7(), second, by, posting.Posting);
                foreach (var step in new[] { "status = 'pending'", "status = 'approved', decided_at = now(), decided_by = $2", "status = 'sent', sent_at = now(), sent_by = $2, token_hash = $3, document_sha256 = repeat('a', 64)", "status = 'accepted', responded_at = now(), token_hash = null, evidence = '{\"codeChecked\": true}'::jsonb", "countersigned_at = now(), countersigned_by = $2" })
                {
                    object?[] values = [offer, .. (step.Contains("$2", StringComparison.Ordinal) ? new object?[] { by } : []), .. (step.Contains("$3", StringComparison.Ordinal) ? new object?[] { Guid.NewGuid().ToByteArray() } : [])];
                    await Erp.IntegrationTests.Recruitment.CareersSupport.ExecAsync(c, $"update hrm.offers set {step}, row_version = row_version + 1 where id = $1", Ct, values);
                }

                return Results.Ok(new { offer, name = "Zara" + mark, structure = "Office staff " + mark, title = "Officer " + mark, job = "TEST officer " + mark, second = "Bilal" + mark, component = "BAS" + mark.ToUpperInvariant(), staff = "Omar" + mark, staffNo = "OWN-" + mark.ToUpperInvariant() });
            }
            catch (Exception ex)
            {
                return Results.Problem(ex.ToString());
            }
        });

        // S1.95: an open internal job of the customer's first company, with a question and a privacy notice in force, and a work e-mail address for the named employee (made by `/privacy/seed`).
        app.MapPost("/internal-jobs/seed", async (PeopleSeedBody body) =>
        {
            try
            {
                var user = await UserIdAsync(code, body.Username);
                await using var c = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
                await Erp.IntegrationTests.Recruitment.CareersSupport.SetAsync(c, "hrm.rec.privacy_notice_version", "\"test-notice-1\"", Ct); // the careers page itself stays closed
                await Erp.IntegrationTests.Recruitment.CareersSupport.SetAsync(c, "hrm.rec.privacy_notice_en", "\"We keep your application to consider you for the job. TEST notice.\"", Ct);
                await Erp.IntegrationTests.Recruitment.CareersSupport.SetAsync(c, "hrm.rec.privacy_notice_ur", "\"ہم آپ کی درخواست ملازمت پر غور کے لیے رکھتے ہیں۔\"", Ct);
                var company = Guid.Parse((await TenancyFixture.ScalarTextAsync(c, "select company_id::text from hrm.employments where user_ref = $1", Ct, user))!);
                var posting = await Erp.IntegrationTests.Recruitment.CareersSupport.PostingAsync(c, company, Ct, "published", "Internal buyer " + Guid.NewGuid().ToString("N")[..5]);
                await TenancyFixture.ExecAsync(c, "update hrm.job_postings set internal_only = true, published_at = $2 where id = $1", Ct, posting.Posting, clock.UtcNow.AddMinutes(-1));
                await TenancyFixture.ExecAsync(c, """
                    insert into hrm.person_contacts (id, person_id, kind, value, is_primary, created_at, created_by, updated_at, updated_by, row_version)
                    select $1, person_id, 'email_work', $3, true, now(), $4, now(), $4, 1 from hrm.employments where user_ref = $2
                    """, Ct, Guid.CreateVersion7(), user, body.Username.ToLowerInvariant() + "@work.test", BaselineSeed.SystemUserId);
                return Results.Ok(new { title = posting.Title, id = posting.Posting });
            }
            catch (Exception ex)
            {
                return Results.Problem(ex.ToString());
            }
        });
        // S1.100: for the named employee (made by `/privacy/seed`) a sealed bank account and an active loan of three installments; and a candidate of the customer's company with consents, one withdrawn.
        app.MapPost("/last-functions/seed", async (PeopleSeedBody body) =>
        {
            try
            {
                const string number = "01123456702", iban = "PK36SCBL0000001123456702"; // the example of the public IBAN registry
                var by = BaselineSeed.SystemUserId;
                var user = await UserIdAsync(code, body.Username);
                var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi")).DateTime);
                var month = new DateOnly(today.Year, today.Month, 1);
                var mark = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
                var keys = await TenantFieldKeys.LoadAsync(fx.Secrets, code, Ct);
                await using var c = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
                var catalog = Erp.IntegrationTests.Infrastructure.MigratedDatabases.Catalog;
                var company = Guid.Parse((await TenancyFixture.ScalarTextAsync(c, "select company_id::text from hrm.employments where user_ref = $1", Ct, user))!);
                var employment = Guid.Parse((await TenancyFixture.ScalarTextAsync(c, "select id::text from hrm.employments where user_ref = $1", Ct, user))!);
                var posting = await Erp.IntegrationTests.Recruitment.CareersSupport.PostingAsync(c, company, Ct, "published", "Storekeeper " + mark);
                var loan = Guid.CreateVersion7();
                await using (var tx = await c.BeginTransactionAsync(Ct))
                {
                    var factory = new Erp.IntegrationTests.Infrastructure.RowFactory(c, tx, catalog, NextSeedBase(), company);
                    async Task<Guid> Row(string table, params (string Column, object? Value)[] values) =>
                        (Guid)(await factory.InsertAsync(catalog.Tables.Single(t => t.Database == "tenant" && t.FullName == table), values.ToDictionary(v => v.Column, v => v.Value, StringComparer.Ordinal), Ct))["id"]!;
                    var bank = await Row("ref.banks", ("name_i18n", "{\"en\":\"Harbour Bank " + mark + "\",\"ur\":\"ہاربر بینک\"}"), ("is_active", true));
                    await Row("hrm.employee_bank_accounts", ("company_id", company), ("employment_id", employment), ("payment_mode", "bank_transfer"), ("bank_id", bank), ("account_title", "Test Title"),
                        ("account_number", keys.Encrypt(System.Text.Encoding.UTF8.GetBytes(number), "hrm.employee_bank_accounts.account_number")), ("iban", keys.Encrypt(System.Text.Encoding.UTF8.GetBytes(iban), "hrm.employee_bank_accounts.iban")),
                        ("account_number_hmac", keys.BlindIndex(System.Text.Encoding.UTF8.GetBytes(number), "hrm.employee_bank_accounts.account_number")), ("iban_hmac", keys.BlindIndex(System.Text.Encoding.UTF8.GetBytes(iban), "hrm.employee_bank_accounts.iban")),
                        ("split_kind", "remainder"), ("split_value", null), ("priority", 1), ("valid_from", today.AddDays(-60)), ("valid_to", null));
                    var group = await Row("hrm.pay_groups", ("company_id", company), ("frequency", "monthly"), ("is_active", true));
                    var type = await Row("hrm.loan_types", ("company_id", company), ("is_active", true));
                    await using (var add = new NpgsqlCommand("""
                        insert into hrm.loans (id, company_id, loan_no, employment_id, loan_type_id, principal, currency_code, interest_rate, installments, interest_method, status, created_at, created_by, updated_at, updated_by, row_version)
                        select $1, $2, $3, $4, $5, 6000, g.currency_code, 0, 3, 'none', 'applied', now(), $6, now(), $6, 1 from hrm.pay_groups g where g.id = $7
                        """, c, tx) { Parameters = { new() { Value = loan }, new() { Value = company }, new() { Value = "LN-" + mark }, new() { Value = employment }, new() { Value = type }, new() { Value = by }, new() { Value = group } } })
                    {
                        await add.ExecuteNonQueryAsync(Ct);
                    }

                    for (var i = 1; i <= 3; i++)
                    {
                        var start = month.AddMonths(i - 1);
                        var end = start.AddMonths(1).AddDays(-1);
                        var period = await Row("hrm.pay_periods", ("company_id", company), ("pay_group_id", group), ("status", i == 1 ? "open" : "future"), ("start_date", start), ("end_date", end), ("cut_off_date", end), ("payment_date", end));
                        await Row("hrm.loan_installments", ("company_id", company), ("loan_id", loan), ("seq", i), ("pay_period_id", period), ("principal_amount", 2000m), ("interest_amount", 0m), ("status", "scheduled"), ("pay_result_line_id", null));
                    }

                    await tx.CommitAsync(Ct);
                }

                await TenancyFixture.ExecAsync(c, "update hrm.loans set status = 'approved' where id = $1", Ct, loan);
                await TenancyFixture.ExecAsync(c, "update hrm.loans set status = 'active', disbursed_on = $2 where id = $1", Ct, loan, today.AddDays(-1));
                await TenancyFixture.ExecAsync(c, """
                    insert into hrm.loan_transactions (id, company_id, loan_id, kind, amount, txn_date, source_type, source_id, reference, created_at, created_by)
                    values ($1, $2, $3, 'disbursement', 6000, $4, 'hrm.loans', $3, 'TEST', now(), $5)
                    """, Ct, Guid.CreateVersion7(), company, loan, today.AddDays(-1), by);

                var candidate = Guid.CreateVersion7();
                await TenancyFixture.ExecAsync(c, """
                    insert into hrm.candidates (id, first_name, last_name, email, email_hash, source, last_applied_at, created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, 'Kiran', $2, $3, $4, 'careers_page', $5, now(), $6, now(), $6, 1)
                    """, Ct, candidate, mark, mark.ToLowerInvariant() + "@candidate.test", Guid.NewGuid().ToByteArray(), clock.UtcNow, by);
                await TenancyFixture.ExecAsync(c, """
                    insert into hrm.applications (id, company_id, candidate_id, posting_id, requisition_id, org_unit_id, source, submitted_at, review_needed, status, created_at, created_by, updated_at, updated_by, row_version)
                    select $1, p.company_id, $2, p.id, p.requisition_id, p.org_unit_id, 'careers_page', $3, false, 'active', now(), $4, now(), $4, 1 from hrm.job_postings p where p.id = $5
                    """, Ct, Guid.CreateVersion7(), candidate, clock.UtcNow, by, posting.Posting);
                foreach (var (kind, action, version, days) in new[] { ("process_application", "given", "notice-1", 20), ("talent_pool", "given", "notice-1", 20), ("talent_pool", "withdrawn", "notice-2", 5) })
                {
                    await TenancyFixture.ExecAsync(c, """
                        insert into hrm.candidate_consents (id, candidate_id, kind, action, notice_version, given_at, expires_at, channel, created_at, created_by)
                        values ($1, $2, $3, $4, $5, $6, $7, 'careers_page', now(), $8)
                        """, Ct, Guid.CreateVersion7(), candidate, kind, action, version, clock.UtcNow.AddDays(-days), kind == "talent_pool" && action == "given" ? clock.UtcNow.AddDays(300) : DBNull.Value, by);
                }

                return Results.Ok(new { loan, loanNo = "LN-" + mark, candidate = "Kiran " + mark, bank = "Harbour Bank " + mark, iban, number });
            }
            catch (Exception ex)
            {
                return Results.Problem(ex.ToString());
            }
        });
        // S1.89b: how many contact rows a person still has (the proof that an erasure did what the page says).
        app.MapGet("/privacy/contacts", async (Guid person) =>
        {
            await using var c = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
            return Results.Ok(new { count = await new NpgsqlCommand("select count(*) from hrm.person_contacts where person_id = $1", c) { Parameters = { new NpgsqlParameter { Value = person } } }.ExecuteScalarAsync(Ct) });
        });

        // S1.38c: a pay group, an open pay period and a regular run of it already calculated (no employees: the stages, not the arithmetic, are on show; the arithmetic is
        // proved by the integration tests of S1.35 and S1.38). With `foreign` (S1.75b) the group pays in PKR, one of its people has pay agreed in USD, and the company's rate list
        // holds one made-up TEST rate. With `kind` (S1.82b) the run is of that kind. Answers the ids the browser tests open.
        app.MapPost("/payroll/seed", async (bool? foreign, string? kind) =>
        {
            try
            {
                await using var c = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
                var catalog = Erp.IntegrationTests.Infrastructure.MigratedDatabases.Catalog;
                var company = (Guid)(await new NpgsqlCommand("select id from org.companies where lower(code) = lower($1)", c) { Parameters = { new NpgsqlParameter { Value = code } } }.ExecuteScalarAsync(Ct))!;
                var zone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");
                var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.UtcNow, zone).DateTime);
                var start = new DateOnly(today.Year, today.Month, 1);
                await using var tx = await c.BeginTransactionAsync(Ct);
                var factory = new Erp.IntegrationTests.Infrastructure.RowFactory(c, tx, catalog, NextSeedBase(), company);
                async Task<IReadOnlyDictionary<string, object?>> Row(string table, params (string Column, object? Value)[] values) =>
                    await factory.InsertAsync(catalog.Tables.Single(t => t.Database == "tenant" && t.FullName == table), values.ToDictionary(v => v.Column, v => v.Value, StringComparer.Ordinal), Ct);
                var group = foreign == true
                    ? (Guid)(await Row("hrm.pay_groups", ("company_id", company), ("frequency", "monthly"), ("is_active", true), ("currency_code", "PKR")))["id"]!
                    : (Guid)(await Row("hrm.pay_groups", ("company_id", company), ("frequency", "monthly"), ("is_active", true)))["id"]!;
                if (foreign == true)
                {
                    var branch = (Guid)(await new NpgsqlCommand("select id from org.branches where company_id = $1 order by created_at, id limit 1", c) { Parameters = { new NpgsqlParameter { Value = company } } }.ExecuteScalarAsync(Ct))!;
                    var unit = (Guid)(await Row("org.org_units"))["id"]!;
                    var joined = start.AddDays(-200);
                    var employment = (Guid)(await Row("hrm.employments", ("company_id", company), ("user_ref", null), ("status", "active"), ("employee_type", "permanent"), ("is_primary", true),
                        ("joining_date", joined), ("service_start_date", joined), ("separation_date", null), ("previous_employment_id", null)))["id"]!;
                    var change = (Guid)(await Row("hrm.employment_events", ("company_id", company), ("employment_id", employment)))["id"]!;
                    await Row("hrm.employment_assignments", ("company_id", company), ("employment_id", employment), ("event_id", change), ("org_unit_id", unit), ("branch_id", branch),
                        ("valid_from", joined), ("valid_to", null), ("location_id", null), ("manager_employment_id", null), ("pay_group_id", group));
                    await Row("hrm.compensation_assignments", ("company_id", company), ("employment_id", employment), ("event_id", change), ("increment_proposal_id", null), ("currency_code", "USD"),
                        ("valid_from", joined), ("valid_to", null));
                    foreach (var currency in new[] { "PKR", "USD" })
                    {
                        await using var add = new NpgsqlCommand("""
                            insert into ref.currencies select (jsonb_populate_record(null::ref.currencies, to_jsonb(x) || jsonb_build_object('id', $1, 'code', $2))).*
                            from (select * from ref.currencies where is_active order by code limit 1) x where not exists (select 1 from ref.currencies where code = $2)
                            """, c, tx) { Parameters = { new NpgsqlParameter { Value = Guid.CreateVersion7() }, new NpgsqlParameter { Value = currency } } };
                        await add.ExecuteNonQueryAsync(Ct);
                    }

                    var type = (Guid)(await Row("ref.exchange_rate_types"))["id"]!;
                    await Row("ref.exchange_rates", ("rate_type_id", type), ("from_currency", "USD"), ("to_currency", "PKR"), ("rate_date", today.AddDays(-1)), ("rate", 278.45m), ("source", "manual"));
                }

                var period = (Guid)(await Row("hrm.pay_periods", ("company_id", company), ("pay_group_id", group), ("status", "open"), ("start_date", start), ("end_date", start.AddMonths(1).AddDays(-1)),
                    ("cut_off_date", start.AddMonths(1).AddDays(-1)), ("payment_date", start.AddMonths(1).AddDays(-1))))["id"]!;
                var run = (Guid)(await Row("hrm.pay_runs", ("company_id", company), ("pay_group_id", group), ("pay_period_id", period), ("kind", kind ?? "regular"), ("status", "calculated"),
                    ("employee_count", 0), ("total_gross", 0m), ("total_net", 0m), ("total_employer", 0m)))["id"]!;
                await tx.CommitAsync(Ct);
                return Results.Ok(new { company, group, period, run });
            }
            catch (Exception ex)
            {
                return Results.Problem(ex.ToString());
            }
        });

        // S1.86: a monthly pay group with this month's open period and one employee in it, so the browser scenario can set up the salary itself; and one pass of the real worker over what the
        // screens queued (the browser host runs no worker), with every schedule off for its time so nothing else starts. Answers what the scenario looks for on the screens.
        app.MapPost("/salary/seed", async () =>
        {
            try
            {
                await using var c = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
                var catalog = Erp.IntegrationTests.Infrastructure.MigratedDatabases.Catalog;
                var company = (Guid)(await new NpgsqlCommand("select id from org.companies where lower(code) = lower($1)", c) { Parameters = { new NpgsqlParameter { Value = code } } }.ExecuteScalarAsync(Ct))!;
                var branch = (Guid)(await new NpgsqlCommand("select id from org.branches where company_id = $1 order by created_at, id limit 1", c) { Parameters = { new NpgsqlParameter { Value = company } } }.ExecuteScalarAsync(Ct))!;
                var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi")).DateTime);
                var start = new DateOnly(today.Year, today.Month, 1).AddMonths(-1); // last month: a run is calculated only after the period's cut-off date
                var end = start.AddMonths(1).AddDays(-1);
                var joined = start.AddMonths(-6);
                var mark = Guid.NewGuid().ToString("N")[..6];
                await using var tx = await c.BeginTransactionAsync(Ct);
                var factory = new Erp.IntegrationTests.Infrastructure.RowFactory(c, tx, catalog, NextSeedBase(), company);
                async Task<Guid> Row(string table, params (string Column, object? Value)[] values) =>
                    (Guid)(await factory.InsertAsync(catalog.Tables.Single(t => t.Database == "tenant" && t.FullName == table), values.ToDictionary(v => v.Column, v => v.Value, StringComparer.Ordinal), Ct))["id"]!;
                var group = await Row("hrm.pay_groups", ("company_id", company), ("code", "PG" + mark.ToUpperInvariant()), ("frequency", "monthly"), ("is_active", true), ("currency_code", "PKR"), ("rounding_mode", "half_even"));
                var payPeriod = await Row("hrm.pay_periods", ("company_id", company), ("pay_group_id", group), ("status", "open"), ("start_date", start), ("end_date", end), ("cut_off_date", end), ("payment_date", end));
                var unit = await Row("org.org_units");
                var person = await Row("hrm.persons", ("first_name", "Zara" + mark), ("middle_name", null), ("last_name", "Paid"), ("merged_into_person_id", null), ("anonymised_at", null));
                var employment = await Row("hrm.employments", ("company_id", company), ("person_id", person), ("user_ref", null), ("status", "active"), ("employee_type", "permanent"), ("is_primary", true),
                    ("joining_date", joined), ("service_start_date", joined), ("separation_date", null), ("previous_employment_id", null));
                var change = await Row("hrm.employment_events", ("company_id", company), ("employment_id", employment));
                await Row("hrm.employment_assignments", ("company_id", company), ("employment_id", employment), ("event_id", change), ("org_unit_id", unit), ("branch_id", branch),
                    ("valid_from", joined), ("valid_to", null), ("location_id", null), ("manager_employment_id", null), ("pay_group_id", group));
                var month = await Row("hrm.attendance_periods", ("company_id", company), ("pay_group_id", group), ("pay_period_id", payPeriod), ("period_start", start), ("period_end", end), ("status", "open"));
                await using (var days = new NpgsqlCommand("""
                    insert into hrm.attendance_days (id, company_id, employment_id, work_date, day_type, result, worked_minutes, late_minutes, early_minutes, overtime_minutes, explanation, period_id, processed_at,
                                                     created_at, created_by, updated_at, updated_by)
                    select gen_random_uuid(), $1, $2, d::date, 'working', 'present', 480, 0, 0, 0, '{}'::jsonb, $7, $5, $5, $6, $5, $6 from generate_series($3::date, $4::date, interval '1 day') d
                    """, c, tx) // every day of the month is worked and processed: the calculation locks the attendance
                { Parameters = { new() { Value = company }, new() { Value = employment }, new() { Value = start }, new() { Value = end }, new() { Value = clock.UtcNow }, new() { Value = BaselineSeed.SystemUserId }, new() { Value = month } } })
                {
                    await days.ExecuteNonQueryAsync(Ct);
                }

                await tx.CommitAsync(Ct);
                return Results.Ok(new { employment, name = "Zara" + mark, group = "PG" + mark.ToUpperInvariant(), start, today });
            }
            catch (Exception ex)
            {
                return Results.Problem(ex.ToString());
            }
        });
        // G24 (R-3861): the person has left and keeps the limited sign-in for that many days (the job of the exit does it in LeaverAccessTests).
        app.MapPost("/leaver/limit", async (LeaverLimitBody body) =>
        {
            var last = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi")).DateTime).AddDays(body.Days);
            await using var c = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
            await using var command = new NpgsqlCommand("update iam.users set access_limit = 'leaver', access_valid_to = $2 where id = $1", c) { Parameters = { new() { Value = await UserIdAsync(code, body.Username) }, new() { Value = last } } };
            await command.ExecuteNonQueryAsync(Ct);
            return Results.Ok(new { last = last.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) });
        });
        // G23: a locked run of last month whose bank file was downloaded and whose reply came for two of three people: one paid, one refused, one still waiting. Written as rows with the database's
        // rules off (the arithmetic and the rules are proved by PaymentTests and PaymentAgainTests); what the scenario does from here on goes through the pages and the real server.
        app.MapPost("/payments/seed", async () =>
        {
            try
            {
                await using var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(fx.AdminConnectionString) { Database = TenantLogins.DatabaseName(code) }.ConnectionString); // the server's administrator: the database's rules are off for these rows
                await c.OpenAsync(Ct);
                var catalog = Erp.IntegrationTests.Infrastructure.MigratedDatabases.Catalog;
                var company = (Guid)(await new NpgsqlCommand("select id from org.companies where lower(code) = lower($1)", c) { Parameters = { new NpgsqlParameter { Value = code } } }.ExecuteScalarAsync(Ct))!;
                var now = clock.UtcNow;
                var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi")).DateTime);
                var start = new DateOnly(today.Year, today.Month, 1).AddMonths(-1);
                var end = start.AddMonths(1).AddDays(-1);
                var mark = Guid.NewGuid().ToString("N")[..5].ToUpperInvariant();
                await using var tx = await c.BeginTransactionAsync(Ct);
                await using (var off = new NpgsqlCommand("set local session_replication_role = replica", c, tx))
                {
                    await off.ExecuteNonQueryAsync(Ct);
                }

                var factory = new Erp.IntegrationTests.Infrastructure.RowFactory(c, tx, catalog, NextSeedBase(), company);
                async Task<Guid> Row(string table, params (string Column, object? Value)[] values) =>
                    (Guid)(await factory.InsertAsync(catalog.Tables.Single(t => t.Database == "tenant" && t.FullName == table), values.ToDictionary(v => v.Column, v => v.Value, StringComparer.Ordinal), Ct))["id"]!;
                var currency = (string)(await new NpgsqlCommand("select base_currency_code::text from org.companies where id = $1", c, tx) { Parameters = { new NpgsqlParameter { Value = company } } }.ExecuteScalarAsync(Ct))!;
                var group = await Row("hrm.pay_groups", ("company_id", company), ("code", "PAY" + mark), ("frequency", "monthly"), ("is_active", true));
                var period = await Row("hrm.pay_periods", ("company_id", company), ("pay_group_id", group), ("status", "open"), ("start_date", start), ("end_date", end), ("cut_off_date", end), ("payment_date", end));
                var run = await Row("hrm.pay_runs", ("company_id", company), ("pay_group_id", group), ("pay_period_id", period), ("kind", "regular"), ("status", "locked"), ("run_no", "PAY-" + mark), ("currency_code", currency),
                    ("employee_count", 3), ("total_gross", 120_000m), ("total_net", 120_000m), ("total_employer", 0m), ("stage_log", System.Text.Json.JsonDocument.Parse("[]")));
                var bank = await Row("ref.banks");
                var companyAccount = await Row("org.company_bank_accounts", ("company_id", company), ("account_title", "Salaries"), ("currency_code", currency));
                var batchNo = $"PAY-{mark}-B1";
                var template = (Guid)(await new NpgsqlCommand("select id from doc.templates where code = 'bank_file_example_csv' and company_id is null", c, tx).ExecuteScalarAsync(Ct))!;
                var batch = await Row("hrm.payment_batches", ("company_id", company), ("pay_run_id", run), ("company_bank_account_id", companyAccount), ("payment_mode", "bank_transfer"), ("template_id", template), ("file_id", null),
                    ("total_amount", 120_000m), ("line_count", 3), ("value_date", end), ("currency_code", currency), ("batch_no", batchNo), ("batch_kind", "regular"), ("status", "partially_paid"), ("validation", null),
                    ("downloaded_at", now), ("downloaded_by", BaselineSeed.SystemUserId), ("cancelled_at", null), ("cancel_reason", null), ("confirmations", null));
                var numbers = new List<string>();
                foreach (var (no, status, amount) in new[] { (1, "paid", 50_000m), (2, "failed", 40_000m), (3, "pending", 30_000m) })
                {
                    var employeeNo = $"P{mark}{no}";
                    numbers.Add(employeeNo);
                    var person = await Row("hrm.persons", ("merged_into_person_id", null), ("anonymised_at", null));
                    var employment = await Row("hrm.employments", ("company_id", company), ("person_id", person), ("user_ref", null), ("status", "active"), ("employee_no", employeeNo), ("employee_type", "permanent"), ("is_primary", true),
                        ("joining_date", start.AddMonths(-6)), ("service_start_date", start.AddMonths(-6)), ("separation_date", null), ("previous_employment_id", null));
                    var account = await Row("hrm.employee_bank_accounts", ("company_id", company), ("employment_id", employment), ("payment_mode", "bank_transfer"), ("bank_id", bank), ("account_title", "Account " + employeeNo),
                        ("split_kind", "remainder"), ("split_value", null), ("priority", 1), ("valid_from", start.AddMonths(-6)), ("valid_to", null), ("iban", null), ("iban_hmac", null), ("account_number", null), ("account_number_hmac", null));
                    await Row("hrm.pay_run_employees", ("company_id", company), ("pay_run_id", run), ("employment_id", employment), ("status", "calculated"), ("hold_id", null));
                    var result = await Row("hrm.pay_results", ("company_id", company), ("pay_run_id", run), ("pay_period_id", period), ("employment_id", employment), ("net", amount), ("currency_code", currency));
                    await Row("hrm.payment_lines", ("company_id", company), ("batch_id", batch), ("batch_status", "generated"), ("result_id", result), ("source_run_id", run), ("bank_account_id", account), ("cheque_no", null),
                        ("iban", null), ("iban_hmac", null), ("account_number", null), ("account_title", "Account " + employeeNo), ("bank_id", bank), ("amount", amount), ("bank_reference", status == "paid" ? "BK-1" : null),
                        ("failure_reason", status == "failed" ? "Account closed" : null), ("reissued_in_line_id", null), ("line_no", no), ("payment_reference", $"{batchNo}/{no:0000}"), ("payment_mode", "bank_transfer"),
                        ("status", status), ("status_at", status == "pending" ? null : now), ("status_by", null), ("value_date", status == "paid" ? today : null), ("split_note", "remainder"));
                }

                await tx.CommitAsync(Ct);
                return Results.Ok(new { run, batch, batchNo, numbers, today });
            }
            catch (Exception ex)
            {
                return Results.Problem(ex.ToString());
            }
        });
        app.MapPost("/worker/pass", async () =>
        {
            try
            {
                await using var c = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
                var enabled = (string[])(await new NpgsqlCommand("select coalesce(array_agg(code), '{}') from job.definitions where is_enabled", c).ExecuteScalarAsync(Ct))!;
                await using var jobs = await Erp.IntegrationTests.Jobs.JobRig.ForExistingAsync(fx, code, clock, Ct);
                await jobs.RunUntilIdleAsync(jobs.Worker(extra: s =>
                {
                    // S1.86b: the same files as the API host and a printing browser, so a pass also checks an uploaded file and makes payslips.
                    DocumentTestServices.Register(s, _files);
                    s.RemoveAll<PdfRendererOptions>();
                    s.AddSingleton(new PdfRendererOptions(null, NoSandbox: true, TimeoutSeconds: 90, Parallel: 2));
                }), Ct);
                await TenancyFixture.ExecAsync(c, "update job.definitions set is_enabled = true where code = any($1)", Ct, (object)enabled);
                return Results.NoContent();
            }
            catch (Exception ex)
            {
                return Results.Problem(ex.ToString());
            }
        });

        // S1.33a: leave for the named person, who is the line manager of four reports (and an employee without a manager of their own). Everything goes through the
        // real HR API as an HR administrator (leave types with design-token colours, leave and shift policies, grants, requests applied on behalf of the reports, a decision
        // by the manager), except the people and the holiday calendar, which are rows. Next week: two reports on approved leave on Tuesday and Wednesday, one report waiting
        // for the named person's decision (the approval card), the person's own waiting request; Thursday is a public holiday. Answers the ids the browser tests look for.
        app.MapPost("/leave/seed", async (LeaveSeedBody body) =>
        {
            try
            {
                var user = await UserIdAsync(code, body.Username);
                var zone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");
                var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.UtcNow, zone).DateTime);
                var monday = today.AddDays(8 - (int)today.DayOfWeek + (today.DayOfWeek == DayOfWeek.Sunday ? -7 : 0)); // the Monday after this week
                while (monday.DayOfWeek != DayOfWeek.Monday)
                {
                    monday = monday.AddDays(1);
                }

                if (monday.AddDays(6).Year != monday.Year)
                {
                    monday = new DateOnly(monday.Year + 1, 1, 12);
                    while (monday.DayOfWeek != DayOfWeek.Monday)
                    {
                        monday = monday.AddDays(1);
                    }
                }

                await using var c = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
                var catalog = Erp.IntegrationTests.Infrastructure.MigratedDatabases.Catalog;
                var company = (Guid)(await new NpgsqlCommand("select id from org.companies where lower(code) = lower($1)", c) { Parameters = { new NpgsqlParameter { Value = code } } }.ExecuteScalarAsync(Ct))!;
                var branch = (Guid)(await new NpgsqlCommand("select id from org.branches where company_id = $1 order by created_at, id limit 1", c) { Parameters = { new NpgsqlParameter { Value = company } } }.ExecuteScalarAsync(Ct))!;
                var hr = Guid.CreateVersion7(clock.UtcNow);
                await IdentityHarness.ExecAsync(c, """
                    insert into iam.users (id, username, email, display_name, language, time_zone, is_system, status, created_at, created_by, updated_at, updated_by)
                    values ($1, $4, $5, 'Leave HR', 'en', 'Asia/Karachi', false, 'active', $2, $3, $2, $3)
                    """, Ct, hr, clock.UtcNow, BaselineSeed.SystemUserId, "leave.hr." + hr.ToString("N")[^8..], "leave.hr." + hr.ToString("N")[^8..] + "@example.test");
                await IdentityHarness.ExecAsync(c, """
                    insert into iam.user_roles (id, user_id, role_id, company_id, reason, valid_from, created_at, created_by, updated_at, updated_by)
                    select $1, $2, r.id, null, 'browser test leave seed', $3, now(), $4, now(), $4 from iam.roles r where r.code = 'hr_admin' and not r.is_deleted
                    """, Ct, Guid.CreateVersion7(), hr, today.AddDays(-1), BaselineSeed.SystemUserId);

                var joined = today.AddDays(-400);
                await using var tx = await c.BeginTransactionAsync(Ct);
                var factory = new Erp.IntegrationTests.Infrastructure.RowFactory(c, tx, catalog, NextSeedBase(), company);
                async Task<IReadOnlyDictionary<string, object?>> Row(string table, params (string Column, object? Value)[] values) =>
                    await factory.InsertAsync(catalog.Tables.Single(t => t.Database == "tenant" && t.FullName == table), values.ToDictionary(v => v.Column, v => v.Value, StringComparer.Ordinal), Ct);
                var unit = (Guid)(await Row("org.org_units"))["id"]!;
                async Task<Guid> Hire(Guid? account, Guid? manager)
                {
                    var employment = (Guid)(await Row("hrm.employments", ("company_id", company), ("user_ref", account), ("status", "active"), ("employee_type", "permanent"), ("is_primary", true),
                        ("joining_date", joined), ("service_start_date", joined), ("separation_date", null), ("previous_employment_id", null)))["id"]!;
                    var change = (Guid)(await Row("hrm.employment_events", ("company_id", company), ("employment_id", employment)))["id"]!;
                    await Row("hrm.employment_assignments", ("company_id", company), ("employment_id", employment), ("event_id", change), ("org_unit_id", unit), ("branch_id", branch),
                        ("valid_from", joined), ("valid_to", null), ("location_id", null), ("manager_employment_id", manager), ("pay_group_id", null));
                    return employment;
                }

                var me = await Hire(user, null);
                var reports = new List<Guid>();
                for (var i = 0; i < 4; i++)
                {
                    reports.Add(await Hire(null, me));
                }

                var calendar = (Guid)(await Row("ref.calendars"))["id"]!;
                await Row("ref.holidays", ("calendar_id", calendar), ("holiday_date", monday.AddDays(3)), ("kind", "public"), ("is_tentative", false));
                await new NpgsqlCommand("update org.companies set holiday_calendar_id = $2 where id = $1", c, tx) { Parameters = { new NpgsqlParameter { Value = company }, new NpgsqlParameter { Value = calendar } } }.ExecuteNonQueryAsync(Ct);
                await tx.CommitAsync(Ct);

                using var admin = ApiClient(apiUrl, host, fx.Token(code, user: hr));
                async Task<System.Text.Json.JsonElement> Send(HttpClient client, HttpMethod method, string url, object? payload = null)
                {
                    using var request = new HttpRequestMessage(method, url) { Content = payload is null ? null : JsonContent.Create(payload) };
                    using var response = await client.SendAsync(request, Ct);
                    var text = await response.Content.ReadAsStringAsync(Ct);
                    if (!response.IsSuccessStatusCode)
                    {
                        throw new InvalidOperationException($"{method} {url} {(int)response.StatusCode} {text}");
                    }

                    return text.Length == 0 ? default : System.Text.Json.JsonDocument.Parse(text).RootElement.Clone();
                }

                // A second seed on the same server (another browser test needs its own team) finds the leave types and policies of the first and adds only its people, grants and requests.
                var existing = (await new NpgsqlCommand("select count(*) from hrm.leave_types where company_id = $1 and lower(code) in ('annual', 'sick')", c) { Parameters = { new NpgsqlParameter { Value = company } } }.ExecuteScalarAsync(Ct)) is long n && n == 2;
                async Task<Guid> Type(string typeCode, string en, string ur, string colour, bool document, string unitKind = "day")
                {
                    if (existing)
                    {
                        return (Guid)(await new NpgsqlCommand("select id from hrm.leave_types where company_id = $1 and lower(code) = lower($2)", c) { Parameters = { new NpgsqlParameter { Value = company }, new NpgsqlParameter { Value = typeCode } } }.ExecuteScalarAsync(Ct))!;
                    }

                    return (await Send(admin, HttpMethod.Post, "/api/hrm/leave-types", new
                    {
                        companyId = company, code = typeCode, nameI18n = new { en, ur }, isPaid = true, counting = "working_days", unit = unitKind, requiresDocument = document,
                        isCompOff = false, isUnpaidDeduction = false, colorToken = colour,
                    })).GetProperty("id").GetGuid();
                }

                var annual = await Type("ANNUAL", "Annual leave", "سالانہ رخصت", "info", false, "half_day");
                var sick = await Type("SICK", "Sick leave", "بیماری کی رخصت", "warning", true, "half_day");
                var from = today.AddYears(-3);
                string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                var leaveParameters = new { types = new object[] { new { leaveType = "ANNUAL", entitlement = new { model = "manual" } }, new { leaveType = "SICK", entitlement = new { model = "manual" } } } };
                async Task Policy(string type, object parameters)
                {
                    var created = await Send(admin, HttpMethod.Post, "/api/hrm/policies", new { companyId = company, policyType = type, code = "E2E" + type.ToUpperInvariant(), name = new { en = "Policy " + type, ur = "پالیسی " + type }, parameters });
                    var draft = created.GetProperty("versions")[0];
                    await Send(admin, HttpMethod.Post, $"/api/hrm/policy-versions/{draft.GetProperty("id").GetGuid()}/activate", new { effectiveFrom = Iso(from), rowVersion = draft.GetProperty("rowVersion").GetInt64() });
                    var latest = await Send(admin, HttpMethod.Get, $"/api/hrm/policy-assignment-sets?companyId={company}&policyType={type}");
                    await Send(admin, HttpMethod.Post, "/api/hrm/policy-assignment-sets/activate", new
                    {
                        companyId = company, policyType = type, effectiveFrom = Iso(from), basedOn = latest.GetProperty("latestFrom").ValueKind == System.Text.Json.JsonValueKind.Null ? null : latest.GetProperty("latestFrom").GetString(),
                        assignments = new[] { new { policyId = created.GetProperty("id").GetGuid(), precedence = 1, rule = new { conditions = new object[] { new { attribute = "employee_type", @operator = "in", values = new[] { "permanent" } } } } } },
                    });
                }

                if (!existing)
                {
                    await Policy("leave", leaveParameters);
                    await Policy("shift", new { weeklyOffKind = "fixed", offDays = new[] { 6, 7 } });
                }

                // A grant in the leave year the screens open on (the one in force today) and in the leave year of the seeded week. From the last days of December the week is in
                // the next year (see above), and the ledger's "current leave year" would otherwise be empty.
                var grantYears = new[] { today.Year, monday.Year }.Distinct().ToArray();
                foreach (var employment in reports.Append(me))
                {
                    foreach (var type in new[] { annual, sick })
                    {
                        foreach (var grantYear in grantYears)
                        {
                            await Send(admin, HttpMethod.Post, $"/api/hrm/employments/{employment}/leave-ledger", new { leaveTypeId = type, kind = "grant", quantity = 12m, entryDate = Iso(new DateOnly(grantYear, 1, 1)), reason = "Seeded for the browser tests" });
                        }
                    }
                }

                using var manager = ApiClient(apiUrl, host, fx.Token(code, user: user));
                async Task<Guid> Ask(Guid employment, DateOnly start, DateOnly end, string reason) =>
                    (await Send(admin, HttpMethod.Post, "/api/hrm/leave-requests", new { employmentId = employment, leaveTypeId = annual, startDate = Iso(start), endDate = Iso(end), reason })).GetProperty("id").GetGuid();
                async Task Approve(Guid request)
                {
                    await using var read = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
                    var task = await TenancyFixture.ScalarTextAsync(read, """
                        select t.id::text from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id
                        where i.document_id = $1 and t.status = 'pending' order by t.created_at desc limit 1
                        """, Ct, request);
                    await Send(manager, HttpMethod.Post, $"/api/wf/tasks/{task}/approve", new { comment = "Seeded approval" });
                }

                var first = await Ask(reports[0], monday.AddDays(1), monday.AddDays(2), "Seeded: approved");
                await Approve(first);
                var second = await Ask(reports[1], monday.AddDays(1), monday.AddDays(1), "Seeded: approved");
                await Approve(second);
                var waiting = await Ask(reports[2], monday.AddDays(1), monday.AddDays(2), "Seeded: waiting for the manager");
                return Results.Ok(new { company, unit, me, reports, annual, sick, waiting, monday = Iso(monday) });
            }
            catch (Exception ex)
            {
                return Results.Text(ex.ToString(), statusCode: 500); // the seeding says why it failed (test machinery)
            }
        });

        // Facts the browser cannot see: live sessions and trusts of a person.
        app.MapGet("/facts", async (string username) =>
        {
            await using var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
            await using var command = new NpgsqlCommand("""
                select (select count(*) from iam.sessions s where s.user_id = u.id and s.revoked_at is null),
                       (select count(*) from iam.sessions s where s.user_id = u.id and s.revoked_reason = 'refresh_reuse'),
                       (select count(*) from iam.trusted_devices d where d.user_id = u.id and d.revoked_at is null)
                from iam.users u where lower(u.username) = lower($1)
                """, owner);
            command.Parameters.Add(new NpgsqlParameter { Value = username });
            await using var reader = await command.ExecuteReaderAsync(Ct);
            await reader.ReadAsync(Ct);
            return Results.Ok(new { liveSessions = reader.GetInt64(0), reusedSessions = reader.GetInt64(1), trustedDevices = reader.GetInt64(2) });
        });

        await app.StartAsync(Ct);
        return app;
    }

    private async Task<Guid> UserIdAsync(string code, string username)
    {
        await using var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
        return Guid.Parse((await TenancyFixture.ScalarTextAsync(owner, "select id::text from iam.users where lower(username) = lower($1)", Ct, username))
            ?? throw new InvalidOperationException("no user " + username));
    }

    private static HttpClient ApiClient(Uri apiUrl, string host, string token)
    {
#pragma warning disable CA2000, CA5400 // test client of the test server's self-signed certificate
        var handler = new HttpClientHandler { ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator };
#pragma warning restore CA2000, CA5400
        var client = new HttpClient(handler, disposeHandler: true) { BaseAddress = apiUrl };
        client.DefaultRequestHeaders.Host = $"{host}:{apiUrl.Port}";
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<int> RunPlaywrightAsync(string appFolder, Dictionary<string, string> environment)
    {
        // E2E_GREP runs only the matching scenarios (local debugging); CI runs them all.
        var grep = Environment.GetEnvironmentVariable("E2E_GREP");
        // E2E_FILES runs only the named spec files (space separated, for example "users settings"): the CI shards of R-318. Names are plain words, never paths.
        var files = (Environment.GetEnvironmentVariable("E2E_FILES") ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var file in files)
        {
            Assert.Matches("^[a-z0-9-]+$", file);
        }

        var selection = string.Concat(files.Select(f => $" e2e/{f}.spec.ts"));
        var start = new ProcessStartInfo("pnpm", "exec playwright test" + selection + (grep is { Length: > 0 } ? $" --grep \"{grep.Replace("\"", string.Empty, StringComparison.Ordinal)}\"" : string.Empty))
        {
            WorkingDirectory = appFolder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var (key, value) in environment)
        {
            start.Environment[key] = value;
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("could not start pnpm");
        var output = process.StandardOutput.ReadToEndAsync(Ct);
        var errors = process.StandardError.ReadToEndAsync(Ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(40)); // R-318: was 20; the suite took 18m31 on main at 07:26, 20m23 at 11:06; split into shards (follow-up)
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        TestContext.Current.SendDiagnosticMessage(await output);
        TestContext.Current.SendDiagnosticMessage(await errors);
        Console.WriteLine(await output);
        Console.Error.WriteLine(await errors);
        return process.ExitCode;
    }

    private static X509Certificate2 SelfSigned(string host)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + host, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false)); // server authentication
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, critical: true));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(host);
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null);
    }

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Erp.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }

    private sealed record Advance(long Milliseconds);

    private sealed record PdfBody(string Pdf);

    private sealed record SettingBody(string Key, string Json);

    private sealed record PlatformInviteBody(string Role, string? DisplayName);

    private sealed record UserBody(string? DisplayName, string? Language);

    private sealed record RoleBody(string Username, string[] Permissions, string[]? Companies, bool RemoveBaseline, string? BaselineRole = null);

    private sealed record CompanyBody(string Code, string En, string Ur);

    private sealed record ClaimsBody(string Claims);

    private sealed record LicenceBody(bool SetEnd, int? DaysAfterEnd, string[]? Features, int? CompaniesLimit, int? UsersLimit = null, string[]? Addons = null);

    private sealed record NotificationsBody(string Username, NotificationBody[] Items);

    private sealed record NotificationBody(string EventCode, string Title, string Body, string? Link, string Group);

    private sealed record BranchesBody(string? Company, string Prefix, int Count);

    private sealed record OrgStructureBody(string Prefix, int Extra = 0);

    private sealed record LabelBody(string Key, string Language, string? Text);

    private sealed record FieldPolicyBody(string Username, string Resource, string Field, string Access);

    private sealed record AttendanceSeedBody(string Username);

    private sealed record LeaveSeedBody(string Username);

    private sealed record PeopleSeedBody(string Username);

    private sealed record ReviewSeedBody(string Manager, string Employee);

    private sealed record LeaverLimitBody(string Username, int Days);

    private sealed record CasesSeedBody(string Opener, string[] Usernames);

    private sealed record RouteBody(string DocumentType, string Approver, bool Bulk);

    private sealed record StartBody(string DocumentType, string Requester, string Amount);

    private sealed record DelegationBody(string From, string To);

    private sealed record HeldSettingBody(int Value, string Reason);
}
