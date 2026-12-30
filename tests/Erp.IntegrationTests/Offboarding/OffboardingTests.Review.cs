using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Backup;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.Documents;
using Npgsql;

namespace Erp.IntegrationTests.Offboarding;

/// <summary>The protections of a deletion the fresh review could take out unnoticed (R-3726), each asked by itself, and the repairs R-3721 to R-3729 of the deletion.</summary>
public sealed partial class OffboardingTests
{
    private static (string? Status, string? Code) Ended(JsonElement closing) => (closing.GetProperty("status").GetString(), closing.GetProperty("errorCode").GetString());

    private async Task<JsonElement> ClosingAfterDeleteAsync(string code, People p) => (await DeleteAsync(code, p)).GetProperty("closing");

    private async Task CpAsync(string sql, params object[] values)
    {
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        await TenancyFixture.ExecAsync(cp, sql, Ct, values);
    }

    [Fact]
    public async Task G19_R_3726_what_changes_after_the_start_is_judged_at_the_point_of_no_return_and_two_hosts_never_delete_together()
    {
        var p = await PeopleAsync();
        var code = await ReadyAsync(p);
        await ApprovedDeletionAsync(code, p);
        var whole = await TracesAsync(code);

        // Every condition is broken once between the start, which found all of them in order, and the point of no return: nothing is touched and the customer stays closed.
        const string closing = "update cp.tenant_offboardings o set {0} from cp.tenants t where t.id = o.tenant_id and t.code = $1 and o.status = 'closed'";
        const string request = "update cp.platform_requests r set {0} from cp.tenants t where t.id = r.tenant_id and t.code = $1 and r.kind = 'tenant_delete' and r.status {1}";
        foreach (var (what, breaks, mends, stop) in new[]
        {
            ("legal hold", "update cp.tenants set legal_hold = true where code = $1", "update cp.tenants set legal_hold = false where code = $1", "legal_hold"),
            ("another statement", string.Format(null, closing, "copy_stated_at = copy_stated_at + interval '1 minute'"), string.Format(null, closing, "copy_stated_at = copy_stated_at - interval '1 minute'"), "conditions_changed"),
            ("a later agreed day", string.Format(null, closing, "agreed_until = '2999-01-01'"), string.Format(null, closing, "agreed_until = null"), "conditions_changed"),
            ("an approval taken back", string.Format(null, request, "status = 'withdrawn'", "= 'approved'"), string.Format(null, request, "status = 'approved'", "= 'withdrawn'"), "conditions_changed"),
            ("an approval that ran out", string.Format(null, request, "decided_at = decided_at - interval '8 days'", "= 'approved'"), string.Format(null, request, "decided_at = decided_at + interval '8 days'", "= 'approved'"), "conditions_changed"),
        })
        {
            _before = async (at, _) =>
            {
                if (at == OffboardingSteps.Look)
                {
                    await CpAsync(breaks, code);
                }
            };
            var stopped = await ClosingAfterDeleteAsync(code, p);
            Assert.True(Ended(stopped) == ("closed", stop), what + ": " + stopped);
            await CpAsync(mends, code);
        }

        _before = null;
        Assert.Equal(whole, await TracesAsync(code));

        // Another host is at work on the same customer: this one does not begin.
        await using (await CustomerClaim.TryAsync(fx.Options, CustomerClaim.Leaving, code, Ct))
        {
            var refused = await StartDeletionAsync(code, p);
            Assert.Equal((HttpStatusCode.Conflict, "errors.platform.offboarding.busy"), (refused.Status, refused.Text("title")));
        }

        // A database with the customer's name that belongs to somebody else: a person must say what it is; it is never dropped.
        var foreign = $"erp_t_{code}_mv31";
        await using (var server = new NpgsqlConnection(fx.AdminConnectionString))
        {
            await server.OpenAsync(Ct);
            await TenancyFixture.ExecAsync(server, $"create database \"{foreign}\"", Ct);
            _made.Add(foreign);
            var named = await ClosingAfterDeleteAsync(code, p);
            Assert.True(Ended(named) == ("closed", "foreign_database") && named.GetProperty("places")[0].GetString()!.EndsWith(foreign, StringComparison.Ordinal), named.ToString());
            await TenancyFixture.ExecAsync(server, $"drop database \"{foreign}\"", Ct);
        }

        Assert.Equal(whole, await TracesAsync(code));

        // R-3723: an approval nobody used for seven days is none any more, and the deletion can be asked for again.
        await DaysAsync(7.1, p);
        Assert.Equal("errors.platform.offboarding.no_approval", (await StartDeletionAsync(code, p)).Text("title"));
        async Task<List<string?>> ShownAsync(string view) => [.. (await h.GetConsoleAsync($"/api/platform/requests?view={view}&tenant={code}", p.Admin.AccessToken, Ct)).Json.EnumerateArray()
            .Where(r => r.GetProperty("kind").GetString() == PlatformRequestKinds.TenantDelete).Select(r => r.GetProperty("status").GetString())];
        Assert.Equal(["expired"], await ShownAsync("all")); // nobody is shown an approval that is good for nothing
        Assert.Empty(await ShownAsync("open"));
        Assert.Equal(JsonValueKind.Null, (await h.GetConsoleAsync($"/api/platform/customers/{code}", p.Admin.AccessToken, Ct)).Json.GetProperty("openRequest").ValueKind);
        await ApprovedDeletionAsync(code, p);
        Assert.Equal(["approved"], await ShownAsync("open"));
        Assert.Equal(PlatformRequestKinds.TenantDelete, (await h.GetConsoleAsync($"/api/platform/customers/{code}", p.Admin.AccessToken, Ct)).Json.GetProperty("openRequest").GetString());

        // A legal hold set while the deletion runs stops it before the next step: the files went, the exchange folder is still there.
        _before = (at, _) => at == OffboardingSteps.Files ? CpAsync("update cp.tenants set legal_hold = true where code = $1", code) : Task.CompletedTask;
        Assert.Equal(("deleting", "legal_hold"), Ended(await ClosingAfterDeleteAsync(code, p)));
        _before = null;
        var left = await TracesAsync(code);
        Assert.DoesNotContain(left, l => l.Contains("tenants", StringComparison.Ordinal) && !l.StartsWith("secrets", StringComparison.Ordinal));
        Assert.Contains(Path.Combine(Exchange, code), left);
        await CpAsync("update cp.tenants set legal_hold = false where code = $1", code);
        Assert.Equal(("deleted", null), Ended(await ClosingAfterDeleteAsync(code, p)));
    }

