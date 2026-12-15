using System.Text;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Relations;

/// <summary>Reading a case type's configuration from its row.</summary>
internal static class CaseTypeRows
{
    public static CaseTypeConfig Config(CaseType type)
    {
        ArgumentNullException.ThrowIfNull(type);
        var (config, _) = CaseTypeConfig.Read(type.Stages.RootElement, type.Outcomes.RootElement, type.Routing.RootElement, type.Confidentiality);
        return config ?? throw new InvalidOperationException($"Case type {type.Code} version {type.VersionNo} holds a configuration that no longer reads.");
    }
}

/// <summary>
/// The company calendar a stage deadline is counted on (Build item 4; R-1196): the company's time zone (<c>org.time_zone</c>), its weekly off days
/// (<c>org.weekly_off_days</c>, as approval time limits read them) and the public and religious holidays of its holiday calendar (<see cref="IHolidayCalendars"/>).
/// </summary>
internal sealed class CaseCalendar(EmploymentApplier applier, ISettings settings, IHolidayCalendars calendars)
{
    private static readonly Dictionary<string, DayOfWeek> Weekdays = new(StringComparer.Ordinal)
    {
        ["monday"] = DayOfWeek.Monday,
        ["tuesday"] = DayOfWeek.Tuesday,
        ["wednesday"] = DayOfWeek.Wednesday,
        ["thursday"] = DayOfWeek.Thursday,
        ["friday"] = DayOfWeek.Friday,
        ["saturday"] = DayOfWeek.Saturday,
        ["sunday"] = DayOfWeek.Sunday,
    };

    private static readonly string[] CountedHolidayKinds = ["public", "religious"];

    public async Task<DateTimeOffset?> DueAtAsync(Guid companyId, DateTimeOffset entered, CaseStage stage, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stage);
        if (stage.DeadlineDays is not { } days)
        {
            return null;
        }

        var zone = await applier.ZoneAsync(companyId, ct).ConfigureAwait(false);
        var off = new HashSet<DayOfWeek>();
        var holidays = new HashSet<DateOnly>();
        if (stage.DeadlineBasis == CaseTypeConfig.Working)
        {
            var value = (await settings.GetAsync("org.weekly_off_days", new SettingContext(companyId, null), ct).ConfigureAwait(false)).Value;
            if (value.ValueKind == JsonValueKind.Array)
            {
                foreach (var d in value.EnumerateArray())
                {
                    if (d.ValueKind == JsonValueKind.String && Weekdays.TryGetValue(d.GetString()!, out var w))
                    {
                        off.Add(w);
                    }
                }
            }
            else
            {
                off.UnionWith([DayOfWeek.Saturday, DayOfWeek.Sunday]); // the kernel's default of the setting (S1.10 ruling Q9)
            }

            if (await calendars.CalendarOfAsync(companyId, null, ct).ConfigureAwait(false) is { } calendar)
            {
                var first = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(entered, zone).DateTime);
                var last = first.AddDays(Math.Min(CaseDeadlines.MaxDaysSearched, (days * 3) + 60));
                foreach (var h in await calendars.HolidaysAsync(calendar, first, last, ct).ConfigureAwait(false))
                {
                    if (CountedHolidayKinds.Contains(h.Kind, StringComparer.Ordinal))
                    {
                        holidays.Add(h.Date);
                    }
                }
            }
        }

        return CaseDeadlines.DueAt(entered, stage, zone, off, holidays);
    }
}

/// <summary>Sealing a case's summary and notes with the customer's data key.</summary>
internal static class CaseSeal
{
    public static byte[] Seal(IFieldEncryptor enc, string text, string purpose) => enc.Encrypt(Encoding.UTF8.GetBytes(text), purpose);

    public static string Open(IFieldEncryptor enc, byte[] sealedText, string purpose) => Encoding.UTF8.GetString(enc.Decrypt(sealedText, purpose));
}

