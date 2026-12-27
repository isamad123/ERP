using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Itg;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Journal;

/// <summary>
/// The payroll journal export for HR (slice S1.45, FR-HRM-PAY-30, FR-XM-27, FR-XM-05, -06): checks the caller's permission and the company's data scope, then asks the kernel's
/// journal service. Export is on demand after the finalize (Q4); a run's export marks it posted through <see cref="IPayRunStages"/> (a run exported before it is paid stays
/// posted and records the payment later). Nothing is posted anywhere else: the file is the hand-over.
/// </summary>
internal sealed class PayJournalService(HrmDbContext db, ICurrentActor actor, IPermissionChecker permissions, IDataScopeFilter scope, IJournalExports journals, IPayRunStages stages) : IPayJournalService
{
    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> WaitingAsync(Guid companyId, CancellationToken cancellationToken)
    {
        if (await RefuseAsync(JournalPermissions.Read, companyId, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            return refusal;
        }

        var waiting = await journals.WaitingAsync(companyId, null, null, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { events = waiting.Select(Event), formats = await journals.FormatsAsync(cancellationToken).ConfigureAwait(false) });
    }

    public async Task<PeopleResult> PreviewAsync(Guid companyId, IReadOnlyList<Guid> eventIds, CancellationToken cancellationToken)
    {
        if (await RefuseAsync(JournalPermissions.Read, companyId, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            return refusal;
        }

        return await GuardAsync(async () => new PeopleResult(PeopleOutcome.Done, Body: Preview(await journals.PreviewAsync(companyId, eventIds, cancellationToken).ConfigureAwait(false)))).ConfigureAwait(false);
    }

    public async Task<PeopleResult> ExportAsync(Guid companyId, IReadOnlyList<Guid> eventIds, string? format, CancellationToken cancellationToken)
    {
        if (await RefuseAsync(JournalPermissions.Export, companyId, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            return refusal;
        }

        if (string.IsNullOrWhiteSpace(format))
        {
            return PeopleResult.Invalid(JournalCodesHrm.FormatRequired);
        }

        return await GuardAsync(async () => new PeopleResult(PeopleOutcome.Done,
            Body: Export(await journals.ExportAsync(companyId, eventIds, format, actor.UserId, cancellationToken).ConfigureAwait(false)))).ConfigureAwait(false);
    }

    public async Task<PeopleResult> HistoryAsync(Guid companyId, int limit, CancellationToken cancellationToken)
    {
        if (await RefuseAsync(JournalPermissions.Read, companyId, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            return refusal;
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { items = (await journals.HistoryAsync(companyId, limit, cancellationToken).ConfigureAwait(false)).Select(Export) });
    }

    public async Task<PayJournalFileAnswer> FileAsync(Guid companyId, Guid exportId, CancellationToken cancellationToken)
    {
        if (await RefuseAsync(JournalPermissions.Export, companyId, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            return new PayJournalFileAnswer(refusal, null);
        }

        try
        {
            return new PayJournalFileAnswer(null, await journals.ReadFileAsync(companyId, exportId, cancellationToken).ConfigureAwait(false));
        }
        catch (JournalException e)
        {
            return new PayJournalFileAnswer(Refused(e), null);
        }
    }

    public async Task<PeopleResult> ReverseAsync(Guid companyId, Guid eventId, CancellationToken cancellationToken)
    {
        if (await RefuseAsync(JournalPermissions.Reverse, companyId, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            return refusal;
        }

        return await GuardAsync(async () =>
        {
            var r = await journals.ReverseAsync(companyId, eventId, actor.UserId, cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: new { eventId = r.EventId, postingVersion = r.PostingVersion });
        }).ConfigureAwait(false);
    }

    public async Task<PeopleResult> RunAsync(Guid runId, CancellationToken cancellationToken)
    {
        var (run, refusal) = await FindRunAsync(runId, JournalPermissions.Read, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        var events = await journals.EventsOfAsync(run!.CompanyId, JournalCodesHrm.SourceModule, runId, cancellationToken).ConfigureAwait(false);
        var waiting = events.Where(e => !e.Superseded && e.ExportId is null && e.FactCount > 0).Select(e => e.Id).ToList();
        object? preview = null;
        if (waiting.Count > 0)
        {
            preview = Preview(await journals.PreviewAsync(run.CompanyId, waiting, cancellationToken).ConfigureAwait(false));
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { runId, status = run.Status, events = events.Select(Event), preview, formats = await journals.FormatsAsync(cancellationToken).ConfigureAwait(false) });
    }

    public async Task<PeopleResult> ExportRunAsync(Guid runId, string? format, CancellationToken cancellationToken)
    {
        var (run, refusal) = await FindRunAsync(runId, JournalPermissions.Export, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        if (string.IsNullOrWhiteSpace(format))
        {
            return PeopleResult.Invalid(JournalCodesHrm.FormatRequired);
        }

        if (run!.Status is not ("locked" or "paid" or "posted" or "closed"))
        {
            return PeopleResult.Conflict(JournalCodesHrm.RunNotFinalized, new Dictionary<string, object?> { ["status"] = run.Status });
        }

        var events = await journals.EventsOfAsync(run.CompanyId, JournalCodesHrm.SourceModule, runId, cancellationToken).ConfigureAwait(false);
        var waiting = events.Where(e => !e.Superseded && e.ExportId is null && e.FactCount > 0).Select(e => e.Id).ToList();
        if (waiting.Count == 0)
        {
            return PeopleResult.Conflict(JournalCodesHrm.RunNoEvent);
        }

        return await GuardAsync(async () =>
        {
            var export = await journals.ExportAsync(run.CompanyId, waiting, format, actor.UserId, cancellationToken).ConfigureAwait(false);
            // The file is made first and kept; if the stage move is refused the same call finds the same file and tries again.
            var posted = await stages.MarkPostedAsync(runId, export.Id, actor.UserId, null, cancellationToken).ConfigureAwait(false);
            return posted.Refused
                ? PeopleResult.Conflict(posted.ErrorKey!, new Dictionary<string, object?> { ["status"] = posted.Status, ["exportId"] = export.Id })
                : new PeopleResult(PeopleOutcome.Done, Body: new { export = Export(export), runStatus = posted.Status, posted = posted.Changed });
        }).ConfigureAwait(false);
    }

    private async Task<(PayRun? Run, PeopleResult? Refusal)> FindRunAsync(Guid runId, string permission, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.Forbidden());
        }

        var run = await db.Set<PayRun>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId, ct).ConfigureAwait(false);
        return run is null || !await scope.AllowsActionAsync(run, PayRunAccess.Scope, permission, Source, ct).ConfigureAwait(false) ? (null, PeopleResult.NotFound) : (run, null);
    }

    private async Task<PeopleResult?> RefuseAsync(string permission, Guid companyId, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        return companyId == Guid.Empty ? PeopleResult.Invalid(JournalCodesHrm.CompanyRequired)
            : await scope.AllowsActionAsync(new PayRun { CompanyId = companyId }, PayRunAccess.Scope, permission, Source, ct).ConfigureAwait(false) ? null : PeopleResult.NotFound;
    }

    private static async Task<PeopleResult> GuardAsync(Func<Task<PeopleResult>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (JournalException e)
        {
            return Refused(e);
        }
    }

    private static PeopleResult Refused(JournalException e)
    {
        var extensions = e.Detail is null ? null : new Dictionary<string, object?> { ["detail"] = e.Detail };
        return e.Status switch
        {
            404 => new PeopleResult(PeopleOutcome.NotFound, e.ErrorKey, Extensions: extensions),
            409 => PeopleResult.Conflict(e.ErrorKey, extensions),
            _ => new PeopleResult(PeopleOutcome.Invalid, e.ErrorKey, Extensions: extensions),
        };
    }

    private static object Event(AccountingEventView e) => new
    {
        id = e.Id, companyId = e.CompanyId, sourceType = e.SourceType, sourceId = e.SourceId, reference = e.Reference, version = e.PostingVersion, date = e.EventDate, currency = e.CurrencyCode,
        total = e.TotalDebit, factCount = e.FactCount, supersedesId = e.SupersedesEventId, superseded = e.Superseded, exportId = e.ExportId, createdAt = e.CreatedAt,
    };

    private static object Preview(JournalPreview p) => new
    {
        lines = p.Lines, unmapped = p.Unmapped, totalDebit = p.TotalDebit, totalCredit = p.TotalCredit, balanced = p.Balanced, complete = p.Complete, exportable = p.Exportable,
    };

    private static object Export(JournalExportView e) => new
    {
        id = e.Id, companyId = e.CompanyId, format = e.Format, periodFrom = e.PeriodFrom, periodTo = e.PeriodTo, eventCount = e.EventCount, lineCount = e.LineCount, totalDebit = e.TotalDebit,
        currency = e.CurrencyCode, checksum = e.Checksum, status = e.Status, createdBy = e.CreatedBy, createdAt = e.CreatedAt, reused = e.Reused,
    };
}
