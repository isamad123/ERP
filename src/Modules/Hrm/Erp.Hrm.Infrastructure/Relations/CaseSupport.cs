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
using Erp.Kernel.Contracts.Workflow;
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

    /// <summary>The type's document templates by stage (S1.72b); empty when none are named.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Templates(CaseType type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return CaseTemplates.Read(type.Templates.RootElement, Config(type).Stages) ?? new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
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
            var first = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(entered, zone).DateTime);
            (off, holidays) = await DaysOffAsync(companyId, first, Math.Min(CaseDeadlines.MaxDaysSearched, (days * 3) + 60), ct).ConfigureAwait(false);
        }

        return CaseDeadlines.DueAt(entered, stage, zone, off, holidays);
    }

    /// <summary>
    /// The company's weekly-off days (setting <c>org.weekly_off_days</c>, the kernel's default Saturday and Sunday) and its public and religious holidays in the
    /// <paramref name="span"/> days from <paramref name="first"/>: the days a working clock stands still (cases and, S1.72c, helpdesk service levels).
    /// </summary>
    public async Task<(HashSet<DayOfWeek> Off, HashSet<DateOnly> Holidays)> DaysOffAsync(Guid companyId, DateOnly first, int span, CancellationToken ct)
    {
        var off = new HashSet<DayOfWeek>();
        var holidays = new HashSet<DateOnly>();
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
            foreach (var h in await calendars.HolidaysAsync(calendar, first, first.AddDays(span), ct).ConfigureAwait(false))
            {
                if (CountedHolidayKinds.Contains(h.Kind, StringComparer.Ordinal))
                {
                    holidays.Add(h.Date);
                }
            }
        }

        return (off, holidays);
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
    public static void Raise(HrmDbContext db, string type, Case c, DateTimeOffset now, Guid actor, IReadOnlyDictionary<string, object?>? extra = null, bool withNumber = true)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["case_id"] = c.Id,
            ["company_id"] = c.CompanyId,
            ["status"] = c.Status,
            ["link"] = "/cases/" + c.Id.ToString("D"),
        };
        if (withNumber)
        {
            payload["case_no"] = c.CaseNo;
        }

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

    /// <summary>
    /// The neutral notice to each named user (the actor is never told of their own action). A sensitive case's notice (S1.72b Build item 9, finding 3: restricted
    /// notification text) is its own event, <c>&lt;event&gt;_sensitive</c>, whose text says only that a confidential matter needs attention and whose payload carries no
    /// case number, so even the delivered text names nothing.
    /// </summary>
    public static void Notify(HrmDbContext db, string type, Case c, IEnumerable<Guid> users, DateTimeOffset now, Guid actor, bool includeActor = false)
    {
        var sensitive = c.Confidentiality == CaseLevels.Sensitive;
        foreach (var user in users.Distinct().Where(u => includeActor || u != actor))
        {
            Raise(db, sensitive ? type + CaseNames.SensitiveSuffix : type, c, now, actor, new Dictionary<string, object?> { ["user_id"] = user }, withNumber: !sensitive);
        }
    }

    /// <summary>The users of the case's active, declared members in the given roles.</summary>
    public static Task<List<Guid>> MembersAsync(HrmDbContext db, Guid caseId, IReadOnlyList<string> roles, CancellationToken ct) =>
        CaseParties.Live(db, db.Set<CaseMember>().AsNoTracking().Where(m => m.CaseId == caseId && roles.Contains(m.Role)))
            .Select(m => m.UserId).Distinct().ToListAsync(ct);
}

/// <summary>
/// Who is a party and who is a live member (S1.72a review M4, M5; R-1192, R-1193, R-1209). A party is recognised by the person: any user linked to any
/// employment of the complainant's or the respondent's person, in any company, whatever link the case's own employment has today. A membership counts
/// only while it is declared, not removed, and its user has a current employment (a leaver keeps no access).
/// </summary>
internal static class CaseParties
{
    public static readonly string[] Current = ["active", "on_notice"];

    /// <summary>The live memberships among <paramref name="rows"/>: declared, not removed, held by a user with a current employment.</summary>
    public static IQueryable<CaseMember> Live(HrmDbContext db, IQueryable<CaseMember> rows) =>
        rows.Where(m => m.RemovedAt == null && m.DeclaredNoConflictAt != null
            && db.Set<Employment>().Any(e => e.UserRef == m.UserId && Current.Contains(e.Status)));

    /// <summary>The users linked to any employment of the parties' persons.</summary>
    public static async Task<HashSet<Guid>> UsersAsync(HrmDbContext db, Guid? complainant, Guid? respondent, CancellationToken ct)
    {
        var ids = new[] { complainant, respondent }.Where(p => p is not null).Select(p => p!.Value).ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        var persons = db.Set<Employment>().Where(e => ids.Contains(e.Id)).Select(e => e.PersonId);
        return (await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef != null && persons.Contains(e.PersonId)).Select(e => e.UserRef!.Value)
            .Distinct().ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
    }

