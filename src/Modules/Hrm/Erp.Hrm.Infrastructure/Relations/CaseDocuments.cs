using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Relations;

/// <summary>
/// The data of a case document (slice S1.72b Build item 8; FR-HRM-ERL-02; S1.24b template facility, entity <c>hrm.case_notes</c>): one note of the case (a show-cause
/// or hearing notice, a hearing record, a decision or an appeal) with the case's number, type, stage, the parties' names and employee numbers, the notice's reply date,
/// the hearing's time and place and the decided outcome with the proposal's reasons. Loaded only for an owner of the case, and never for a purged case, so a template
/// cannot be used to read a case one may not see. The case's own fields are under <c>matter</c> (<c>case</c> is a keyword of the template language, Scriban). Party names and the note's text are personal fields: every printed document is in the access log.
/// </summary>
internal sealed class CaseNoteTemplateData(HrmDbContext db, IServiceProvider services, IOrgStructure org, IFieldEncryptorProvider keys, EmploymentApplier applier) : ITemplateDataProvider
{
    public string EntityType => CaseNames.NoteEntity;

    public IReadOnlyList<TemplateFieldDefinition> Fields { get; } =
    [
        new("company.name", "text", TemplateFieldClasses.General),
        new("matter.number", "text", TemplateFieldClasses.General),
        new("matter.kind", "text", TemplateFieldClasses.General),
        new("matter.type", "text", TemplateFieldClasses.General),
        new("matter.type_ur", "text", TemplateFieldClasses.General),
        new("matter.stage", "text", TemplateFieldClasses.General),
        new("matter.stage_ur", "text", TemplateFieldClasses.General),
        new("matter.opened_on", "date", TemplateFieldClasses.General),
        new("note.kind", "text", TemplateFieldClasses.General),
        new("note.date", "date", TemplateFieldClasses.General),
        new("note.text", "text", TemplateFieldClasses.Personal),
        new("note.to", "text", TemplateFieldClasses.General),
        new("note.reply_due", "date", TemplateFieldClasses.General),
        new("note.held_at", "date", TemplateFieldClasses.General),
        new("note.held_time", "text", TemplateFieldClasses.General),
        new("note.place", "text", TemplateFieldClasses.General),
        new("respondent.name", "text", TemplateFieldClasses.Personal),
        new("respondent.employee_no", "text", TemplateFieldClasses.General),
        new("complainant.name", "text", TemplateFieldClasses.Personal),
        new("complainant.employee_no", "text", TemplateFieldClasses.General),
        new("outcome.code", "text", TemplateFieldClasses.General),
        new("outcome.name", "text", TemplateFieldClasses.General),
        new("outcome.name_ur", "text", TemplateFieldClasses.General),
        new("outcome.reasons", "text", TemplateFieldClasses.Personal),
    ];

