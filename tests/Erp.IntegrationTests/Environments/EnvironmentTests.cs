using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Hrm.Infrastructure.Generated;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Environments;
using Erp.Kernel.Infrastructure.ControlPlane.Masking;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Documents;
using Erp.Kernel.Infrastructure.Generated;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.IntegrationTests.Environments;

/// <summary>
/// UAT and sandbox copies (slice S1.63b, Build items 6, 7 and 11; FR-KRN-TEN-05): a copy is a separate, masked database with its own host, logins and keys;
/// the masked copy holds none of a seeded set of real-looking identifiers (the whole database and the file store are searched); production is unchanged.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "FR-KRN-TEN-05")]
public sealed class EnvironmentTests(TenancyFixture fx)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A word no fake list holds, so a hit can only be the original.</summary>
    private static string Marker(string kind) => "Zq" + kind + Guid.NewGuid().ToString("N")[..8];

    internal static EnvironmentService Service(TenancyFixture fx, AccessHarness h, string? backupFolder = null) =>
        new(fx.ConsoleOptions, fx.Secrets, fx.Clock, fx.Migrations, [.. KernelAuditCatalog.All, .. HrmAuditCatalog.All], new LocalFolderFileStore(h.FilesRoot),
            backupFolder ?? Directory.CreateTempSubdirectory("erp-env-").FullName, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), Environment.GetEnvironmentVariable("ERP_PG_BIN"));

    internal static async Task LicenseAsync(TenancyFixture fx, string code) =>
        await fx.SetClaimAsync(code, "addons", new JsonArray("platform.environments"), Ct);

    /// <summary>
    /// S1.76c (R-1815): the masking reads whole tables, and the driver gives up on a statement after 30 seconds unless told otherwise; at 10,000 employees the scan took longer and no copy could be
    /// made. The statement limit asked for reaches the connection, and every other administrator connection keeps the driver's.
    /// </summary>
    [Fact]
    public async Task FR_KRN_TEN_05_S176c_the_masking_connection_takes_its_own_statement_limit_and_the_others_keep_the_drivers()
    {
        ClusterInfo cluster;
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            cluster = await TenantProvisioner.ReadClusterAsync(cp, null, await AccessHarness.ScalarAsync<string>(cp, "select name from cp.db_clusters order by created_at limit 1", Ct), Ct);
        }

        var admin = new ClusterAdministrator(fx.Secrets);
        await using var masking = await admin.OpenCustomerAsync(cluster, TenantLogins.DatabaseName(fx.CodeA), "tenant/" + fx.CodeA, Ct, MaskingEngine.StatementSeconds);
        await using var other = await admin.OpenServerAsync(cluster, Ct);
        Assert.Equal(3_600, masking.CommandTimeout);
        Assert.Equal(new NpgsqlConnection().CommandTimeout, other.CommandTimeout);

        // The engine itself refuses a connection without the limit, so every test that makes a real copy fails when the service stops asking for it (review S1.76c M2).
        var inputs = new MaskingInputs([], [], [], null!, null!, [], null!, "none");
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => new MaskingEngine(new byte[32]).RunAsync(other, inputs, Ct));
        Assert.Contains("3600 seconds", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>A person with every kind of personal value, made through the HR API, and the values it was given.</summary>
    internal static async Task<(Guid Person, IReadOnlyList<string> Secrets)> SeedPersonAsync(AccessHarness h, Guid hr)
    {
        var first = Marker("first");
        var last = Marker("last");
        var relative = Marker("relative");
        var email = (Marker("mail") + "@corp-example.test").ToLowerInvariant();
        var cnic = string.Concat(Enumerable.Range(0, 13).Select(_ => (char)('0' + Random.Shared.Next(10))));
        var phone = "0333-" + Random.Shared.Next(1_000_000, 9_999_999).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var answer = await h.PostAsync(hr, "/api/hrm/persons", new
        {
            firstName = first, lastName = last, gender = "female", dateOfBirth = "1984-03-07", nationalityCode = "PK",
            identifiers = new[] { new { kind = "cnic", countryCode = "PK", value = cnic } },
            contacts = new object[] { new { kind = "mobile", value = phone, isPrimary = true }, new { kind = "email_personal", value = email, isPrimary = false } },
            addresses = new[] { new { kind = "permanent", address = new { line1 = Marker("street"), city = "Lahore" }, validFrom = "2015-01-01" } },
            relations = new object[] { new { relation = "spouse", fullName = relative + " " + last, isDependent = false } },
        }, Ct);
        Assert.True(answer.Status == HttpStatusCode.Created, answer.Body);
        var person = answer.Json.GetProperty("id").GetGuid();
        return (person, [first, last, relative, email, cnic, $"{cnic[..5]}-{cnic[5..12]}-{cnic[12..]}", phone]);
    }

    /// <summary>
    /// Review H1 (R-759): people's values kept outside classed columns: a custom field of the person, an approval route's values and history (a self-service change
    /// writes "phone: …" there), a held change's payload. Returns the seeded values.
    /// </summary>
    internal static async Task<IReadOnlyList<string>> SeedUnclassedAsync(AccessHarness h, Guid person, Guid company, Guid requester)
    {
        var custom = Marker("passport");
        var routePhone = "0321-" + Random.Shared.Next(1_000_000, 9_999_999).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var routeReason = Marker("reason");
        var held = Marker("title");
        var system = Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId;
        await using var owner = await h.OwnerAsync(ct: Ct);
        await TenancyFixture.ExecAsync(owner, "update hrm.persons set custom = jsonb_build_object('passport_no', $2::text, 'blood_group', 'B+', 'born', '1984-03-07', 'height', 172, 'ration_card', 35202118) where id = $1", Ct, person, custom);
        var instance = Guid.CreateVersion7();
        await TenancyFixture.ExecAsync(owner, """
            insert into wf.workflow_instances (id, company_id, version_id, document_type, document_id, requester_user_id, started_at, context, status, created_at, created_by, updated_at, updated_by)
            select $1, $2, v.id, 'hrm.change_request', $1, $3, now(), jsonb_build_object('summary', 'phone: ' || $4, 'line_manager', $3::text, 'amount', '1250.5000', 'born', '1984-03-07', 'seen', '1984-03-07T09:30:00+05:00', 'from', '2026-01-05', 'to', '2026-01-09', 'days', 5, 'number', 3520211842217), 'approved', now(), $5, now(), $5
            from wf.workflow_versions v order by v.id limit 1
            """, Ct, instance, company, requester, routePhone, system);
        await TenancyFixture.ExecAsync(owner, """
            insert into wf.workflow_history (id, instance_id, event, actor_id, details, created_at, created_by)
            values ($1, $2, 'submitted', $3, jsonb_build_object('reason', $4::text, 'values', jsonb_build_array($5::text)), now(), $3)
            """, Ct, Guid.CreateVersion7(), instance, requester, routeReason, routePhone);
        await TenancyFixture.ExecAsync(owner, """
            insert into iam.maker_checker_requests (id, action_type, subject_type, subject_id, payload, requested_by, status, created_at, created_by, updated_at, updated_by)
            values ($1, 'hrm.bank_account.change', 'hrm.persons', $2, jsonb_build_object('accountTitle', $3::text, 'last4', '4321', 'person', jsonb_build_object('dateOfBirth', '1984-03-07', 'nationalId', 3520211842217)), $4, 'pending', now(), $4, now(), $4)
            """, Ct, Guid.CreateVersion7(), person, held, requester);

        // Re-review N1: a free-text note about a named person (the reason a role was given).
        var note = Marker("note");
        await TenancyFixture.ExecAsync(owner, "update iam.user_roles set reason = 'granted while ' || $2 || ' is on leave' where user_id = $1", Ct, requester, note);
        Assert.True(await h.ScalarAsync<long>("select count(*) from iam.user_roles where reason like '%' || $1 || '%'", Ct, note) > 0, "the requester holds no role to note");
        // S1.82a (review L4): the reasons and comments people write into a pay run's stage log; the stage codes, which the product reads, stay.
        var why = Marker("early");
        var remark = Marker("remark");
        var run = await h.RowAsync("hrm.pay_runs", company, null, Ct);
        await TenancyFixture.ExecAsync(owner, "update hrm.pay_runs set stage_log = jsonb_build_array(jsonb_build_object('stage', 'created', 'reason', $2::text, 'document', jsonb_build_object('comment', $3::text, 'runNo', 'R-1'))) where id = $1", Ct,
            run["id"]!, why, remark);
        return [custom, routePhone, routeReason, held, note, why, remark, "1984-03-07", "3520211842217", "35202118"]; // G31: a real date and a real number inside a json value
    }

    private static async Task<(Guid Id, string Name, byte[] Content)> UploadAsync(AccessHarness h, Guid user, Guid company)
    {
        var marker = Marker("file");
        var content = Encoding.ASCII.GetBytes("%PDF-1.7\nTEST " + marker + "\n");
        using var client = TenancyFixture.Client(h.App, TenancyFixture.HostOf(h.Code), h.Token(user));
        using var form = new MultipartFormDataContent { { new StringContent("org.companies"), "OwnerType" }, { new StringContent(company.ToString()), "OwnerId" } };
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "File", marker + ".pdf");
        using var response = await client.PostAsync(new Uri("/api/doc/attachments", UriKind.Relative), form, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, text);
        return (JsonDocument.Parse(text).RootElement.GetProperty("id").GetGuid(), marker, content);
    }

    /// <summary>Every row of every table as text, and every stored object of a folder, searched for each value (case-insensitive).</summary>
    internal static async Task<List<string>> FindAsync(NpgsqlConnection c, IEnumerable<string> values)
    {
        var found = new List<string>();
        var tables = new List<string>();
        await using (var list = new NpgsqlCommand("""
            select format('%I.%I', n.nspname, c.relname) from pg_class c join pg_namespace n on n.oid = c.relnamespace
            where c.relkind in ('r', 'p') and not c.relispartition and n.nspname not in ('pg_catalog', 'information_schema') and n.nspname not like 'pg_%'
            """, c))
        await using (var r = await list.ExecuteReaderAsync(Ct))
        {
            while (await r.ReadAsync(Ct))
            {
                tables.Add(r.GetString(0));
            }
        }

        foreach (var table in tables)
        {
            foreach (var value in values)
            {
                await using var command = new NpgsqlCommand($"select count(*) from {table} t where position(lower($1) in lower(t::text)) > 0", c);
                command.Parameters.Add(new NpgsqlParameter { Value = value });
                if ((long)(await command.ExecuteScalarAsync(Ct))! > 0)
                {
                    found.Add($"{table} holds {value}");
                }
            }
        }

        return found;
    }

    private async Task<NpgsqlConnection> AdminToAsync(string database)
    {
        var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(fx.AdminConnectionString) { Database = database, Pooling = false }.ConnectionString);
        await c.OpenAsync(Ct);
        return c;
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-INT-08")]
    public async Task FR_KRN_INT_08_a_partner_sandbox_says_where_to_connect_and_production_and_uat_never_do()
    {
        var h = await AccessHarness.ForTenantAsync(fx, "sb");
        await LicenseAsync(fx, h.Code);
        var hr = await h.UserAsync(Ct, null, "hr_admin");
        await using (var owner = await h.OwnerAsync(ct: Ct))
        {
            await OwnWork.AskedForAsync(owner, Ct); // review point R-3771
        }

        var service = Service(fx, h);
        var sandbox = await service.CreateAsync(fx.Admin, new EnvironmentRequest(h.Code, "sandbox", [], "partner@qa.example.test", ["second@qa.example.test"], 7), null, Ct);
        var uat = await service.CreateAsync(fx.Admin, new EnvironmentRequest(h.Code, "uat", [], "tester@qa.example.test", [], null), null, Ct);
        try
        {
            await OwnWork.StandsInAsync(fx.AdminConnectionString, (await fx.TenantAsync(h.Code, Ct)).DatabaseName, Ct);
            using (var client = TenancyFixture.Client(h.App, sandbox.Hosts[0], fx.Token(sandbox.Code, user: hr)))
            using (var me = await client.GetAsync(new Uri("/api/kernel/me", UriKind.Relative), Ct))
            {
                var body = await me.Content.ReadAsStringAsync(Ct);
                Assert.True(me.StatusCode == HttpStatusCode.OK, body);
                var environment = JsonDocument.Parse(body).RootElement.GetProperty("environment");
                Assert.Equal("sandbox", environment.GetProperty("type").GetString());
                var view = environment.GetProperty("sandbox");
                Assert.Equal("/api/iam/oauth/token", view.GetProperty("tokenPath").GetString());
                Assert.Equal(2, view.GetProperty("allowedRecipients").GetInt32());
                Assert.True(view.GetProperty("apiClients").GetInt32() >= 0);
                Assert.DoesNotContain("partner@qa.example.test", body, StringComparison.OrdinalIgnoreCase); // a count, never an address
            }

            using (var client = TenancyFixture.Client(h.App, uat.Hosts[0], fx.Token(uat.Code, user: hr)))
            using (var me = await client.GetAsync(new Uri("/api/kernel/me", UriKind.Relative), Ct))
            {
                Assert.Equal(JsonValueKind.Null, JsonDocument.Parse(await me.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("environment").GetProperty("sandbox").ValueKind);
            }

            var production = await h.GetAsync(hr, "/api/kernel/me", Ct);
            Assert.Equal(JsonValueKind.Null, production.Json.GetProperty("environment").GetProperty("sandbox").ValueKind);
        }
        finally
        {
            await service.RetireAsync(fx.Admin, sandbox.Code, "test over", Ct);
            await service.RetireAsync(fx.Admin, uat.Code, "test over", Ct);
        }
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-TEN-05")]
    public async Task FR_KRN_TEN_05_S163b_a_uat_copy_is_a_separate_masked_database_with_its_own_host_logins_and_keys_and_holds_no_seeded_value()
    {
        var h = await AccessHarness.ForTenantAsync(fx, "ev");
        await LicenseAsync(fx, h.Code);
        var hr = await h.UserAsync(Ct, null, "hr_admin");
        var admin = await h.UserAsync(Ct, null, "tenant_admin");
        var company = await h.DefaultCompanyAsync(Ct);
        var (person, values) = await SeedPersonAsync(h, hr);
        var file = await UploadAsync(h, admin, company);
        var userEmail = await h.ScalarAsync<string>("select email from iam.users where id = $1", Ct, hr);
        var unclassed = await SeedUnclassedAsync(h, person, company, hr);
        var wording = await SeedWordingAsync(h, hr);
        var seeded = values.Concat(unclassed).Append(file.Name).Append(userEmail!).Append(wording.Name).ToList();

        var service = Service(fx, h);
        var result = await service.CreateAsync(fx.Admin, new EnvironmentRequest(h.Code, "uat", [], "tester@qa.example.test", ["second@qa.example.test"], null), null, Ct);

        // A separate database with its own name, host and runtime code.
        Assert.Equal(h.Code + "-uat", result.Code);
        Assert.Equal("erp_e_" + h.Code + "_uat", result.DatabaseName);
        Assert.Equal([h.Code + "-uat.erp.test"], result.Hosts);
        Assert.Empty(result.Report.Found);
        Assert.True(result.Report.SampledValues >= 5, $"only {result.Report.SampledValues} originals sampled");
        Assert.True(result.Report.FilesReplaced >= 1);

        // Nothing seeded is anywhere in the copy, its file store prefix holds only placeholders, and production is unchanged.
        await using (var copy = await AdminToAsync(result.DatabaseName))
        {
            var leaks = await FindAsync(copy, seeded);
            Assert.True(leaks.Count == 0, string.Join("; ", leaks));

            // R-759: a route keeps its shape for the copy's approvals (ids, amounts, dates stay; text goes).
            var context = await AccessHarness.ScalarAsync<string>(copy, "select context::text from wf.workflow_instances where requester_user_id = $1 and document_type = 'hrm.change_request'", Ct, hr);
            using (var route = JsonDocument.Parse(context!))
            {
                Assert.Equal(hr.ToString(), route.RootElement.GetProperty("line_manager").GetString());
                Assert.Equal("1250.5000", route.RootElement.GetProperty("amount").GetString());

                // G31: the dates of one request move by the same days, half a year at most, so its order and length stay; a long number is another one of the same length; a count stays.
                DateOnly Day(string name) => DateOnly.Parse(route.RootElement.GetProperty(name).GetString()![..10], System.Globalization.CultureInfo.InvariantCulture);
                var moved = Day("from").DayNumber - new DateOnly(2026, 1, 5).DayNumber;
                Assert.InRange(Math.Abs(moved), 1, 180);
                Assert.Equal((moved, moved), (Day("to").DayNumber - new DateOnly(2026, 1, 9).DayNumber, Day("born").DayNumber - new DateOnly(1984, 3, 7).DayNumber));
                Assert.EndsWith("T09:30:00+05:00", route.RootElement.GetProperty("seen").GetString(), StringComparison.Ordinal);
                Assert.Equal(13, route.RootElement.GetProperty("number").GetRawText().Length);
                Assert.Equal(5, route.RootElement.GetProperty("days").GetInt32());
                Assert.Equal("[masked]", route.RootElement.GetProperty("summary").GetString());
            }

            Assert.Equal(1L, await AccessHarness.ScalarAsync<long>(copy, """
                select count(*) from hrm.pay_runs where stage_log -> 0 = '{"stage": "created", "reason": "[masked]", "document": {"comment": "[masked]", "runNo": "R-1"}}'::jsonb
                """, Ct));
            Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(copy, "select count(*) from hrm.outbox_messages", Ct));

            // X3, R-3354: a document or message the customer reworded has the shipped text again; one of their own keeps its place with a neutral text. Versions and which one is active stay.
            const string shipped = "select (select body from doc.template_versions where id = $1) = (select body from doc.template_versions where id = $2)";
            Assert.True(await AccessHarness.ScalarAsync<bool>(copy, shipped, Ct, wording.Changed, wording.Shipped));
            Assert.Equal(2L, await AccessHarness.ScalarAsync<long>(copy, "select count(*) from doc.template_versions where id = any($1)", Ct, new[] { wording.Changed, wording.Own }));
            Assert.False(string.IsNullOrWhiteSpace(await AccessHarness.ScalarAsync<string>(copy, "select body from doc.template_versions where id = $1", Ct, wording.Own)));
            Assert.True(await AccessHarness.ScalarAsync<bool>(copy, """
                select t.body = p.body and t.subject is not distinct from p.subject from ntf.templates t
                join ntf.templates p on p.source = 'product' and p.event_code = t.event_code and p.channel = t.channel and p.language = t.language where t.id = $1
                """, Ct, wording.Message));

            using (var own = JsonDocument.Parse((await AccessHarness.ScalarAsync<string>(copy, "select custom::text from hrm.persons where id = $1", Ct, person))!))
            {
                Assert.NotEqual(172, own.RootElement.GetProperty("height").GetInt32()); // a custom field's number can be about the person whatever its length
                Assert.Matches(@"^\d{4}-\d{2}-\d{2}$", own.RootElement.GetProperty("born").GetString());
            }

            // The copy's encrypted identifier opens with the copy's key, not production's, and is not the original.
            var cipher = await AccessHarness.ScalarAsync<byte[]>(copy, "select value from hrm.person_identifiers where person_id = $1", Ct, person);
            var copyKey = new AesGcmFieldEncryptor(Convert.FromBase64String((await fx.Secrets.GetAsync(TenantFieldKeys.Reference(result.Code), Ct))!), TenantFieldKeys.KeyVersion);
            var prodKey = new AesGcmFieldEncryptor(Convert.FromBase64String((await fx.Secrets.GetAsync(TenantFieldKeys.Reference(h.Code), Ct))!), TenantFieldKeys.KeyVersion);
            var masked = Encoding.UTF8.GetString(copyKey.Decrypt(cipher!, "hrm.person_identifiers.value"));
            Assert.Matches(@"^\d{5}-\d{7}-\d$", masked);
            Assert.DoesNotContain(masked, values);
            Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => prodKey.Decrypt(cipher!, "hrm.person_identifiers.value"));

            // Secrets and the audit are not copied.
            Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(copy, "select count(*) from iam.user_credentials", Ct));
            Assert.Equal(1L, await AccessHarness.ScalarAsync<long>(copy, "select count(*) from aud.security_events", Ct));
            Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(copy, "select count(*) from aud.change_log", Ct));

            // The copy is owned by its own logins; production's cannot connect.
            Assert.Equal("erp_e_" + h.Code + "_uat_owner", await AccessHarness.ScalarAsync<string>(copy, "select pg_get_userbyid(datdba) from pg_database where datname = current_database()", Ct));
            Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(copy, "select count(*) from pg_class c join pg_namespace n on n.oid = c.relnamespace where n.nspname = 'hrm' and pg_get_userbyid(c.relowner) = $1", Ct, "erp_t_" + h.Code + "_owner"));
            Assert.False(await AccessHarness.ScalarAsync<bool>(copy, "select has_database_privilege($1, current_database(), 'connect')", Ct, "erp_t_" + h.Code + "_rw"));
        }

        foreach (var stored in Directory.EnumerateFiles(Path.Combine(h.FilesRoot, TenantFileKeys.Prefix(result.Code)), "*", SearchOption.AllDirectories))
        {
            var bytes = await File.ReadAllBytesAsync(stored, Ct);
            Assert.DoesNotContain(file.Name, Encoding.Latin1.GetString(bytes), StringComparison.OrdinalIgnoreCase);
        }

        await using (var prod = await h.OwnerAsync(null, Ct))
        {
            Assert.Equal(values[0], await AccessHarness.ScalarAsync<string>(prod, "select first_name from hrm.persons where id = $1", Ct, person));
            Assert.Equal(1L, await AccessHarness.ScalarAsync<long>(prod, "select count(*) from aud.security_events where event_type = 'environment.copied'", Ct));
        }

        // The copy answers on its own host with its own data; a production token is refused there.
        using (var client = TenancyFixture.Client(h.App, result.Hosts[0], fx.Token(result.Code, user: hr)))
        using (var me = await client.GetAsync(new Uri("/api/kernel/me", UriKind.Relative), Ct))
        {
            var body = await me.Content.ReadAsStringAsync(Ct);
            Assert.True(me.StatusCode == HttpStatusCode.OK, body);
            Assert.DoesNotContain(userEmail!, body, StringComparison.OrdinalIgnoreCase);
        }

        using (var client = TenancyFixture.Client(h.App, result.Hosts[0], h.Token(hr)))
        using (var wrong = await client.GetAsync(new Uri("/api/kernel/me", UriKind.Relative), Ct))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }

        // R-757: the plain `migrate` of an upgrade reaches the copy by its runtime code, as its own database (production is migrated on its own).
        var migrated = await new Erp.Kernel.Infrastructure.ControlPlane.Migration.FleetMigrator(fx.Options, fx.Secrets, fx.Clock, fx.Migrations).MigrateAsync(fx.Admin, result.Code, Ct);
        var outcome = Assert.Single(migrated);
        Assert.True(outcome.Succeeded, outcome.Error);
        Assert.Equal(result.Code, outcome.Code);

        // Retired: the host stops answering and the database is gone.
        await service.RetireAsync(fx.Admin, result.Code, "test over", Ct);
        await using (var server = await AdminToAsync("postgres"))
        {
            Assert.False(await AccessHarness.ScalarAsync<bool>(server, "select exists (select 1 from pg_database where datname = $1)", Ct, result.DatabaseName));
        }
    }

    /// <summary>A name typed into a new version of a shipped letter, into a letter of the customer's own and into a message.</summary>
    private static async Task<(string Name, Guid Shipped, Guid Changed, Guid Own, Guid Message)> SeedWordingAsync(AccessHarness h, Guid user)
    {
        const string name = "TESTZULEKHA TEMPLATEPERSON";
        var template = await h.ScalarAsync<Guid>("select t.id from doc.templates t where t.code = 'letter_experience' and t.language = 'en' and t.company_id is null", Ct);
        var shipped = await h.ScalarAsync<Guid>("select id from doc.template_versions where template_id = $1 order by version desc limit 1", Ct, template);
        const string version = """
            insert into doc.template_versions (id, template_id, version, body, output_format, status, created_at, created_by, updated_at, updated_by)
            select $1, $2, (select coalesce(max(version), 0) + 1 from doc.template_versions where template_id = $2), $3, output_format, 'draft', now(), $4, now(), $4 from doc.template_versions where id = $5
            """;
        var (changed, own, ownTemplate, message) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        await h.ExecAsync(version, Ct, changed, template, "<p>Signed by " + name + "</p>", user, shipped);
        await h.ExecAsync("insert into doc.templates select (jsonb_populate_record(t, jsonb_build_object('id', $1::uuid, 'code', 'letter_own_wording', 'source', 'tenant', 'active_version_id', null, 'created_by', $2::uuid))).* from doc.templates t where t.id = $3", Ct, ownTemplate, user, template);
        await h.ExecAsync(version, Ct, own, ownTemplate, "<p>Ask " + name + "</p>", user, shipped);
        await h.ExecAsync("""
            insert into ntf.templates select (jsonb_populate_record(t, jsonb_build_object('id', $1::uuid, 'source', 'tenant', 'version', t.version + 1, 'subject', $2::text, 'body', $2::text, 'created_by', $3::uuid))).*
            from ntf.templates t where t.source = 'product' and t.channel = 'email' and t.language = 'en' order by t.event_code limit 1
            """, Ct, message, "Regards, " + name, user);
        return (name, shipped, changed, own, message);
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-TEN-05")]
    public async Task FR_KRN_TEN_05_S163b_masking_fails_closed_when_a_classed_column_has_no_rule()
    {
        var h = await AccessHarness.ForTenantAsync(fx, "ef");
        var profile = Kernel.Application.ControlPlane.Masking.MaskingProfile.Parse("""{"module":"kernel","version":99,"tables":{}}""");
        await using var owner = await h.OwnerAsync(null, Ct);
        var key = new AesGcmFieldEncryptor(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), 1);
        var problems = await MaskingEngine.CoverageProblemsAsync(owner, new MaskingInputs([profile], ["kernel", "hrm"], [.. KernelAuditCatalog.All, .. HrmAuditCatalog.All], key, key, new byte[32], null, h.Code + "-uat"), Ct);
        Assert.Contains(problems, p => p.StartsWith("hrm.persons.first_name: classed personal", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.StartsWith("hrm.person_identifiers.value_hmac: a binary value", StringComparison.Ordinal));
    }

    /// <summary>
    /// The shipped profiles cover the whole data design (R-759): on a customer database migrated with every module, the kernel's and HR's
    /// <c>Access/masking-profile.json</c> leave no classed, binary or cleared-table problem. A new personal or restricted column, or a new encrypted or keyed-hash
    /// column, fails here until its module's profile has a rule for it.
    /// </summary>
    [Fact]
    [Trait("Requirement", "FR-KRN-TEN-05")]
    public async Task FR_KRN_TEN_05_S163b_the_shipped_masking_profiles_cover_every_classed_and_binary_column()
    {
        var h = await AccessHarness.ForTenantAsync(fx, "ef");
        var profiles = fx.Migrations.AccessFolders(["kernel", "hrm"])
            .Select(f => Path.Combine(f, "masking-profile.json")).Where(File.Exists)
            .Select(f => Kernel.Application.ControlPlane.Masking.MaskingProfile.Parse(File.ReadAllText(f))).ToList();
        Assert.Equal(["hrm", "kernel"], profiles.Select(p => p.Module).Order(StringComparer.Ordinal));
        await using var owner = await h.OwnerAsync(null, Ct);
        var key = new AesGcmFieldEncryptor(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), 1);
        var problems = await MaskingEngine.CoverageProblemsAsync(owner, new MaskingInputs(profiles, ["kernel", "hrm"], [.. KernelAuditCatalog.All, .. HrmAuditCatalog.All], key, key, new byte[32], null, h.Code + "-uat"), Ct);
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }
}
