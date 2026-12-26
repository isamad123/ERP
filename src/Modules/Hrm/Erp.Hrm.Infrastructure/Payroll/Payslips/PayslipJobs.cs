using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Payroll.Payslips;

internal static class PayslipJobSupport
{
    /// <summary>
    /// Runs <paramref name="work"/> with an HR context of its own on the chunk's connection and transaction, so the rows and the checkpoint commit together (the chunk's connection is disposed when
    /// the chunk ends, so the job's reads between chunks keep using the scope's own context).
    /// </summary>
    public static async Task OnAsync(IServiceProvider services, DbConnection connection, DbTransaction transaction, Func<HrmDbContext, Task> work, CancellationToken ct)
    {
        await using var own = new HrmDbContext(services.GetRequiredService<DbContextOptions<HrmDbContext>>());
        own.Database.SetDbConnection(connection, contextOwnsConnection: false);
        await own.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
        await work(own).ConfigureAwait(false);
    }
}

/// <summary>
/// The job <c>hrm.payslips_generate</c> (slice S1.40b Build item 7; FR-HRM-PAY-28): makes the payslips of a locked or later run as the payroll person who asked (needs
/// <c>hrm.pay.payslip.generate</c>; each result must be one they may read with the salary class). Each payslip's PDF is stored by the file mechanism, then a small batch of payslip rows is saved
/// together with the checkpoint, so a job stopped half way continues with the results that still have no payslip and never makes a second PDF for a payslip it saved. A regeneration makes a new
/// version of every payslip not made since the request began. When it is done it asks for the notices to go out (<c>hrm.payslips_email</c>).
/// </summary>
internal sealed class PayslipGenerateJob : IJobHandler
{
    public const string ParametersInvalid = "errors.hrm.payslip.job_parameters";
    public const int BatchSize = 10;

    public string Code => PayslipEvents.GenerateJob;

    public sealed class Checkpoint
    {
        /// <summary>The last result id passed (the database's own order); everything up to it is done or left out.</summary>
        public Guid After { get; set; }

        public int Made { get; set; }

