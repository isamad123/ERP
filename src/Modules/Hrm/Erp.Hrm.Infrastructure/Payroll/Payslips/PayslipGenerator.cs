using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Payslips;

/// <summary>A PDF the generator made, not yet written to the payslip table.</summary>
internal sealed record MadeSlip(PayResult Result, Guid FileId, string Checksum, string Language, Guid TemplateId);

/// <summary>
/// Makes payslips (slice S1.40b Build items 6 and 7; FR-HRM-PAY-28). One PDF per pay result of a run that is locked or later, from the company's active template of code <c>payslip</c> (kind
/// payslip, entity <c>hrm.pay_results</c>: the template system of S1.11c2 with its letterhead, English and Urdu blocks and preview), made as the person who asked and only for results that person
/// may read with the salary class. A regeneration is a new version: the earlier one is marked superseded and kept (FR-XM-05).
/// </summary>
internal sealed class PayslipGenerator(HrmDbContext db, IClock clock, ICurrentActor actor, ITemplateDocuments templates, PayslipFiles files, PayslipAccess access)
{
    public static readonly string[] FinalRunStatuses = ["locked", "paid", "posted", "closed"];

    /// <summary>The company's active payslip template (its own, else the one for every company), the early salary slip's for an early run (S1.82a); null when there is none.</summary>
    public Task<TemplateView?> TemplateAsync(Guid companyId, string runKind, CancellationToken ct) =>
        templates.FindActiveAsync(runKind == PayRunKinds.EarlySalary ? PayslipEvents.EarlyTemplateCode : PayslipEvents.TemplateCode, "en", PayslipEvents.OwnerType, companyId, ct);

    /// <summary>
    /// The next result ids of a run after the cursor <paramref name="after"/> in id order (at most <paramref name="take"/>): those without a current payslip, or every one when regenerating. Excluded and
    /// cancelled employees have none, nor has a reversed result (review S1.39b finding 9: its payslip was withdrawn; the correction run's result gets one). The order and the comparison are the database's, so a cursor never skips or repeats a result.
    /// </summary>
    public async Task<List<Guid>> NextAsync(Guid runId, Guid? employmentId, bool regenerate, Guid after, int take, CancellationToken ct) =>
        await db.Database.SqlQuery<Guid>($"""
            select r.id as "Value" from hrm.pay_results r
            join hrm.pay_run_employees e on e.pay_run_id = r.pay_run_id and e.employment_id = r.employment_id
            where r.pay_run_id = {runId} and e.status not in ('excluded', 'cancelled')
              and not exists (select 1 from hrm.pay_result_reversals v where v.result_id = r.id)
              and ({employmentId}::uuid is null or r.employment_id = {employmentId})
              and r.id > {after}
              and ({regenerate} or not exists (select 1 from hrm.payslips p where p.result_id = r.id and p.status = 'generated'))
            order by r.id limit {take}
            """).ToListAsync(ct).ConfigureAwait(false);

    /// <summary>Renders the PDF of one result (outside any transaction: the file store commits on its own); null when the caller may not read this result.</summary>
    public async Task<MadeSlip?> RenderAsync(Guid resultId, TemplateView template, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(template);
        var result = await db.Set<PayResult>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == resultId, ct).ConfigureAwait(false);
        if (result is null || !await access.CanSeeAllAsync(result, ct).ConfigureAwait(false))
        {
            return null;
        }

        files.Allow(result.Id);
        try
        {
            var info = await templates.GenerateAsync(new GenerateRequest(template.Id, result.Id), ct).ConfigureAwait(false);
            if (info.FileId is not { } fileId)
            {
                throw new TemplateDocumentException(TemplateErrors.FormatNotSupported);
            }

            var checksum = (await db.Database.SqlQuery<string>($"select checksum as \"Value\" from doc.files where id = {fileId}").ToListAsync(ct).ConfigureAwait(false)).FirstOrDefault() ?? string.Empty;
            return new MadeSlip(result, fileId, checksum, template.Language, template.Id);
        }
        finally
        {
            files.Revoke(result.Id);
        }
    }

    /// <summary>Writes the payslip rows of made PDFs, superseding earlier current ones (the notice goes out through the job <c>hrm.payslips_email</c>).</summary>
    public async Task SaveAsync(IReadOnlyList<MadeSlip> made, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(made);
        var now = clock.UtcNow;
        var user = actor.UserId;
        foreach (var m in made)
        {
            var existing = await db.Set<Payslip>().Where(p => p.ResultId == m.Result.Id).ToListAsync(ct).ConfigureAwait(false);
            foreach (var old in existing.Where(p => p.Status == "generated"))
            {
                old.Status = "superseded";
                old.SupersededAt = now;
                EmploymentApplier.Bump(old, now, user);
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false); // the older version is superseded before the new one takes its place (one current version per result)
            var slip = new Payslip
            {
                Id = Guid.CreateVersion7(now), CompanyId = m.Result.CompanyId, ResultId = m.Result.Id, EmploymentId = m.Result.EmploymentId, PayRunId = m.Result.PayRunId, PayPeriodId = m.Result.PayPeriodId,
                Version = (existing.Count == 0 ? 0 : existing.Max(p => p.Version)) + 1, Language = m.Language, TemplateId = m.TemplateId, FileId = m.FileId, FileChecksum = m.Checksum,
                GeneratedAt = now, GeneratedBy = user, Status = "generated", CreatedAt = now, CreatedBy = user, UpdatedAt = now, UpdatedBy = user,
            };
            db.Add(slip);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
    }
}
