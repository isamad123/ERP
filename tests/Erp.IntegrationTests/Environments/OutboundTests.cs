using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Hrm.Infrastructure.Generated;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Notifications;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Environments;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Documents;
using Erp.Kernel.Infrastructure.Generated;
using Erp.Kernel.Infrastructure.Jobs;
using Erp.Kernel.Infrastructure.Notifications.Email;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Environments;

/// <summary>
/// Outbound safety of a copy (slice S1.63b, Build items 8 and 11; FR-KRN-TEN-05 finding 5): the copy's e-mail job sends only to its allow-list; every other
/// queued e-mail ends unsent before it reaches the mail server (the test mail server is the double that records every real send), and production still sends
/// to everyone.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "FR-KRN-TEN-05")]
public sealed class OutboundTests(TenancyFixture fx)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task QueueEmailAsync(JobRig rig, string code, string to) => rig.ExecAsync("""
        insert into ntf.outbound_messages (id, created_at, channel, recipient, payload, attempts, status, created_by, updated_at, updated_by, row_version)
        values ($1, now(), 'email', $2, $3::jsonb, 0, 'queued', $4, now(), $4, 1)
        """, Ct, code, Guid.CreateVersion7(), to, JsonSerializer.Serialize(new EmailPayload("TEST subject", "TEST body", null, "en"), EmailOutbox.Json), BaselineSeed.SystemUserId);

    [Fact]
    public async Task FR_KRN_TEN_05_S163b_a_copy_sends_e_mail_only_to_its_allow_list_and_production_sends_to_everyone()
    {
        await using var rig = await JobRig.StartAsync(fx, "eo", Ct);
        await fx.SetClaimAsync(rig.Code, "addons", new JsonArray("platform.environments"), Ct);
        await rig.ExecAsync("drop schema job_test cascade", Ct); // the rig's scratch table is not part of a customer database (the backup login cannot read it)
        var files = Directory.CreateTempSubdirectory("erp-env-files-").FullName;
        var service = new EnvironmentService(fx.ConsoleOptions, fx.Secrets, fx.Clock, fx.Migrations, [.. KernelAuditCatalog.All, .. HrmAuditCatalog.All], new LocalFolderFileStore(files),
            Directory.CreateTempSubdirectory("erp-env-").FullName, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), Environment.GetEnvironmentVariable("ERP_PG_BIN"));
        var copy = await service.CreateAsync(fx.Admin, new EnvironmentRequest(rig.Code, "sandbox", [], "tester@qa.example.test", [], 7), null, Ct);
        rig.Codes.Add(copy.Code);

        await using var mail = new TestMailServer();
        var worker = rig.Provider(extra: s => TestMailServer.Use(s, mail.Port, operatorEmail: "ops@operator.test")).GetRequiredService<JobWorker>();
        await QueueEmailAsync(rig, copy.Code, "tester@qa.example.test");
        await QueueEmailAsync(rig, copy.Code, "real.person@customer-example.test");
        await QueueEmailAsync(rig, rig.Code, "real.person@customer-example.test");
        await rig.QueueAsync(EmailSendJob.JobCode, code: copy.Code, ct: Ct);
        await rig.QueueAsync(EmailSendJob.JobCode, ct: Ct);
        await rig.RunUntilIdleAsync(worker, Ct);

        // The copy reached its tester only; the real person got exactly one e-mail, from production.
        Assert.Single(mail.To("tester@qa.example.test"));
        Assert.Single(mail.To("real.person@customer-example.test"));
        Assert.Equal(2, mail.Received.Count);
        Assert.Equal("dead", await rig.ScalarAsync<string>("select status from ntf.outbound_messages where recipient = $1", Ct, copy.Code, "real.person@customer-example.test"));
        Assert.Equal("sent", await rig.ScalarAsync<string>("select status from ntf.outbound_messages where recipient = $1", Ct, rig.Code, "real.person@customer-example.test"));

        // A sandbox past its date is retired by the expiry run; its host stops answering.
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        await TenancyFixture.ExecAsync(cp, "update cp.tenant_databases set expires_at = now() - interval '1 minute' where database_name = $1", Ct, copy.DatabaseName);
        await service.ExpireAsync(Ct);
        Assert.Equal(1L, await TenancyFixture.CountAsync(cp, $"select count(*) from cp.tenant_databases where database_name = '{copy.DatabaseName}' and status = 'retired'", Ct));
        Assert.Equal(0L, await TenancyFixture.CountAsync(cp, $"select count(*) from cp.tenant_domains where host = '{copy.Hosts[0]}'", Ct));
    }
}