        public int Skipped { get; set; }
    }

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        await RunCoreAsync(job, cancellationToken).ConfigureAwait(false);
    }

    private static async Task RunCoreAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var p = job.Parameters;
        if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty("pay_run_id", out var runValue) || !Guid.TryParse(runValue.GetString(), out var runId))
        {
            await job.LogAsync("error", "parameters not understood", cancellationToken).ConfigureAwait(false);
            throw new JobFailedException(ParametersInvalid);
        }

        var regenerate = p.TryGetProperty("regenerate", out var r) && r.ValueKind == JsonValueKind.True;
        Guid? only = p.TryGetProperty("employment_id", out var e) && Guid.TryParse(e.GetString(), out var employmentId) ? employmentId : null;
        var services = job.Services;
        var db = services.GetRequiredService<HrmDbContext>();
        var generator = services.GetRequiredService<PayslipGenerator>();
        var state = job.Checkpoint is { ValueKind: JsonValueKind.Object } c ? JsonSerializer.Deserialize<Checkpoint>(c.GetRawText(), JsonSerializerOptions.Web) ?? new Checkpoint() : new Checkpoint();

        var run = await db.Set<PayRun>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == runId, cancellationToken).ConfigureAwait(false) ?? throw new JobFailedException(PayslipErrors.RunNotFinal);
        if (!PayslipGenerator.FinalRunStatuses.Contains(run.Status))
        {
            throw new JobFailedException(PayslipErrors.RunNotFinal);
        }

        var template = await generator.TemplateAsync(run.CompanyId, run.Kind, cancellationToken).ConfigureAwait(false) ?? throw new JobFailedException(PayslipErrors.NoTemplate);
        var total = await db.Set<PayResult>().CountAsync(x => x.PayRunId == runId, cancellationToken).ConfigureAwait(false);
        while (true)
        {
            var ids = await generator.NextAsync(runId, only, regenerate, state.After, BatchSize, cancellationToken).ConfigureAwait(false);
            if (ids.Count == 0)
            {
                break;
            }

            var made = new List<MadeSlip>();
            foreach (var id in ids)
            {
                try
                {
                    if (await generator.RenderAsync(id, template, cancellationToken).ConfigureAwait(false) is { } m)
                    {
                        made.Add(m);
                    }
                    else
                    {
                        state.Skipped++;
                    }
                }
                catch (TemplateDocumentException ex)
                {
                    throw new JobFailedException(ex.ErrorKey);
                }
            }

            state.Made += made.Count;
            state.After = ids[^1];
            await job.CommitChunkAsync((connection, tx, ct) => PayslipJobSupport.OnAsync(services, connection, tx, own => ActivatorUtilities.CreateInstance<PayslipGenerator>(services, own).SaveAsync(made, ct), ct), state,
                total == 0 ? null : Math.Min(99m, Math.Round((state.Made + state.Skipped) * 100m / total, 1)), cancellationToken).ConfigureAwait(false);
        }

        await job.LogAsync("info", string.Create(CultureInfo.InvariantCulture, $"{state.Made} payslips made, {state.Skipped} left out (not readable by the requester)"), cancellationToken).ConfigureAwait(false);
        await services.GetRequiredService<IJobRequests>().QueueAsync(new JobRequest(PayslipEvents.EmailJob, run.CompanyId, JsonSerializer.SerializeToElement(new { }), services.GetRequiredService<ICurrentActor>().UserId), null, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// The job <c>hrm.payslips_email</c> (slice S1.40b Build item 8): tells every employee whose current payslip has no notice yet that it is ready, through the notification mechanism (in-app item
/// and e-mail with a link, never an amount or a password), and writes the delivery log. An employee without a linked user is logged as skipped. Runs after a generation and every ten minutes.
/// </summary>
internal sealed class PayslipEmailJob : IJobHandler
{
    public const int BatchSize = 100;

    public string Code => PayslipEvents.EmailJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var services = job.Services;
        var db = services.GetRequiredService<HrmDbContext>();
        var clock = services.GetRequiredService<IClock>();
        var by = services.GetRequiredService<ICurrentActor>().UserId;
        var sent = 0;
        while (true)
        {
            var todo = await db.Set<Payslip>().AsNoTracking().Where(s => s.Status == "generated" && !db.Set<PayslipDelivery>().Any(d => d.PayslipId == s.Id))
                .OrderBy(s => s.GeneratedAt).Take(BatchSize).ToListAsync(cancellationToken).ConfigureAwait(false);
            if (todo.Count == 0)
            {
                break;
            }

            await job.CommitChunkAsync((connection, tx, ct) => PayslipJobSupport.OnAsync(services, connection, tx, async own =>
            {
                var notifier = new PayslipNotifier(own);
                var now = clock.UtcNow;
                var employmentIds = todo.Select(s => s.EmploymentId).Distinct().ToList();
                var employments = await own.Set<Employment>().AsNoTracking().Where(x => employmentIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct).ConfigureAwait(false);
                var periodIds = todo.Select(s => s.PayPeriodId).Distinct().ToList();
                var periods = await own.Set<PayPeriod>().AsNoTracking().Where(x => periodIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct).ConfigureAwait(false);
                foreach (var slip in todo)
                {
                    notifier.Queue(slip, employments[slip.EmploymentId], periods[slip.PayPeriodId], 1, null, now, by);
                }

                await own.SaveChangesAsync(ct).ConfigureAwait(false);
            }, ct), new { Sent = sent += todo.Count }, null, cancellationToken).ConfigureAwait(false);
        }

        await job.LogAsync("info", string.Create(CultureInfo.InvariantCulture, $"{sent} payslip notices queued"), cancellationToken).ConfigureAwait(false);
    }
}
