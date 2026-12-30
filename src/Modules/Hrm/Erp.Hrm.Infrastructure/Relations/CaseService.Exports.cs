using System.Globalization;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Relations;

/// <summary>
/// Exports of a case's record (slice S1.72b Build item 12; BR-14 "exports are restricted", FR-XM-32): only an owner or a designated auditor asks, always with a
/// case-specific reason; the export waits for another person who may read the case as owner, designated auditor or team auditor (never the requester), and is made only
/// then: a CSV whose first lines are the watermark (case number, who asked, who approved, when, the reason) followed by the summary and every note in number order.
/// The file belongs to the export (owner type <c>hrm.case_exports</c>, sensitive), only the requester reads it, and only until it expires
/// (<c>hrm.erl.case_export_days</c>). Nothing goes through the kernel's export centre, so no administrator's export log or approval inbox learns that the case exists.
/// </summary>
internal sealed partial class CaseService
{
    public const string ExportForbidden = "errors.hrm.case.export_forbidden";
    public const string ExportOwnRequest = "errors.hrm.case.export_own_request";
    public const string ExportDecided = "errors.hrm.case.export_decided";

    /// <summary>Who may ask for or decide an export: an owner, a designated auditor or a team member of role auditor.</summary>
    internal static bool MayExport(CaseAccessFacts access) => access.IsOwner || access.Auditor || access.Roles.Contains(CaseRoles.Auditor);