    /// <summary>The cases among <paramref name="rows"/> the user is not a party to (by person).</summary>
    public static IQueryable<Case> NotPartyTo(HrmDbContext db, IQueryable<Case> rows, Guid userId) =>
        rows.Where(c => !db.Set<Employment>().Any(me => me.UserRef == userId
            && db.Set<Employment>().Any(pe => (pe.Id == c.ComplainantEmploymentId || pe.Id == c.RespondentEmploymentId) && pe.PersonId == me.PersonId)));

    /// <summary>The employments of the parties' persons (a member's own employment must not be one of them).</summary>
    public static async Task<HashSet<Guid>> EmploymentsAsync(HrmDbContext db, Guid? complainant, Guid? respondent, CancellationToken ct)
    {
        var ids = new[] { complainant, respondent }.Where(p => p is not null).Select(p => p!.Value).ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        var persons = db.Set<Employment>().Where(e => ids.Contains(e.Id)).Select(e => e.PersonId);
        return (await db.Set<Employment>().AsNoTracking().Where(e => persons.Contains(e.PersonId)).Select(e => e.Id).ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
    }
}

/// <summary>Reading a case's notes in number order as the chain covers them.</summary>
internal static class CaseNoteRows
{
    public static CaseNoteFacts Facts(CaseNote n)
    {
        ArgumentNullException.ThrowIfNull(n);
        return new CaseNoteFacts(n.Id, n.CompanyId, n.CaseId, n.Seq, n.Kind, n.CapturedAt, n.AuthorUserId, n.CorrectsNoteId, n.Body, FileIds(n), n.CreatedAt, n.CreatedBy, n.PrevHash, n.Hash,
            n.PurgedAt is not null);
    }

    public static IReadOnlyList<string> FileIds(CaseNote n) =>
        n.FileIds.RootElement.ValueKind == JsonValueKind.Array ? [.. n.FileIds.RootElement.EnumerateArray().Select(e => e.GetString() ?? string.Empty)] : [];

    /// <summary>
    /// Whether a note may be printed as a document (review S1.72 part b M1): a notice, hearing or appeal always; a decision note only when its result is
    /// <c>approved</c>, so a rejected, returned or cancelled decision never prints as a decided outcome.
    /// </summary>
    public static bool Printable(CaseNote n, IFieldEncryptor enc)
    {
        ArgumentNullException.ThrowIfNull(n);
        if (!CaseNoteKinds.Documentable.Contains(n.Kind) || n.PurgedAt is not null)
        {
            return false;
        }

        if (n.Kind != CaseNoteKinds.Decision)
        {
            return true;
        }

        using var body = JsonDocument.Parse(CaseSeal.Open(enc, n.Body, CaseNames.NoteBodyPurpose));
        return body.RootElement.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.String && r.GetString() == "approved";
    }

    /// <summary>
    /// Everybody who decided the case before its appeal (R-1294; review S1.72 part b H1): the author of every decision note written before the appeal and every person
    /// who approved a step of that decision request (the handler keeps them in the note's sealed body as <c>deciders</c>), so neither the first step's decider nor the
    /// second's decides the appeal. Empty for a case that was never appealed.
    /// </summary>
    public static async Task<HashSet<Guid>> EarlierDecidersAsync(HrmDbContext db, Case c, IFieldEncryptor enc, CancellationToken ct)
    {
        var earlier = new HashSet<Guid>();
        if (c.AppealedAt is null)
        {
            return earlier;
        }

        // Before the appeal in the chain's order (the appeal note), never by time: notes can share a time.
        var appealSeq = await db.Set<CaseNote>().AsNoTracking().Where(n => n.CaseId == c.Id && n.Kind == CaseNoteKinds.Appeal).OrderBy(n => n.Seq).Select(n => (int?)n.Seq)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false) ?? int.MaxValue;
        var notes = await db.Set<CaseNote>().AsNoTracking().Where(n => n.CaseId == c.Id && n.Kind == CaseNoteKinds.Decision && n.Seq < appealSeq && n.PurgedAt == null)
            .ToListAsync(ct).ConfigureAwait(false);
        foreach (var n in notes)
        {
            if (n.AuthorUserId is { } author)
            {
                earlier.Add(author);
            }

            using var body = JsonDocument.Parse(CaseSeal.Open(enc, n.Body, CaseNames.NoteBodyPurpose));
            if (body.RootElement.TryGetProperty("deciders", out var deciders) && deciders.ValueKind == JsonValueKind.Array)
            {
                foreach (var d in deciders.EnumerateArray())
                {
                    if (d.ValueKind == JsonValueKind.String && Guid.TryParse(d.GetString(), out var id))
                    {
                        earlier.Add(id);
                    }
                }
            }
        }