/// <summary>
/// The outbox events of a case (ids and codes only) and its neutral notices (Build item 6): one <see cref="CaseNames.AttentionEvent"/> or
/// <see cref="CaseNames.DeadlineEvent"/> per member user, carrying the case number and a link only, never a party's name, a summary or a reason.
/// </summary>
internal static class CaseEvents
{
    public static void Raise(HrmDbContext db, string type, Case c, DateTimeOffset now, Guid actor, IReadOnlyDictionary<string, object?>? extra = null)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["case_id"] = c.Id,
            ["case_no"] = c.CaseNo,
            ["company_id"] = c.CompanyId,
            ["status"] = c.Status,
            ["link"] = "/cases/" + c.Id.ToString("D"),
        };
        foreach (var (k, v) in extra ?? new Dictionary<string, object?>())
        {
            payload[k] = v;
        }

        db.Add(new OutboxMessage
        {
            Id = Guid.CreateVersion7(now),
            OccurredAt = now,
            EventType = type,
            AggregateType = CaseNames.AggregateType,
            AggregateId = c.Id,
            Payload = JsonSerializer.SerializeToDocument(payload, JsonSerializerOptions.Web),
            Headers = JsonSerializer.SerializeToDocument(new { actor }, JsonSerializerOptions.Web),
        });
    }

    /// <summary>The neutral notice to each named user (the actor is never told of their own action).</summary>
    public static void Notify(HrmDbContext db, string type, Case c, IEnumerable<Guid> users, DateTimeOffset now, Guid actor, bool includeActor = false)
    {
        foreach (var user in users.Distinct().Where(u => includeActor || u != actor))
        {
            Raise(db, type, c, now, actor, new Dictionary<string, object?> { ["user_id"] = user });
        }
    }

    /// <summary>The users of the case's active, declared members in the given roles.</summary>
    public static Task<List<Guid>> MembersAsync(HrmDbContext db, Guid caseId, IReadOnlyList<string> roles, CancellationToken ct) =>
        db.Set<CaseMember>().AsNoTracking()
            .Where(m => m.CaseId == caseId && m.RemovedAt == null && m.DeclaredNoConflictAt != null && roles.Contains(m.Role))
            .Select(m => m.UserId).Distinct().ToListAsync(ct);
}

/// <summary>Reading a case's notes in number order as the chain covers them.</summary>
internal static class CaseNoteRows
{
    public static CaseNoteFacts Facts(CaseNote n)
    {
        ArgumentNullException.ThrowIfNull(n);
        return new CaseNoteFacts(n.Id, n.CompanyId, n.CaseId, n.Seq, n.Kind, n.CapturedAt, n.AuthorUserId, n.CorrectsNoteId, n.Body, FileIds(n), n.CreatedAt, n.CreatedBy, n.PrevHash, n.Hash);
    }

    public static IReadOnlyList<string> FileIds(CaseNote n) =>
        n.FileIds.RootElement.ValueKind == JsonValueKind.Array ? [.. n.FileIds.RootElement.EnumerateArray().Select(e => e.GetString() ?? string.Empty)] : [];

    /// <summary>
    /// Appends a note to the case's chain (Build item 3; R-1194): the next number, the previous note's hash (32 zero bytes for the first) and the note's own hash
    /// over its canonical text, the body sealed with the customer's key. The case row must be locked by the caller (the database trigger locks it too and refuses a
    /// note that does not continue the chain); the trigger then writes the case's head. Saved at once so the next note sees it.
    /// </summary>
    public static async Task<CaseNote> AppendAsync(HrmDbContext db, Case c, string kind, string text, Guid? author, Guid? corrects, IReadOnlyList<Guid> fileIds, IFieldEncryptor enc,
        DateTimeOffset now, CancellationToken ct)
    {
        var last = await db.Set<CaseNote>().AsNoTracking().Where(n => n.CaseId == c.Id).OrderByDescending(n => n.Seq).Select(n => new { n.Seq, n.Hash })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var at = CaseChain.Micro(now);
        var note = new CaseNote
        {
            Id = Guid.CreateVersion7(at),
            CompanyId = c.CompanyId,
            CaseId = c.Id,
            Seq = (last?.Seq ?? 0) + 1,
            Kind = kind,
            CapturedAt = at,
            AuthorUserId = author,
            CorrectsNoteId = corrects,
            Body = CaseSeal.Seal(enc, text, CaseNames.NoteBodyPurpose),
            FileIds = JsonSerializer.SerializeToDocument(fileIds.Select(f => f.ToString("D")).ToArray()),
            PrevHash = last?.Hash ?? CaseChain.Genesis,
            CreatedAt = at,
            CreatedBy = author ?? PublicRequestActor.SystemUserId,
        };
        note.Hash = CaseChain.HashOf(note.PrevHash, Facts(note));
        db.Add(note);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return note;
    }

    public static async Task<CaseChainResult> VerifyAsync(HrmDbContext db, Case c, CancellationToken ct)
    {
        var notes = await db.Set<CaseNote>().AsNoTracking().Where(n => n.CaseId == c.Id).OrderBy(n => n.Seq).ToListAsync(ct).ConfigureAwait(false);
        return CaseChain.Verify([.. notes.Select(Facts)], c.NotesCount, c.NotesHeadHash);
    }
}