    public async Task<PeopleResult> RequestExportAsync(Guid id, CaseExportRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > MaxPurpose)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [ReasonRequired] });
        }

        return await InCaseAsync(id, async (access, tx, ct) =>
        {
            if (!MayExport(access))
            {
                return PeopleResult.Forbidden(ExportForbidden);
            }

            if (PurposeCheck(access, request.Purpose) is { } refusal)
            {
                return refusal;
            }

            var c = access.Case;
            if (c.PurgedAt is not null)
            {
                return PeopleResult.Invalid(Purged);
            }

            var now = CaseChain.Micro(clock.UtcNow);
            var row = new CaseExport
            {
                Id = Guid.CreateVersion7(now),
                CompanyId = c.CompanyId,
                CaseId = c.Id,
                RequestedBy = actor.UserId,
                RequestedAt = now,
                Reason = reason,
                Status = "awaiting_approval",
                CreatedAt = now,
                CreatedBy = actor.UserId,
                UpdatedAt = now,
                UpdatedBy = actor.UserId,
            };
            db.Add(row);
            var deciders = await CaseEvents.MembersAsync(db, c.Id, [CaseRoles.Owner, CaseRoles.Auditor], ct).ConfigureAwait(false);
            CaseEvents.Notify(db, CaseNames.AttentionEvent, c, deciders, now, actor.UserId);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: new { id = row.Id, status = row.Status });
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> ExportsAsync(Guid id, string? purpose, CancellationToken cancellationToken)
    {
        if (await ReadableAsync(id, cancellationToken).ConfigureAwait(false) is not { } access)
        {
            return PeopleResult.NotFound;
        }

        if (!MayExport(access))
        {
            return PeopleResult.Forbidden(ExportForbidden);
        }

        if (PurposeCheck(access, purpose) is { } refusal)
        {
            return refusal;
        }

        var now = clock.UtcNow;
        var rows = await db.Set<CaseExport>().AsNoTracking().Where(e => e.CaseId == id).OrderByDescending(e => e.RequestedAt).ThenBy(e => e.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        await LogReadAsync(access, ["exports"], rows.Count, purpose, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            items = rows.Select(e => new
            {
                id = e.Id,
                requestedBy = e.RequestedBy,
                requestedAt = e.RequestedAt,
                reason = e.Reason,
                status = e.Status,
                decidedBy = e.DecidedBy,
                decidedAt = e.DecidedAt,
                decisionNote = e.DecisionNote,
                expiresAt = e.ExpiresAt,
                rowCount = e.RowCount,

                // The file is the requester's alone, while it has not expired.
                fileId = e.RequestedBy == actor.UserId && e.Status == "approved" && e.ExpiresAt > now ? e.FileId : null,
                mine = e.RequestedBy == actor.UserId,
            }).ToList(),
        });
    }

    public async Task<PeopleResult> DecideExportAsync(Guid id, Guid exportId, CaseExportDecision decision, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(decision);
        if (decision.Approve is not { } approve)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["approve"] = ["errors.data.required"] });
        }

        var note = decision.Note?.Trim();
        if (note is { Length: > MaxPurpose } || (!approve && string.IsNullOrEmpty(note)))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["note"] = [ReasonRequired] });
        }

        if (await ReadableAsync(id, cancellationToken).ConfigureAwait(false) is not { } access)
        {
            return PeopleResult.NotFound;
        }

        if (!MayExport(access))
        {
            return PeopleResult.Forbidden(ExportForbidden);
        }

        if (PurposeCheck(access, decision.Purpose) is { } refusal)
        {
            return refusal;
        }

        var row = await db.Set<CaseExport>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == exportId && e.CaseId == id, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return PeopleResult.NotFound;
        }

        if (await OwnEmployment.SameAsync(db, row.RequestedBy, actor.UserId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(ExportOwnRequest); // FR-XM-32: never the person who asked
        }

        if (row.Status != "awaiting_approval" || access.Case.PurgedAt is not null)
        {
            return PeopleResult.Invalid(ExportDecided);
        }

        // The file is made and stored before the decision is written (the file store works on its own connection); the owner of the file lets only an eligible second
        // person store it while the export waits.
        AttachmentInfo? file = null;
        var rowsWritten = 0;
        if (approve)
        {
            var (content, count) = await BuildExportAsync(access.Case, row, actor.UserId, cancellationToken).ConfigureAwait(false);
            rowsWritten = count;
            file = await uploader.UploadAsync(new AttachmentUpload(CaseNames.ExportOwnerType, row.Id,
                string.Create(CultureInfo.InvariantCulture, $"export-{clock.UtcNow:yyyyMMdd}.csv"), content, null, null, true, null), cancellationToken).ConfigureAwait(false);
        }

        var days = (await settings.GetAsync(Erp.Hrm.Contracts.Generated.HrmSettingKeys.HrmErlCaseExportDays, new SettingContext(access.Case.CompanyId, null), cancellationToken).ConfigureAwait(false)).Value;
        return await InCaseAsync(id, async (inner, tx, ct) =>
        {
            var export = await db.Set<CaseExport>().FirstAsync(e => e.Id == exportId, ct).ConfigureAwait(false);
            if (export.Status != "awaiting_approval")
            {
                return PeopleResult.Invalid(ExportDecided);
            }

            var now = CaseChain.Micro(clock.UtcNow);
            export.Status = approve ? "approved" : "refused";
            export.DecidedBy = actor.UserId;
            export.DecidedAt = now;
            export.DecisionNote = string.IsNullOrEmpty(note) ? null : note;
            if (approve)
            {
                export.FileId = file!.Id;
                export.ExpiresAt = now.AddDays(days.ValueKind == System.Text.Json.JsonValueKind.Number && days.TryGetInt32(out var d) && d > 0 ? d : 1);
                export.RowCount = rowsWritten;

                // Every export of case content is in the access log with the case-specific reason (BR-14).
                await accessLog.RecordAsync(CaseNames.Resource, inner.Case.Id, ["summary", "notes"], "export", rowsWritten, export.Reason,
                    "case:" + inner.Case.Id.ToString("D") + ";as:" + inner.ViewAs + ";export:" + export.Id.ToString("D"), ct).ConfigureAwait(false);
            }

            EmploymentApplier.Bump(export, now, actor.UserId);
            CaseEvents.Notify(db, CaseNames.AttentionEvent, inner.Case, [export.RequestedBy], now, actor.UserId);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { id = export.Id, status = export.Status, expiresAt = export.ExpiresAt, rowCount = export.RowCount });
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The watermarked CSV of the case's record: the summary as row 0, then every note (purged texts empty).</summary>
    private async Task<(byte[] Content, int Rows)> BuildExportAsync(Case c, CaseExport export, Guid approver, CancellationToken ct)
    {
        var enc = await keys.GetAsync(ct).ConfigureAwait(false);
        var notes = await db.Set<CaseNote>().AsNoTracking().Where(n => n.CaseId == c.Id).OrderBy(n => n.Seq).ToListAsync(ct).ConfigureAwait(false);
        var people = notes.Where(n => n.AuthorUserId is not null).Select(n => n.AuthorUserId!.Value).Concat([export.RequestedBy, approver]).Distinct().ToList();
        var names = await (from e in db.Set<Employment>().AsNoTracking()
                           join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                           where e.UserRef != null && people.Contains(e.UserRef.Value)
                           select new { User = e.UserRef!.Value, p.FirstName, p.LastName }).ToListAsync(ct).ConfigureAwait(false);
        string Who(Guid? user) => user is not { } u ? "-" : names.FirstOrDefault(n => n.User == u) is { } n ? Display(n.FirstName, n.LastName) : u.ToString("D");

        var now = clock.UtcNow;
        var watermark = new List<string>
        {
            "CONFIDENTIAL case record " + c.CaseNo + " (" + c.Kind + "; " + c.Confidentiality + ")",
            "Requested by " + Who(export.RequestedBy) + " at " + CaseExportCsv.Time(export.RequestedAt),
            "Approved by " + Who(approver) + " at " + CaseExportCsv.Time(now),
            "Reason: " + export.Reason,
            "Export " + export.Id.ToString("D") + ": every copy is traceable to this export; share only for the reason above",
        };
        var rows = new List<IReadOnlyList<string?>>
        {
            new[] { "0", "summary", CaseExportCsv.Time(c.OpenedAt), c.Source == "anonymous" ? "anonymous" : Who(c.OpenedBy),
                c.PurgedAt is null ? CaseSeal.Open(enc, c.Summary, CaseNames.SummaryPurpose) : null, null, null },
        };
        foreach (var n in notes)
        {
            rows.Add([n.Seq.ToString(CultureInfo.InvariantCulture), n.Kind, CaseExportCsv.Time(n.CapturedAt), n.AuthorUserId is null ? (c.Source == "anonymous" ? "reporter" : "system") : Who(n.AuthorUserId),
                n.PurgedAt is null ? CaseSeal.Open(enc, n.Body, CaseNames.NoteBodyPurpose) : null, string.Join(';', CaseNoteRows.FileIds(n)), Convert.ToHexStringLower(n.Hash)]);
        }

        return (CaseExportCsv.Build(watermark, rows), rows.Count);
    }
}

/// <summary>
/// The file of an approved case export (owner type <c>hrm.case_exports</c>; S1.72b Build item 12): read only by the person who asked, while it has not expired and the
/// case is not purged; stored only by an eligible second person while the export waits (who may read the case anyway; the file service asks for both). Every file is sensitive, so every download is in the access log.
/// </summary>
internal sealed class CaseExportFileOwner(HrmDbContext db, IServiceProvider services, Erp.BuildingBlocks.Application.Security.ICurrentActor me, Erp.BuildingBlocks.Domain.Time.IClock clock) : IAttachmentOwner, ISensitiveFilesOwner
{
    public string OwnerType => CaseNames.ExportOwnerType;

    public bool FilesAreSensitive => true;

    public async Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var export = await db.Set<CaseExport>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == ownerId, cancellationToken).ConfigureAwait(false);
        var c = export is null ? null : await db.Set<Case>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == export.CaseId, cancellationToken).ConfigureAwait(false);
        if (export is null || c is null || c.PurgedAt is not null)
        {
            return null;
        }

        if (export.RequestedBy == me.UserId)
        {
            var readable = export.Status == "approved" && export.ExpiresAt > clock.UtcNow;
            return readable ? new AttachmentOwnerAccess(c.CompanyId, true, false, true) : null;
        }

        var access = await ((CaseService)services.GetRequiredService<ICaseService>()).AccessAsync(c, cancellationToken).ConfigureAwait(false);
        return access.MayRead && CaseService.MayExport(access) && export.Status == "awaiting_approval" ? new AttachmentOwnerAccess(c.CompanyId, true, true, true) : null;
    }
}