        return earlier;
    }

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

        // Review M7 (R-1209): the trigger moved the head and cleared its seal; the application seals the new head with the customer's key, in the same
        // transaction and outside the change log (raw SQL), so a head the database owner rewrites without the key is found by the check.
        var seal = Seal(enc, c.Id, note.Seq, note.Hash);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"update hrm.cases set notes_head_seal = {seal} where id = {c.Id} and notes_count = {note.Seq} and notes_head_hash = {note.Hash}", ct).ConfigureAwait(false);
        return note;
    }

    /// <summary>The head seal: HMAC-SHA-256 under the customer's field key (blind-index purpose <see cref="CaseChain.SealPurpose"/>).</summary>
    public static byte[] Seal(IFieldEncryptor enc, Guid caseId, int count, byte[]? head)
    {
        ArgumentNullException.ThrowIfNull(enc);
        return enc.BlindIndex(CaseChain.SealInput(caseId, count, head), CaseChain.SealPurpose);
    }

    public static async Task<CaseChainResult> VerifyAsync(HrmDbContext db, Case c, IFieldEncryptor enc, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(c);
        var head = await db.Set<Case>().AsNoTracking().Where(x => x.Id == c.Id).Select(x => new { x.NotesCount, x.NotesHeadHash, x.NotesHeadSeal }).FirstAsync(ct).ConfigureAwait(false);
        var notes = await db.Set<CaseNote>().AsNoTracking().Where(n => n.CaseId == c.Id).OrderBy(n => n.Seq).ToListAsync(ct).ConfigureAwait(false);
        var result = CaseChain.Verify([.. notes.Select(Facts)], head.NotesCount, head.NotesHeadHash);
        if (head.NotesCount > 0 && !(head.NotesHeadSeal ?? []).AsSpan().SequenceEqual(Seal(enc, c.Id, head.NotesCount, head.NotesHeadHash)))
        {
            var text = $"{CaseChain.HeadUnsealed}: the case's head ({head.NotesCount} notes) does not carry the seal of the customer's key (the database moved it)";
            return new CaseChainResult(false, result.Notes, result.FirstBrokenSeq ?? head.NotesCount, result.Problem ?? CaseChain.HeadUnsealed, [.. result.Findings, text]);
        }

        return result;
    }
}

/// <summary>
/// The conflict-of-interest block of a case's team (slice S1.72b Build item 9; FR-HRM-ERL-03, FR-XM-32 as the slice applies it; R-1293): a user is refused as a member
/// when they are a party (by person, S1.72a), when they already declared a conflict on this case, and, on a sensitive case, when they are today the direct line
/// manager of a party. Applied when a member is added or invited by the type's intake or committee, and again when they declare.
/// </summary>
internal sealed class CaseConflicts(HrmDbContext db, IApproverDirectory directory, EmploymentApplier applier, Erp.BuildingBlocks.Domain.Time.IClock clock)
{
    public const string ManagerOfParty = "errors.hrm.case.manager_of_party";
    public const string DeclaredConflict = "errors.hrm.case.declared_conflict";

    /// <summary>The refusal for <paramref name="user"/> on <paramref name="c"/>, or null (a party answers <see cref="CaseService.PartyMember"/>).</summary>
    public async Task<string?> RefusalAsync(Case c, Guid user, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(c);
        if ((await CaseParties.UsersAsync(db, c.ComplainantEmploymentId, c.RespondentEmploymentId, ct).ConfigureAwait(false)).Contains(user))
        {
            return CaseService.PartyMember;
        }

        if (await db.Set<CaseMember>().AsNoTracking().AnyAsync(m => m.CaseId == c.Id && m.UserId == user && m.RemovedReason != null && m.RemovedReason.StartsWith("declared_conflict"), ct)
                .ConfigureAwait(false))
        {
            return DeclaredConflict;
        }

        return (await ManagersOfPartiesAsync(c, ct).ConfigureAwait(false)).Contains(user) ? ManagerOfParty : null;
    }

    /// <summary>The direct line managers of the parties today, on a sensitive case only (empty otherwise).</summary>
    public async Task<HashSet<Guid>> ManagersOfPartiesAsync(Case c, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(c);
        var managers = new HashSet<Guid>();
        if (c.Confidentiality != CaseLevels.Sensitive)
        {
            return managers;
        }

        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.UtcNow, await applier.ZoneAsync(c.CompanyId, ct).ConfigureAwait(false)).DateTime);
        foreach (var party in new[] { c.ComplainantEmploymentId, c.RespondentEmploymentId })
        {
            if (party is { } employment)
            {
                managers.UnionWith(await directory.ManagersOfSubjectAsync(employment.ToString("D"), 1, today, ct).ConfigureAwait(false));
            }
        }

        return managers;
    }
}