    public async Task<TemplateData?> LoadAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        var note = await db.Set<CaseNote>().AsNoTracking().FirstOrDefaultAsync(n => n.Id == ownerId, ct).ConfigureAwait(false);
        var c = note is null ? null : await db.Set<Case>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == note.CaseId, ct).ConfigureAwait(false);
        if (note is null || c is null || c.PurgedAt is not null || note.PurgedAt is not null || !CaseNoteKinds.Documentable.Contains(note.Kind))
        {
            return null;
        }

        var access = await ((CaseService)services.GetRequiredService<ICaseService>()).AccessAsync(c, ct).ConfigureAwait(false);
        if (!access.IsOwner)
        {
            return null; // printed only by an owner of the case (BR-14)
        }

        var enc = await keys.GetAsync(ct).ConfigureAwait(false);
        if (!CaseNoteRows.Printable(note, enc))
        {
            return null; // a refused, returned or cancelled decision is never printed as decided (review S1.72 part b M1)
        }

        var type = await db.Set<CaseType>().AsNoTracking().FirstAsync(t => t.Id == c.TypeId, ct).ConfigureAwait(false);
        var config = CaseTypeRows.Config(type);
        var zone = await applier.ZoneAsync(c.CompanyId, ct).ConfigureAwait(false);
        DateTime? Day(DateTimeOffset? at) => at is { } a ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(a, zone).DateTime).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) : null;
        using var body = JsonDocument.Parse(CaseSeal.Open(enc, note.Body, CaseNames.NoteBodyPurpose));
        var root = body.RootElement;
        string? Text(string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        DateTimeOffset? Time(string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.TryGetDateTimeOffset(out var t) ? t : null;

        // A decision letter prints the outcome and the reasons the owner proposed (the proposal note before the decision).
        var outcomeCode = note.Kind == CaseNoteKinds.Decision ? Text("outcome") : c.Outcome;
        string? reasons = null;
        if (note.Kind == CaseNoteKinds.Decision)
        {
            var proposal = await db.Set<CaseNote>().AsNoTracking().Where(n => n.CaseId == c.Id && n.Kind == CaseNoteKinds.Proposal && n.Seq < note.Seq && n.PurgedAt == null)
                .OrderByDescending(n => n.Seq).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (proposal is not null)
            {
                using var p = JsonDocument.Parse(CaseSeal.Open(enc, proposal.Body, CaseNames.NoteBodyPurpose));
                reasons = p.RootElement.TryGetProperty("reasons", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            }
        }

        var outcome = config.Outcomes.FirstOrDefault(o => o.Code == outcomeCode);
        var held = Time("heldAt");
        var stage = config.Stage(c.Stage);
        var companies = await org.FindAsync(OrgRecordKind.Company, [c.CompanyId], ct).ConfigureAwait(false);
        return new TemplateData(c.CompanyId, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["company"] = new Dictionary<string, object?> { ["name"] = companies.Count > 0 && companies[0].Name.TryGetValue("en", out var en) ? en : string.Empty },
            ["matter"] = new Dictionary<string, object?>
            {
                ["number"] = c.CaseNo,
                ["kind"] = c.Kind,
                ["type"] = Name(type.NameI18n.RootElement, "en"),
                ["type_ur"] = Name(type.NameI18n.RootElement, "ur"),
                ["stage"] = stage?.Name.GetValueOrDefault("en"),
                ["stage_ur"] = stage?.Name.GetValueOrDefault("ur"),
                ["opened_on"] = Day(c.OpenedAt),
            },
            ["note"] = new Dictionary<string, object?>
            {
                ["kind"] = note.Kind,
                ["date"] = Day(note.CapturedAt),
                ["text"] = Text("text") ?? Text("comment") ?? string.Empty,
                ["to"] = Text("to"),
                ["reply_due"] = Day(Time("replyDueAt")),
                ["held_at"] = Day(held),
                ["held_time"] = held is { } h ? TimeZoneInfo.ConvertTime(h, zone).ToString("HH:mm", CultureInfo.InvariantCulture) : null,
                ["place"] = Text("place"),
            },
            ["respondent"] = await PartyAsync(c.RespondentEmploymentId, ct).ConfigureAwait(false),
            ["complainant"] = await PartyAsync(c.ComplainantEmploymentId, ct).ConfigureAwait(false),
            ["outcome"] = new Dictionary<string, object?>
            {
                ["code"] = outcomeCode,
                ["name"] = outcome?.Name.GetValueOrDefault("en"),
                ["name_ur"] = outcome?.Name.GetValueOrDefault("ur"),
                ["reasons"] = reasons,
            },
        });
    }

    private async Task<Dictionary<string, object?>> PartyAsync(Guid? employment, CancellationToken ct)
    {
        if (employment is not { } id)
        {
            return new Dictionary<string, object?> { ["name"] = null, ["employee_no"] = null };
        }

        var who = await (from e in db.Set<Employment>().AsNoTracking()
                         join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                         where e.Id == id
                         select new { e.EmployeeNo, p.FirstName, p.LastName }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return new Dictionary<string, object?>
        {
            ["name"] = who is null ? null : string.IsNullOrWhiteSpace(who.LastName) ? who.FirstName : who.FirstName + " " + who.LastName,
            ["employee_no"] = who?.EmployeeNo,
        };
    }

    private static string? Name(JsonElement names, string language) =>
        names.ValueKind == JsonValueKind.Object && names.TryGetProperty(language, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>
/// The files of a case note (owner type <c>hrm.case_notes</c>; S1.72b Build item 8): the documents made from it. Read by whoever may read the case; stored only by an
/// owner (the document service prints as the owner) while the case is not purged. Every file is sensitive and is put on the case's legal hold when it is made.
/// </summary>
internal sealed class CaseNoteFileOwner(HrmDbContext db, IServiceProvider services) : IAttachmentOwner, ISensitiveFilesOwner
{
    public string OwnerType => CaseNames.NoteEntity;

    public bool FilesAreSensitive => true;

    public async Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var note = await db.Set<CaseNote>().AsNoTracking().FirstOrDefaultAsync(n => n.Id == ownerId, cancellationToken).ConfigureAwait(false);
        var c = note is null ? null : await db.Set<Case>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == note.CaseId, cancellationToken).ConfigureAwait(false);
        if (c is null)
        {
            return null;
        }

        var access = await ((CaseService)services.GetRequiredService<ICaseService>()).AccessAsync(c, cancellationToken).ConfigureAwait(false);
        return access.MayRead ? new AttachmentOwnerAccess(c.CompanyId, true, access.IsOwner && c.PurgedAt is null, true) : null;
    }
}