    [Fact]
    public async Task G19_R_3725_a_customer_who_was_suspended_when_they_were_closed_is_suspended_again_when_they_stay()
    {
        var p = await PeopleAsync();
        var code = await CustomerAsync();
        await CpAsync("update cp.tenants set status = 'suspended' where code = $1", code);
        await CloseAsync(code, p);
        Assert.Equal("suspended", (await h.GetConsoleAsync(Of(code), p.Admin.AccessToken, Ct)).Json.GetProperty("closing").GetProperty("statusBefore").GetString());
        Assert.Equal(HttpStatusCode.Created, (await h.PostConsoleAsync($"/api/platform/customers/{code}/resume-request", new { reason = "they stay" }, p.Provisioning.AccessToken, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(code, PlatformRequestKinds.TenantResume, p.Admin)).Status);
        Assert.Equal("suspended", await TextAsync("select status from cp.tenants where code = $1", code));
        Assert.Equal(HttpStatusCode.Forbidden, (await h.GetAsync(TenancyFixture.HostOf(code), "/api/org/companies", fx.Token(code), Ct)).Status);
    }

    private async Task<string> BackupOfAsync(string code, string name)
    {
        var path = Path.Combine(Backups, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await new TenantBackup(fx.Options, fx.Secrets, h.Clock, Environment.GetEnvironmentVariable("ERP_PG_BIN")).BackupAsync(fx.Admin, code, path, _key, Ct);
        return path;
    }

    [Fact]
    public async Task G19_R_3721_R_3722_R_3727_only_a_store_with_this_installations_mark_is_deleted_from_and_a_backup_is_known_by_what_stands_in_it()
    {
        var p = await PeopleAsync();
        var code = await ReadyAsync(p);
        var neighbour = await CustomerAsync(code + "x");
        await ApprovedDeletionAsync(code, p);
        var whole = await TracesAsync(code);

        // Two installations with one bucket or one folder may both have a customer of this code: another's mark, a mark nobody can read or none at all stops, in each of the three places.
        foreach (var (place, store) in new (string, IFileStore)[] { ("Files", Files), ("Backup:Folder", InstallationMark.Folder(Backups)), ("FileExchange:Root", InstallationMark.Folder(Exchange)) })
        {
            var own = (await store.GetAsync(InstallationMark.Key, Ct))!;
            foreach (var (mark, stop) in new[] { ("""{"installation":"another"}""", "foreign_store"), ("no mark", "foreign_store"), (null, "unmarked_store") })
            {
                await store.DeleteAsync(InstallationMark.Key, Ct);
                if (mark is not null)
                {
                    await store.PutAsync(InstallationMark.Key, Encoding.UTF8.GetBytes(mark), Ct);
                }

                var refused = await ClosingAfterDeleteAsync(code, p);
                Assert.True(Ended(refused) == ("closed", stop) && refused.GetProperty("places")[0].GetString() == place, refused.ToString());
            }

            await store.DeleteAsync(InstallationMark.Key, Ct);
            await store.PutAsync(InstallationMark.Key, own, Ct);
        }

        // A backup nobody here can open stops, also under the customer's own name: it may be another installation's. So does a file with the code in its name that is no backup of the product.
        var strange = Path.Combine(Backups, code + "-20310701-020000.erpbak");
        await using (var file = File.Create(strange))
        {
            await BackupCipher.EncryptAsync(new MemoryStream(new byte[5000]), file, RandomNumberGenerator.GetBytes(32), Ct);
        }

        var stopped = await ClosingAfterDeleteAsync(code, p);
        Assert.True(Ended(stopped) == ("closed", "backup_unreadable") && stopped.GetProperty("places")[0].GetString() == Path.GetFileName(strange), stopped.ToString());
        Assert.True(File.Exists(strange));
        File.Delete(strange);
        var list = Path.Combine(Backups, "old_" + code.ToUpperInvariant() + "_people.csv");
        await File.WriteAllTextAsync(list, "a,b", Ct);
        stopped = await ClosingAfterDeleteAsync(code, p);
        Assert.True(Ended(stopped) == ("closed", "backup_unreadable") && stopped.GetProperty("places")[0].GetString() == Path.GetFileName(list), stopped.ToString());
        File.Delete(list);
        Assert.Equal(whole, await TracesAsync(code));

        // Backups under any name and in any folder below are the customer's by what stands in them; one that is just being written has a name of its own; the rest stays and is named.
        var dump = await BackupOfAsync(code, $"by-hand/{code}-2031-07-02.dump.enc");
        var theirs = await BackupOfAsync(neighbour, "by-hand/before.dump.enc");
        var writing = Path.Combine(Backups, "tonight.erpbak.0a1b2c3d" + TenantBackup.BeingWritten);
        File.Copy(dump, writing);
        await File.WriteAllBytesAsync(Path.Combine(Backups, "next.erpbak.4e5f6071" + TenantBackup.BeingWritten), [], Ct); // begun this moment: nothing is in it
        await File.WriteAllTextAsync(Path.Combine(Backups, "notes.txt"), "of the operator", Ct);
        var ended = await ClosingAfterDeleteAsync(code, p);
        Assert.True(Ended(ended) == ("deleted", null), ended.ToString());
        Assert.False(File.Exists(dump) || File.Exists(writing));
        Assert.True(File.Exists(theirs) && File.Exists(Path.Combine(Backups, "notes.txt")));
        Assert.Equal(2, ended.GetProperty("found").GetProperty("backups").GetInt64());
        Assert.Equal(["notes.txt"], ended.GetProperty("otherFiles").EnumerateArray().Select(f => f.GetString()));
        Assert.Empty(await TracesAsync(code));
        var certificate = (await h.GetConsoleAsync(Of(code, "/certificate"), p.Admin.AccessToken, Ct)).Json.GetProperty("certificate");
        Assert.Equal(1, certificate.GetProperty("other_files_beside_backups").GetInt32()); // the number only: a name may tell of somebody else
        Assert.DoesNotContain("notes.txt", certificate.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(Directory.GetFiles(Backups, "*" + TenantBackup.BeingWritten), f => new FileInfo(f).Length > 0);
    }

    [Fact]
    public async Task G19_R_3726_R_3729_an_exchange_folder_that_is_not_known_or_not_there_is_never_an_empty_one()
    {
        // The folder is named in the settings and not there (a share that is not mounted).
        var p = await PeopleAsync();
        var code = await ReadyAsync(p);
        await ApprovedDeletionAsync(code, p);
        Directory.Move(Exchange, Exchange + "-away");
        Assert.Equal(("closed", "exchange_unknown"), Ended(await ClosingAfterDeleteAsync(code, p)));
        Directory.Move(Exchange + "-away", Exchange);

        // A host that knows of no folder: it stops while the customer exchanges files through one, and otherwise says that it could not look instead of a zero.
        await using var bare = await StartAsync(KeepDays.ToString(System.Globalization.CultureInfo.InvariantCulture), exchangeKnown: false);
        var own = h;
        h = bare;
        try
        {
            Directory.CreateDirectory(Backups);
            await MarkAsync();
            p = await PeopleAsync();
            code = await ReadyAsync(p);
            await ApprovedDeletionAsync(code, p);
            await using (var c = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct))
            {
                await TenancyFixture.ExecAsync(c, """
                    insert into itg.file_exchanges (id, company_id, name, direction, content, transport, folder, owner_user_id, file_pattern, auto_commit, frequency, run_time, time_zone, next_run_at, status, created_at, created_by, updated_at, updated_by)
                    select gen_random_uuid(), c.id, 'Rates', 'inbound', 'exchange_rates', 'folder', 'in', c.created_by, '*.csv', true, 'daily', '06:00', 'Asia/Karachi', now(), 'active', now(), c.created_by, now(), c.created_by from org.companies c limit 1
                    """, Ct);
                Assert.Equal(("closed", "exchange_unknown"), Ended(await ClosingAfterDeleteAsync(code, p)));
                await TenancyFixture.ExecAsync(c, "delete from itg.file_exchanges", Ct);
            }

            var ended = await ClosingAfterDeleteAsync(code, p);
            Assert.True(Ended(ended) == ("deleted", null), ended.ToString());
            var certificate = (await h.GetConsoleAsync(Of(code, "/certificate"), p.Admin.AccessToken, Ct)).Json.GetProperty("certificate");
            Assert.False(certificate.GetProperty("exchange_folder_known").GetBoolean());
            Assert.False(certificate.GetProperty("destroyed").TryGetProperty("exchange_files", out _));
        }
        finally
        {
            h = own;
        }
    }
}
