using System.Diagnostics;
using System.Globalization;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Audit;
using Erp.Kernel.Infrastructure.ControlPlane.Audit;
using Erp.Kernel.Infrastructure.ControlPlane.Backup;
using Npgsql;

namespace Erp.IntegrationTests.Load;

/// <summary>
/// The restore drill at size (slice S1.53b, Build item 7, NFR-17; report <c>docs/security/release-1.0-restore-drill.md</c>): the synthetic customer of the load
/// test (<c>ERP_LOAD_EMPLOYEES</c>, <c>ERP_LOAD_HISTORY_MONTHS</c>) is backed up and restored into a new database, every table compared with the manifest and the
/// audit chain checked; the database size and the times are written out (and to <c>ERP_DRILL_REPORT</c>) so the recovery time of a 50,000-employee customer can be
/// worked out from the measured rate. Load suite only (manual).
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Suite", "Load")]
public sealed class LoadRestoreDrillTests(TenancyFixture fx)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task S153b_NFR_17_the_load_customer_is_backed_up_and_restored_and_the_rate_is_measured()
    {
        var o = LoadOptions.FromEnvironment();
        var h = await AccessHarness.ForTenantAsync(fx, "ld");
        h.Clock.Reset();
        var built = Stopwatch.StartNew();
        await LoadGenerator.BuildAsync(h, fx, o, line => TestContext.Current.TestOutputHelper?.WriteLine(line));
        TestContext.Current.TestOutputHelper?.WriteLine($"built in {built.Elapsed}");
        long size;
        await using (var live = await h.OwnerAsync(null, Ct))
        await using (var command = new NpgsqlCommand("select pg_database_size(current_database())", live))
        {
            size = (long)(await command.ExecuteScalarAsync(Ct))!;
        }

        await new AnchorPublisher(fx.Options, fx.Secrets, h.Clock, fx.Migrations).PublishAsync(fx.Admin, h.Code, Ct);
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var dump = fx.TempFile(h.Code + "-load-drill.dump.enc");
        var backup = new TenantBackup(fx.Options, fx.Secrets, fx.Clock, Environment.GetEnvironmentVariable("ERP_PG_BIN"));
        var clock = Stopwatch.StartNew();
        var bytes = await backup.BackupAsync(fx.Admin, h.Code, dump, key, Ct);
        var backupTime = clock.Elapsed;
        var target = TenancyFixture.RestoreTarget(h.Code) + "_drill";
        clock.Restart();
        var restored = await backup.RestoreAsync(fx.Admin, h.Code, dump, target, key, Ct);
        var restoreTime = clock.Elapsed;
        Assert.True(restored.Verified, string.Join(", ", restored.Differences));

        clock.Restart();
        await using var copy = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(fx.AdminConnectionString) { Database = target, Pooling = false, CommandTimeout = 0 }.ConnectionString);
        await copy.OpenAsync(Ct);
        DateOnly first, last;
        await using (var range = new NpgsqlCommand("select min(occurred_at), max(occurred_at) from aud.change_log", copy))
        await using (var r = await range.ExecuteReaderAsync(Ct))
        {
            Assert.True(await r.ReadAsync(Ct));
            first = DateOnly.FromDateTime(r.GetFieldValue<DateTimeOffset>(0).UtcDateTime);
            last = DateOnly.FromDateTime(r.GetFieldValue<DateTimeOffset>(1).UtcDateTime);
        }

        var chain = await ChainVerifier.VerifyAsync(copy, await AuditAnchorCopies.ReadAsync(fx.Options, h.Code, first, last, Ct), first, last, markVerified: false, h.Clock, Ct);
        Assert.True(chain.Intact, chain.Problem);
        var chainTime = clock.Elapsed;

        var mbPerSecond = size / 1_048_576d / restoreTime.TotalSeconds;
        var line = string.Create(CultureInfo.InvariantCulture,
            $"load drill: {o.Employees} employees, {o.HistoryMonths} months; database {size / 1_048_576d:0} MB; backup file {bytes / 1_048_576d:0} MB in {backupTime.TotalSeconds:0} s; " +
            $"restore and {restored.TablesCompared} tables compared in {restoreTime.TotalSeconds:0} s ({mbPerSecond:0.0} MB of database a second); chain {chain.RowsChecked} rows checked in {chainTime.TotalSeconds:0} s; " +
            $"70 GB at this rate: {70 * 1024 / mbPerSecond / 3600:0.0} h");
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        if (Environment.GetEnvironmentVariable("ERP_DRILL_REPORT") is { Length: > 0 } report)
        {
            await File.AppendAllTextAsync(report, line + Environment.NewLine, Ct);
        }

        await using var admin = new NpgsqlConnection(fx.AdminConnectionString);
        await admin.OpenAsync(Ct);
        await using var drop = new NpgsqlCommand($"drop database if exists {target} with (force)", admin);
        await drop.ExecuteNonQueryAsync(Ct);
        File.Delete(dump);
    }
}
