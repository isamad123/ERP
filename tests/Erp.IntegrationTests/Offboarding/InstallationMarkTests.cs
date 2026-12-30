using Erp.IntegrationTests.PlatformConsole;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;

namespace Erp.IntegrationTests.Offboarding;

/// <summary>The mark of an installation in its stores (G19, R-3721): written where there is none, never over another one without a named person, and never by a guess when a place cannot be reached.</summary>
[Collection(TenancyGroup.Name)]
public sealed class InstallationMarkTests(TenancyFixture fx) : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("erp-mark-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task G19_R_3721_migrate_and_the_command_mark_the_stores_and_only_a_named_person_takes_one_over_from_another_installation()
    {
        await using var h = await PlatformHarness.StartAsync(fx, Ct);
        var admin = await h.PersonAsync(PlatformRoles.PlatformAdmin, Ct);
        var provisioning = await h.PersonAsync(PlatformRoles.Provisioning, Ct);
        var (files, backups, exchange) = (Path.Combine(_root, "files"), Path.Combine(_root, "backups"), Path.Combine(_root, "exchange"));
        Directory.CreateDirectory(files);
        Directory.CreateDirectory(backups);
        var settings = new Dictionary<string, string?> { ["Files__Store"] = "local", ["Files__Root"] = files, ["ERP_BACKUP_FOLDER"] = backups, ["ERP_PLATFORM_ADMIN_EMAIL"] = admin.Email, ["ERP_PLATFORM_ADMIN_NAME"] = "Mark Admin" };
        Task<(int Exit, string Output, string Errors)> RunAsync(PlatformPerson? by, params string[] args) => OperatorLine.RunAsync(fx, by, new(settings), Ct, args);

        async Task<MarkState> StateAsync(string folder)
        {
            await using var cp = await fx.OpenControlPlaneAsync(Ct);
            return await InstallationMark.StateAsync(InstallationMark.Folder(folder), await InstallationMark.IdAsync(cp, Ct), Ct);
        }

        // Places that already hold files: whose they are only a person can say, so neither the upgrade nor the command marks them by itself, and the vendor's log knows who did (R-3721, second look).
        Directory.CreateDirectory(Path.Combine(files, "tenants", "acme", "files"));
        foreach (var kept in new[] { Path.Combine(files, "tenants", "acme", "files", "a"), Path.Combine(backups, "acme.erpbak") })
        {
            await File.WriteAllTextAsync(kept, "x", Ct);
        }

        var asked = await RunAsync(null, "migrate", "--control-plane-only", "yes");
        Assert.True(asked.Exit == 0 && asked.Output.Split("REVIEW not marked, because it already holds files").Length == 3, asked.Output + asked.Errors);
        Assert.Equal(3, (await RunAsync(null, "installation", "mark")).Exit);
        Assert.NotEqual(0, (await RunAsync(provisioning, "installation", "mark", "--take-over", "yes", "--reason", "ours")).Exit);
        Assert.Equal((MarkState.None, MarkState.None), (await StateAsync(files), await StateAsync(backups)));
        var named = await RunAsync(admin, "installation", "mark", "--take-over", "yes", "--reason", "ours alone, asked the hoster");
        Assert.True(named.Exit == 0, named.Output + named.Errors);
        Assert.Equal((MarkState.Own, MarkState.Own), (await StateAsync(files), await StateAsync(backups)));
        await using (var known = await fx.OpenControlPlaneAsync(Ct))
        {
            Assert.Equal("2", await TenancyFixture.ScalarTextAsync(known, "select count(*)::text from cp.platform_audit where action = 'installation.mark_take_over' and details ->> 'before' = 'unclaimed' and platform_user_id = $1", Ct, admin.Id));
        }

        // New places are empty.
        foreach (var folder in new[] { files, backups })
        {
            Directory.Delete(folder, recursive: true);
            Directory.CreateDirectory(folder);
        }

        // The upgrade marks what it knows of; the narrow login of the console works out the same mark.
        var migrated = await RunAsync(null, "migrate", "--control-plane-only", "yes");
        Assert.True(migrated.Exit == 0, migrated.Errors);
        Assert.Equal((MarkState.Own, MarkState.Own), (await StateAsync(files), await StateAsync(backups)));
        await using (var console = new Npgsql.NpgsqlConnection(fx.ConsoleControlPlane))
        await using (var owner = await fx.OpenControlPlaneAsync(Ct))
        {
            await console.OpenAsync(Ct);
            Assert.Equal(await InstallationMark.IdAsync(owner, Ct), await InstallationMark.IdAsync(console, Ct));
        }

        // A folder that is not there is not made and not marked, and the command says so.
        var missing = await RunAsync(null, "installation", "mark", "--exchange-folder", exchange);
        Assert.Equal(3, missing.Exit);
        Assert.Contains("exchange folder: WARNING", missing.Output, StringComparison.Ordinal);
        Assert.False(Directory.Exists(exchange));
        Directory.CreateDirectory(exchange);
        Assert.Equal(0, (await RunAsync(null, "installation", "mark", "--exchange-folder", exchange)).Exit);
        Assert.Equal(MarkState.Own, await StateAsync(exchange));

        // Another installation's: neither the upgrade nor the command writes over it, unless a platform admin says so with a reason, and the vendor's log knows who.
        await File.WriteAllTextAsync(Path.Combine(files, InstallationMark.Key), """{"installation":"another"}""", Ct);
        Assert.Contains("ANOTHER installation", (await RunAsync(null, "migrate", "--control-plane-only", "yes")).Output, StringComparison.Ordinal);
        Assert.Equal(3, (await RunAsync(null, "installation", "mark")).Exit);
        Assert.NotEqual(0, (await RunAsync(null, "installation", "mark", "--take-over", "yes", "--reason", "restored here")).Exit);
        Assert.NotEqual(0, (await RunAsync(provisioning, "installation", "mark", "--take-over", "yes", "--reason", "restored here")).Exit);
        Assert.NotEqual(0, (await RunAsync(admin, "installation", "mark", "--take-over", "yes")).Exit);
        Assert.Equal(MarkState.Foreign, await StateAsync(files));
        var taken = await RunAsync(admin, "installation", "mark", "--take-over", "yes", "--reason", "restored here");
        Assert.True(taken.Exit == 0, taken.Output + taken.Errors);
        Assert.Equal(MarkState.Own, await StateAsync(files));
        await using var log = await fx.OpenControlPlaneAsync(Ct);
        Assert.Equal("1", await TenancyFixture.ScalarTextAsync(log, "select count(*)::text from cp.platform_audit where action = 'installation.mark_take_over' and details ->> 'place' = 'file store' and details ->> 'before' = 'foreign' and platform_user_id = $1", Ct, admin.Id));
    }
}
