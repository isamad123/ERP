using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Infrastructure.Identity;
using Erp.Kernel.Infrastructure.Itg;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Kernel.Infrastructure.Documents;

/// <summary>
/// Ends print jobs nobody will finish and destroys their copies (review S1.74 part c2 H1): jobs past their seven days, and jobs whose agent's time is over
/// with no attempt left (a cheque after one). Runs as the system.
/// </summary>
public sealed class PrintJobExpiryJob : IJobHandler
{
    public const string JobCode = "kernel.print_job_expiry";

    public string Code => JobCode;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var sp = job.Services;
        var now = sp.GetRequiredService<IClock>().UtcNow;
        var spool = sp.GetRequiredService<ExportFiles>();
        await using var c = await IdentityDb.OpenAsync(sp.GetRequiredService<ITenantConnectionProvider>().DataSource, cancellationToken).ConfigureAwait(false);
        var due = await OpsAlerts.ReadAsync(c, """
            select j.id, j.company_id from doc.print_jobs j join doc.printers p on p.id = j.printer_id
            where j.status in ('queued', 'taken') and (j.created_at <= $1 or (j.status = 'taken' and j.taken_at < $2 and (j.attempts >= $3 or p.kind = 'cheque')))
            order by j.created_at limit 500
            """, r => (Id: r.GetGuid(0), Company: r.GetGuid(1)), cancellationToken, now - PrintService.Keep, now - PrintService.Lease, PrintService.MaxAttempts).ConfigureAwait(false);
        var ended = 0;
        foreach (var item in due)
        {
            if (await PrintService.EndAsync(c, item.Id, item.Company, PrintService.Expired, ControlPlane.Provisioning.BaselineSeed.SystemUserId, now, spool, cancellationToken).ConfigureAwait(false))
            {
                ended++;
            }
        }

        await job.LogAsync("info", $"{ended} print jobs that could not finish were ended and their copies destroyed.", cancellationToken).ConfigureAwait(false);
    }
}
