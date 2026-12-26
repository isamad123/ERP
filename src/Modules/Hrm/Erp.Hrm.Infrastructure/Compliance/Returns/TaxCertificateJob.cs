using System.Globalization;
using System.Text.Json;
using Erp.Hrm.Application.Compliance;
using Erp.Hrm.Contracts.Compliance;
using Erp.Hrm.Infrastructure.Payroll.Payslips;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Compliance.Returns;

/// <summary>
/// The job <c>hrm.tax_certificates_generate</c> (slice S1.46b Build item 6; FR-HRM-CPL-05): makes the tax certificates of a company's tax year as the payroll person who asked (needs
/// <c>hrm.pay.tax_certificate.generate</c>; each employee's results must be ones they may read with the salary class). Each certificate's PDF is stored by the file mechanism, then a small batch of rows is
/// saved together with the checkpoint, so a job stopped half way continues with the employees that still have none and never makes a second PDF for a row it saved. A regeneration makes a new
/// version of every certificate (earlier ones stay).
/// </summary>
internal sealed class TaxCertificateJob : IJobHandler
{
    public const int BatchSize = 10;

    public string Code => ReturnEvents.CertificateJob;

    public sealed class Checkpoint
    {
        /// <summary>The last employment id passed (the database's own order); everything up to it is done or left out.</summary>
        public Guid After { get; set; }

        public int Made { get; set; }

        public int Skipped { get; set; }

        /// <summary>People whose stored year to date is not the tax deducted (S1.83b, R-2144): no certificate.</summary>
        public int Differing { get; set; }
    }

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var p = job.Parameters;
        if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty("company_id", out var companyValue) || !Guid.TryParse(companyValue.GetString(), out var companyId)
            || !p.TryGetProperty("tax_year", out var yearValue) || !yearValue.TryGetInt32(out var taxYear))
        {
            await job.LogAsync("error", "parameters not understood", cancellationToken).ConfigureAwait(false);
            throw new JobFailedException(ReturnErrors.JobParameters);
        }

        var regenerate = p.TryGetProperty("regenerate", out var r) && r.ValueKind == JsonValueKind.True;
        Guid? only = p.TryGetProperty("employment_id", out var e) && Guid.TryParse(e.GetString(), out var employmentId) ? employmentId : null;
        Guid? templateId = p.TryGetProperty("template_id", out var t) && Guid.TryParse(t.GetString(), out var tid) ? tid : null;
        var reason = p.TryGetProperty("reason", out var why) && why.ValueKind == JsonValueKind.String ? why.GetString() : null;
        var services = job.Services;
        var generator = services.GetRequiredService<TaxCertificateGenerator>();
        var state = job.Checkpoint is { ValueKind: JsonValueKind.Object } c ? JsonSerializer.Deserialize<Checkpoint>(c.GetRawText(), JsonSerializerOptions.Web) ?? new Checkpoint() : new Checkpoint();

        var (template, error) = await generator.TemplateAsync(companyId, templateId, cancellationToken).ConfigureAwait(false);
        if (template is null)
        {
            throw new JobFailedException(error!);
        }

        while (true)
        {
            var ids = await generator.NextAsync(companyId, taxYear, only, regenerate, state.After, BatchSize, cancellationToken).ConfigureAwait(false);
            if (ids.Count == 0)
            {
                break;
            }

            var differing = await generator.DifferingAsync(companyId, taxYear, ids, cancellationToken).ConfigureAwait(false);
            state.Differing += differing.Count;
            var made = new List<MadeCertificate>();
            foreach (var id in ids.Where(id => !differing.Contains(id)))
            {
                try
                {
                    if (await generator.RenderAsync(id, taxYear, template, reason, cancellationToken).ConfigureAwait(false) is { } m)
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
            await job.CommitChunkAsync((connection, tx, ct) => PayslipJobSupport.OnAsync(services, connection, tx, own => ActivatorUtilities.CreateInstance<TaxCertificateGenerator>(services, own).SaveAsync(made, ct), ct), state, null, cancellationToken).ConfigureAwait(false);
        }

        if (state.Differing > 0)
        {
            await job.LogAsync("warning", string.Create(CultureInfo.InvariantCulture, $"{ReturnErrors.CertificateTaxDiffers}: {state.Differing} employees have no certificate; the list of tax certificates names them"), cancellationToken).ConfigureAwait(false);
        }

        await job.LogAsync("info", string.Create(CultureInfo.InvariantCulture, $"{state.Made} tax certificates made, {state.Skipped} left out (not readable by the requester)"), cancellationToken).ConfigureAwait(false);
    }
}
