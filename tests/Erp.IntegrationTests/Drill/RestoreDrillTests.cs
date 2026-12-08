using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Payments;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Audit;
using Erp.Kernel.Infrastructure.ControlPlane.Audit;
using Erp.Kernel.Infrastructure.ControlPlane.Backup;
using Erp.Kernel.Infrastructure.Documents;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.IntegrationTests.Drill;

/// <summary>
/// The backup and restore drill of slice S1.53b (Build item 7, NFR-17, PRV-07; runbook <c>docs/runbooks/tenant-backup-restore.md</c>, report
/// <c>docs/security/release-1.0-restore-drill.md</c>): a customer with a locked payroll run, payment batches and stored files is backed up (database
/// encrypted with the backup key, the file store folder copied), restored into a new database, and the copy is checked as an auditor would: every
/// table against the backup's manifest, the audit hash chain against the control plane's anchor copies, the payroll totals, and every stored file
/// decrypted with the customer's file key against the checksum its row recorded. The times are measured and written out (and to the file named by
/// <c>ERP_DRILL_REPORT</c>, for the drill report). Each CI job runs on a fresh PostgreSQL server, so the restore there is into a fresh server.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "NFR-03")]
[Trait("Requirement", "NFR-08")]
public sealed class RestoreDrillTests(TenancyFixture fx)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<Guid> UploadAsync(AccessHarness h, Guid user, Guid company, int n)
    {
        using var client = TenancyFixture.Client(h.App, TenancyFixture.HostOf(h.Code), h.Token(user));
        using var form = new MultipartFormDataContent { { new StringContent("org.companies"), "OwnerType" }, { new StringContent(company.ToString()), "OwnerId" } };
        var body = new StringBuilder("%PDF-1.7\n").Append("TEST drill file ").Append(n).Append(' ').Append(Guid.NewGuid()).Append('\n').Append('x', 4096 * n).Append('\n').ToString();
        var file = new ByteArrayContent(Encoding.ASCII.GetBytes(body));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "File", $"drill-{n}.pdf");
        using var response = await client.PostAsync(new Uri("/api/doc/attachments", UriKind.Relative), form, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, text);
        return JsonDocument.Parse(text).RootElement.GetProperty("id").GetGuid();
    }

    private static async Task<(long Results, decimal Net, decimal Gross)> PayTotalsAsync(NpgsqlConnection c, Guid run)
    {
        await using var command = new NpgsqlCommand("select count(*), coalesce(sum(net), 0), coalesce(sum(gross), 0) from hrm.pay_results where pay_run_id = $1", c);
        command.Parameters.Add(new NpgsqlParameter { Value = run });
        await using var r = await command.ExecuteReaderAsync(Ct);
        Assert.True(await r.ReadAsync(Ct));
        return (r.GetInt64(0), r.GetDecimal(1), r.GetDecimal(2));
    }

    private static void CopyFolder(string from, string to)
    {
        foreach (var dir in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
        }

        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)));
        }
    }

    [Fact]
    public async Task S153b_NFR_17_PRV_07_R_538_R_539_a_customer_with_payroll_and_files_is_backed_up_restored_and_verified_with_its_chain_totals_and_file_checksums()
    {
        var h = await AccessHarness.ForTenantAsync(fx, "rd");
        var code = h.Code;

        // The customer's data: a locked payroll run with its payment batches, and stored files.
        var pay = await PaymentRig.CreateAsync(h, fx);
        for (var i = 0; i < 4; i++)
        {
            await pay.EmployeeAsync(40_000m + (i * 7_250.50m), pay.Offline(i % 2 == 0 ? "cash" : "cheque"));
        }

        var run = await pay.LockedRunAsync();
        var batches = await pay.BatchesAsync(run);
        Assert.True(batches.Status is HttpStatusCode.OK or HttpStatusCode.Created, batches.Body);
        var uploaded = new List<Guid>();
        for (var n = 1; n <= 3; n++)
        {
            uploaded.Add(await UploadAsync(h, pay.Rig.Admin, pay.Rig.Company, n));
        }

        (long Results, decimal Net, decimal Gross) before;
        await using (var live = await h.OwnerAsync(null, Ct))
        {
            before = await PayTotalsAsync(live, run);
        }

        Assert.Equal(4, before.Results);
        Assert.True(before.Net > 0);

        // The daily audit anchors of finished days are copied to the control plane (the job does this nightly), so the restored chain is checked against them.
        await new AnchorPublisher(fx.Options, fx.Secrets, h.Clock, fx.Migrations).PublishAsync(fx.Admin, code, Ct);

        // R-539: another session holds a temporary table while the backup runs (a report or a bulk step does this); the backup leaves it out.
        await using var busy = await h.OwnerAsync(null, Ct);
        await using (var temp = new NpgsqlCommand("create temporary table drill_scratch (n int); insert into drill_scratch values (1)", busy))
        {
            await temp.ExecuteNonQueryAsync(Ct);
        }

        // Back up: the database (encrypted, with its manifest) and the customer's file folder (already encrypted with the file key).
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var dump = fx.TempFile(code + "-drill.dump.enc");
        var backup = new TenantBackup(fx.Options, fx.Secrets, fx.Clock, Environment.GetEnvironmentVariable("ERP_PG_BIN"));
        var clock = Stopwatch.StartNew();
        var bytes = await backup.BackupAsync(fx.Admin, code, dump, key, Ct);
        var backupTime = clock.Elapsed;
        var filesCopy = Path.Combine(Path.GetTempPath(), "erp-drill-files-" + Guid.NewGuid().ToString("N"));
        clock.Restart();
        CopyFolder(Path.Combine(h.FilesRoot, TenantFileKeys.Prefix(code)), Path.Combine(filesCopy, TenantFileKeys.Prefix(code)));
        var filesTime = clock.Elapsed;

        // Restore into a new database (never over the customer's own) and compare every table with the manifest.
        var target = TenancyFixture.RestoreTarget(code) + "_drill";
        clock.Restart();
        var restored = await backup.RestoreAsync(fx.Admin, code, dump, target, key, Ct);
        var restoreTime = clock.Elapsed;
        Assert.True(restored.Verified, string.Join(", ", restored.Differences));
        Assert.True(restored.TablesCompared > 150, $"only {restored.TablesCompared} tables compared");

        clock.Restart();
        await using var copy = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(fx.AdminConnectionString) { Database = target, Pooling = false }.ConnectionString);
        await copy.OpenAsync(Ct);

        // 1. The audit hash chain of the copy is intact and its daily anchors equal the control plane's copies.
        DateOnly first, last;
        await using (var range = new NpgsqlCommand("select min(occurred_at), max(occurred_at) from aud.change_log", copy))
        await using (var r = await range.ExecuteReaderAsync(Ct))
        {
            Assert.True(await r.ReadAsync(Ct));
            first = DateOnly.FromDateTime(r.GetFieldValue<DateTimeOffset>(0).UtcDateTime);
            last = DateOnly.FromDateTime(r.GetFieldValue<DateTimeOffset>(1).UtcDateTime);
        }

        var anchors = await AuditAnchorCopies.ReadAsync(fx.Options, code, first, last, Ct);
        var chain = await ChainVerifier.VerifyAsync(copy, anchors, first, last, markVerified: false, h.Clock, Ct);
        Assert.True(chain.Intact, chain.Problem + " " + string.Join("; ", chain.Findings));
        Assert.True(chain.RowsChecked > 100, $"only {chain.RowsChecked} audit rows checked");

        // 2. The payroll totals of the locked run are the same.
        Assert.Equal(before, await PayTotalsAsync(copy, run));

        // 3. Every stored file of the copy opens with the customer's file key from the (backed-up) secret store and matches its checksum.
        var fileKey = Convert.FromBase64String((await fx.Secrets.GetAsync(TenantFileKeys.Reference(code), Ct))!);
        var encryptor = new AesGcmFieldEncryptor(fileKey, TenantFileKeys.KeyVersion);
        var store = new LocalFolderFileStore(filesCopy);
        var checkedFiles = 0;
        await using (var files = new NpgsqlCommand("select id, storage_key, checksum from doc.files where status = 'clean' and storage_key <> 'purged' order by id", copy))
        await using (var r = await files.ExecuteReaderAsync(Ct))
        {
            while (await r.ReadAsync(Ct))
            {
                var (id, storageKey, checksum) = (r.GetGuid(0), r.GetString(1), r.GetString(2));
                var stored = await store.GetAsync(storageKey, Ct);
                Assert.True(stored is not null, $"file {id} is missing from the copied store");
                Assert.Equal(checksum, FileValidation.Checksum(encryptor.Decrypt(stored, "doc.files:" + id.ToString("D"))));
                checkedFiles++;
            }
        }

        Assert.True(checkedFiles >= uploaded.Count, $"only {checkedFiles} files checked");
        var verifyTime = clock.Elapsed;

        var line = string.Create(CultureInfo.InvariantCulture,
            $"drill {code}: backup {bytes} bytes in {backupTime.TotalSeconds:0.00} s; files copied in {filesTime.TotalSeconds:0.00} s; restored and {restored.TablesCompared} tables compared in {restoreTime.TotalSeconds:0.00} s; " +
            $"chain {chain.RowsChecked} rows over {chain.DaysChecked} day(s) intact (control plane compared: {chain.ControlPlaneCompared}); payroll {before.Results} results, net {before.Net}; " +
            $"{checkedFiles} files decrypted and matched; checks in {verifyTime.TotalSeconds:0.00} s; recovery time {(backupTime + filesTime + restoreTime + verifyTime).TotalSeconds:0.00} s");
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        if (Environment.GetEnvironmentVariable("ERP_DRILL_REPORT") is { Length: > 0 } report)
        {
            await File.AppendAllTextAsync(report, line + Environment.NewLine, Ct);
        }

        Assert.True(restoreTime + verifyTime < TimeSpan.FromHours(4)); // NFR-17 recovery time (the size is small here; the report extrapolates)

        await using (var admin = new NpgsqlConnection(fx.AdminConnectionString))
        {
            await admin.OpenAsync(Ct);
            await using var drop = new NpgsqlCommand($"drop database if exists {target} with (force)", admin);
            await drop.ExecuteNonQueryAsync(Ct);
        }

        Directory.Delete(filesCopy, recursive: true);
    }
}
