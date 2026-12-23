using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Erp.Hrm.Application.Relations;

/// <summary>The statuses of a case (slice S1.72a; FR-XM-05: decided, closed and withdrawn cases change no more but by addenda).</summary>
public static class CaseStatuses
{
    public const string Open = "open";
    public const string DecisionPending = "decision_pending";
    public const string Decided = "decided";
    public const string Closed = "closed";
    public const string Withdrawn = "withdrawn";

    /// <summary>The statuses in which a case is still worked on (notes, stage moves, members).</summary>
    public static IReadOnlyList<string> Working { get; } = [Open, DecisionPending];

    /// <summary>The statuses after which only an addendum may be added (FR-XM-05).</summary>
    public static IReadOnlyList<string> Final { get; } = [Decided, Closed, Withdrawn];
}

/// <summary>The roles of a case's team (BR-14; R-1193).</summary>
public static class CaseRoles
{
    public const string Owner = "owner";
    public const string Investigator = "investigator";
    public const string Committee = "committee";
    public const string Decider = "decider";
    public const string WitnessContact = "witness_contact";
    public const string Auditor = "auditor";
    public const string HrSupport = "hr_support";

    public static IReadOnlyList<string> All { get; } = [Owner, Investigator, Committee, Decider, WitnessContact, Auditor, HrSupport];

    /// <summary>Roles whose declared members may add notes and addenda (an auditor reads only).</summary>
    public static IReadOnlyList<string> Writers { get; } = [Owner, Investigator, Committee, Decider, WitnessContact, HrSupport];

    /// <summary>Roles told by the neutral notices of a case (the auditor is told only of a broken chain).</summary>
    public static IReadOnlyList<string> Notified { get; } = [Owner, Investigator, Committee, Decider, HrSupport];
}

/// <summary>The kinds of a case note (the hash chain covers every kind; part a writes note, proposal, decision and addendum).</summary>
public static class CaseNoteKinds
{
    public const string Note = "note";
    public const string Proposal = "proposal";
    public const string Decision = "decision";
    public const string Addendum = "addendum";

    /// <summary>A notice to a party or, on an anonymous report, a message to the reporter (S1.72b: show-cause notice, hearing notice, decision letter).</summary>
    public const string Notice = "notice";

    /// <summary>A reply received from a party, or the anonymous reporter's own message (S1.72b).</summary>
    public const string Reply = "reply";

    /// <summary>The record of a hearing (S1.72b, ERL-02).</summary>
    public const string Hearing = "hearing";

    /// <summary>The appeal against a decision (S1.72b, ERL-02): it reopens the case in the type's appeal stage.</summary>
    public const string Appeal = "appeal";

    /// <summary>The kinds a writing member records as a disciplinary step (S1.72b, Build item 8): a notice only by an owner.</summary>
    public static IReadOnlyList<string> Records { get; } = [Notice, Reply, Hearing];

    /// <summary>The kinds a document can be made of from a template (S1.72b): a notice, a hearing record, a decision and an appeal.</summary>
    public static IReadOnlyList<string> Documentable { get; } = [Notice, Hearing, Decision, Appeal];

    /// <summary>
    /// True when a typed note or addendum could be taken for an entry the system writes under those kinds (review S1.72 part e M2): a step of the legal hold
    /// (<c>legalHold</c>) or the answer to a proposed action (<c>actionId</c>). A person's words are never stored in that shape, so what a reader is shown as the system's entry is one.
    /// The whole text is read whatever its depth, because a reader's own parser has no such limit.
    /// </summary>
    public static bool ImitatesSystemEntry(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!text.StartsWith('{'))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = text.Length + 1 });
            return document.RootElement.EnumerateObject().Any(p => p.NameEquals("legalHold") || p.NameEquals("actionId"));
        }
        catch (JsonException)
        {
            return false; // not JSON: shown as typed
        }
        catch (InvalidOperationException)
        {
            return true; // a property name that is no valid text: nobody types that by accident
        }
    }
}

/// <summary>The confidentiality levels of a case type (finding 3).</summary>
public static class CaseLevels
{
    public const string Standard = "standard";
    public const string Restricted = "restricted";
    public const string Sensitive = "sensitive";

    public static IReadOnlyList<string> All { get; } = [Standard, Restricted, Sensitive];
}

/// <summary>The kinds of a case type (ERL-01 to -03).</summary>
public static class CaseKinds
{
    public static IReadOnlyList<string> All { get; } = ["grievance", "complaint", "incident", "disciplinary", "harassment", "other"];

    /// <summary>The kinds an employee may raise about their own matter, where the type also allows it.</summary>
    public static IReadOnlyList<string> RaisedByEmployees { get; } = ["grievance", "complaint", "harassment"];

    /// <summary>
    /// The kinds an anonymous report may open, where the type allows it (S1.72b, finding 5, R-1290): a complaint, harassment, an incident or another matter; never a
    /// grievance (a grievance is one's own matter, raised signed in) and never a disciplinary case (HR opens those).
    /// </summary>
    public static IReadOnlyList<string> Anonymous { get; } = ["complaint", "harassment", "incident", "other"];

    public const string Harassment = "harassment";
}

/// <summary>The disciplinary actions an outcome of a case type may propose (S1.72b, finding 6): proposals only, never applied by the case.</summary>
public static class CaseActions
{
    public const string Warning = "warning";
    public const string Suspension = "suspension";
    public const string Termination = "termination";
    public const string Other = "other";

    public static IReadOnlyList<string> All { get; } = [Warning, Suspension, Termination, Other];

    public const string Proposed = "proposed";
    public const string Started = "started";
    public const string Dismissed = "dismissed";
    public const string Superseded = "superseded";

    /// <summary>The existing flows an owner may name as started for a proposed action (S1.24b letter, S1.25b separation, S1.20b employment event).</summary>
    public static IReadOnlyList<string> ResolutionKinds { get; } = ["letter", "separation", "employment_event", "other"];
}

/// <summary>One stage of a case type: its code, names and deadline parameters (no default: AS-4, finding 6).</summary>
public sealed record CaseStage(string Code, IReadOnlyDictionary<string, string> Name, int? DeadlineDays, string? DeadlineBasis, bool Decision, bool Appeal = false);

/// <summary>One outcome a decision of a case type may record, and the disciplinary action it proposes, if any (S1.72b: a proposal only, never applied).</summary>
public sealed record CaseOutcome(string Code, IReadOnlyDictionary<string, string> Name, string? Action = null);

/// <summary>
/// Who takes a new case of a type in and who else may see a standard case (finding 3, R-1191); S1.72b adds the type's named committee (ERL-03), invited as members of
/// role committee to every new case of the type (each declares before reading, the conflict rules apply).
/// </summary>
public sealed record CaseRouting(IReadOnlyList<Guid> Intake, bool LineManagerSees, bool SecondStep, IReadOnlyList<Guid>? Committee = null)
{
    public IReadOnlyList<Guid> CommitteeUsers => Committee ?? [];
}

/// <summary>
/// The configuration of a case type read from its JSON columns and checked (slice S1.72a Build items 1 and 4; R-1191, R-1196): stages in order, each with an
/// optional deadline in days counted on the calendar or on working days; outcomes; intake and routing. Nothing has a default: a stage without
/// <c>deadlineDays</c> has no deadline (AS-4, no statutory timeline in code).
/// </summary>
public sealed partial record CaseTypeConfig(IReadOnlyList<CaseStage> Stages, IReadOnlyList<CaseOutcome> Outcomes, CaseRouting Routing)
{
    public const string StagesInvalid = "errors.hrm.case_type.stages_invalid";
    public const string OutcomesInvalid = "errors.hrm.case_type.outcomes_invalid";
    public const string RoutingInvalid = "errors.hrm.case_type.routing_invalid";
    public const int MaxStages = 30;
    public const int MaxOutcomes = 30;
    public const int MaxIntake = 20;

    /// <summary>The largest deadline a stage may set (a guard against typing errors, not a legal value).</summary>
    public const int MaxDeadlineDays = 3650;

    public const string Calendar = "calendar";
    public const string Working = "working";

    [GeneratedRegex("^[a-z][a-z0-9_]{0,39}$", RegexOptions.CultureInvariant)]
    private static partial Regex CodePattern();

    public CaseStage? Stage(string code) => Stages.FirstOrDefault(s => s.Code == code);

    /// <summary>The stage after <paramref name="code"/>, or null for the last.</summary>
    public CaseStage? After(string code)
    {
        var i = Stages.ToList().FindIndex(s => s.Code == code);
        return i >= 0 && i + 1 < Stages.Count ? Stages[i + 1] : null;
    }

    /// <summary>Reads and checks the three JSON values; the field errors name the column (<c>stages</c>, <c>outcomes</c>, <c>routing</c>).</summary>
    public static (CaseTypeConfig? Config, Dictionary<string, string[]> Errors) Read(JsonElement stages, JsonElement outcomes, JsonElement routing, string confidentiality)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var s = ReadStages(stages);
        if (s is null)
        {
            errors["stages"] = [StagesInvalid];
        }

        var o = ReadOutcomes(outcomes);
        if (o is null)
        {
            errors["outcomes"] = [OutcomesInvalid];
        }

        var r = ReadRouting(routing);
        if (r is null || (r.LineManagerSees && confidentiality != CaseLevels.Standard))
        {
            errors["routing"] = [RoutingInvalid];
        }

        return errors.Count == 0 ? (new CaseTypeConfig(s!, o!, r!), errors) : (null, errors);
    }

    private static List<CaseStage>? ReadStages(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Array || json.GetArrayLength() is < 1 or > MaxStages)
        {
            return null;
        }

        var list = new List<CaseStage>();
        foreach (var e in json.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object || Code(e, "code") is not { } code || Names(e) is not { } name || list.Any(x => x.Code == code))
            {
                return null;
            }

            int? days = null;
            string? basis = null;
            if (e.TryGetProperty("deadlineDays", out var d) && d.ValueKind != JsonValueKind.Null)
            {
                if (d.ValueKind != JsonValueKind.Number || !d.TryGetInt32(out var n) || n < 1 || n > MaxDeadlineDays)
                {
                    return null;
                }

                days = n;
                basis = e.TryGetProperty("deadlineBasis", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null;
                if (basis is not (Calendar or Working))
                {
                    return null; // a deadline names how its days are counted: there is no default (AS-4)
                }
            }
            else if (e.TryGetProperty("deadlineBasis", out var b) && b.ValueKind != JsonValueKind.Null)
            {
                return null;
            }

            var decision = false;
            if (e.TryGetProperty("decision", out var dec) && dec.ValueKind != JsonValueKind.Null)
            {
                if (dec.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    return null;
                }

                decision = dec.GetBoolean();
            }

            var appeal = false;
            if (e.TryGetProperty("appeal", out var ap) && ap.ValueKind != JsonValueKind.Null)
            {
                if (ap.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    return null;
                }

                appeal = ap.GetBoolean();
            }

            list.Add(new CaseStage(code, name, days, basis, decision, appeal));
        }

        // S1.72b (ERL-02): at most one appeal stage, never the first (a case starts before any decision).
        if (list.Count(x => x.Appeal) > 1 || list[0].Appeal)
        {
            return null;
        }

        return list;
    }

    private static List<CaseOutcome>? ReadOutcomes(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Array || json.GetArrayLength() is < 1 or > MaxOutcomes)
        {
            return null;
        }

        var list = new List<CaseOutcome>();
        foreach (var e in json.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object || Code(e, "code") is not { } code || Names(e) is not { } name || list.Any(x => x.Code == code))
            {
                return null;
            }

            string? action = null;
            if (e.TryGetProperty("action", out var a) && a.ValueKind != JsonValueKind.Null)
            {
                action = a.ValueKind == JsonValueKind.String ? a.GetString() : null;
                if (action is null || !CaseActions.All.Contains(action))
                {
                    return null;
                }
            }

            list.Add(new CaseOutcome(code, name, action));
        }

        return list;
    }

    private static CaseRouting? ReadRouting(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var intake = Users(json, "intake");
        var committee = Users(json, "committee");
        if (intake is null || committee is null)
        {
            return null;
        }

        bool? Flag(string name) => !json.TryGetProperty(name, out var f) || f.ValueKind == JsonValueKind.Null ? false
            : f.ValueKind is JsonValueKind.True or JsonValueKind.False ? f.GetBoolean() : null;
        var sees = Flag("lineManagerSees");
        var second = Flag("secondStep");
        return sees is null || second is null ? null : new CaseRouting(intake, sees.Value, second.Value, committee);
    }

    /// <summary>A list of up to <see cref="MaxIntake"/> distinct user ids (empty when absent), or null when malformed.</summary>
    private static List<Guid>? Users(JsonElement json, string property)
    {
        var users = new List<Guid>();
        if (!json.TryGetProperty(property, out var i) || i.ValueKind == JsonValueKind.Null)
        {
            return users;
        }

        if (i.ValueKind != JsonValueKind.Array || i.GetArrayLength() > MaxIntake)
        {
            return null;
        }

        foreach (var u in i.EnumerateArray())
        {
            if (u.ValueKind != JsonValueKind.String || !Guid.TryParse(u.GetString(), out var g) || g == Guid.Empty || users.Contains(g))
            {
                return null;
            }

            users.Add(g);
        }

        return users;
    }

    /// <summary>The appeal stage of the type, if it has one (S1.72b).</summary>
    public CaseStage? AppealStage => Stages.FirstOrDefault(s => s.Appeal);

    private static string? Code(JsonElement e, string property) =>
        e.TryGetProperty(property, out var c) && c.ValueKind == JsonValueKind.String && c.GetString() is { } s && CodePattern().IsMatch(s) ? s : null;

    private static Dictionary<string, string>? Names(JsonElement e)
    {
        if (!e.TryGetProperty("name", out var n) || n.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in n.EnumerateObject())
        {
            if (p.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(p.Value.GetString()) || p.Value.GetString()!.Length > 200)
            {
                return null;
            }

            names[p.Name] = p.Value.GetString()!.Trim();
        }

        return names.ContainsKey("en") && names.ContainsKey("ur") ? names : null;
    }
}

/// <summary>
/// When a stage's deadline falls (slice S1.72a Build item 4; R-1196): at the end of the <c>deadlineDays</c>-th day after the day the stage was entered, in the
/// company's time zone, counting every day (<c>calendar</c>) or only working days (<c>working</c>: not a weekly off day of the company and not a public or religious
/// holiday of its calendar). The number of days is always the type's parameter; this code holds none.
/// </summary>
public static class CaseDeadlines
{
    /// <summary>The longest stretch searched for working days (a guard against a calendar with none).</summary>
    public const int MaxDaysSearched = 3660;

    public static DateTimeOffset? DueAt(DateTimeOffset entered, CaseStage stage, TimeZoneInfo zone, IReadOnlySet<DayOfWeek> offDays, IReadOnlySet<DateOnly> holidays)
    {
        ArgumentNullException.ThrowIfNull(stage);
        ArgumentNullException.ThrowIfNull(zone);
        ArgumentNullException.ThrowIfNull(offDays);
        ArgumentNullException.ThrowIfNull(holidays);
        if (stage.DeadlineDays is not { } days)
        {
            return null;
        }

        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(entered, zone).DateTime);
        if (stage.DeadlineBasis == CaseTypeConfig.Calendar)
        {
            day = day.AddDays(days);
        }
        else
        {
            var off = offDays.Count >= 7 ? new HashSet<DayOfWeek>() : offDays;
            var counted = 0;
            var searched = 0;
            while (counted < days)
            {
                day = day.AddDays(1);
                if (++searched > MaxDaysSearched)
                {
                    break;
                }

                if (!off.Contains(day.DayOfWeek) && !holidays.Contains(day))
                {
                    counted++;
                }
            }
        }

        // The end of that day in the company's zone: the start of the next local day.
        var end = day.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        return new DateTimeOffset(end, zone.GetUtcOffset(end)).ToUniversalTime();
    }
}

/// <summary>One stored note as the chain covers it (the columns the hash is worked out from, and the stored hashes).</summary>
public sealed record CaseNoteFacts(
    Guid Id,
    Guid CompanyId,
    Guid CaseId,
    int Seq,
    string Kind,
    DateTimeOffset CapturedAt,
    Guid? AuthorUserId,
    Guid? CorrectsNoteId,
    byte[] Body,
    IReadOnlyList<string> FileIds,
    DateTimeOffset CreatedAt,
    Guid CreatedBy,
    byte[] PrevHash,
    byte[] Hash,
    bool Purged = false);

/// <summary>What a verification of one case's chain found.</summary>
public sealed record CaseChainResult(bool Intact, int Notes, int? FirstBrokenSeq, string? Problem, IReadOnlyList<string> Findings);

/// <summary>
/// The tamper-evident chain of a case's notes (slice S1.72a Build item 3; FR-HRM-ERL-01; the S1.07 pattern per case, R-1194): each note's hash is
/// <c>sha256(previous hash || canonical text)</c>, the first note's previous hash is 32 zero bytes, and the case row keeps the count and the last hash (its head).
/// The canonical text is the S1.07 layout (each part as its UTF-8 length, a colon, the text and a semicolon; a missing part as <c>~;</c>) of the note's id, company,
/// case, number, kind, capture time, author, the note it corrects, the sealed body as hex, the file ids in order, and the row's creation time and creator. The
/// database works out the same text (<c>hrm.case_note_canonical</c>) to refuse a note that does not continue the chain; the verifier works it out here, from the
/// stored columns, so a changed database function cannot hide a changed note.
/// </summary>
public static class CaseChain
{
    public const string RowChanged = "row_changed";
    public const string LinkBroken = "link_broken";
    public const string NumberGap = "number_gap";
    public const string HeadMismatch = "head_mismatch";

    /// <summary>The head is not sealed with the customer's key (review M7): the database moved it without the application.</summary>
    public const string HeadUnsealed = "head_unsealed";

    /// <summary>The blind-index purpose of the head seal (the key is the customer's field key in the secret store, never in the database).</summary>
    public const string SealPurpose = "hrm.cases.notes_head_seal";

    /// <summary>What the head seal covers: the case, the number of notes and the head hash (S1.07 canonical layout).</summary>
    public static byte[] SealInput(Guid caseId, int count, byte[]? head)
    {
        var b = new StringBuilder();
        Append(b, caseId.ToString("D"));
        Append(b, count.ToString(CultureInfo.InvariantCulture));
        Append(b, head is null ? null : Convert.ToHexStringLower(head));
        return Encoding.UTF8.GetBytes(b.ToString());
    }

    private const string UtcFormat = "yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'";

    /// <summary>The previous hash of a case's first note.</summary>
    public static byte[] Genesis => new byte[32];

    /// <summary>A time as the database keeps it (microseconds): a note's times are cut to this before they are hashed and stored.</summary>
    public static DateTimeOffset Micro(DateTimeOffset at) => new(at.UtcTicks - (at.UtcTicks % 10), TimeSpan.Zero);

    public static string Canonical(CaseNoteFacts note)
    {
        ArgumentNullException.ThrowIfNull(note);
        var b = new StringBuilder();
        Append(b, note.Id.ToString("D"));
        Append(b, note.CompanyId.ToString("D"));
        Append(b, note.CaseId.ToString("D"));
        Append(b, note.Seq.ToString(CultureInfo.InvariantCulture));
        Append(b, note.Kind);
        Append(b, note.CapturedAt.UtcDateTime.ToString(UtcFormat, CultureInfo.InvariantCulture));
        Append(b, note.AuthorUserId?.ToString("D"));
        Append(b, note.CorrectsNoteId?.ToString("D"));
        Append(b, Convert.ToHexStringLower(note.Body));
        Append(b, string.Join(',', note.FileIds));
        Append(b, note.CreatedAt.UtcDateTime.ToString(UtcFormat, CultureInfo.InvariantCulture));
        Append(b, note.CreatedBy.ToString("D"));
        return b.ToString();
    }

    public static byte[] HashOf(byte[] previous, CaseNoteFacts note)
    {
        ArgumentNullException.ThrowIfNull(previous);
        return SHA256.HashData([.. previous, .. Encoding.UTF8.GetBytes(Canonical(note))]);
    }

    /// <summary>
    /// Checks a case's notes (in number order) against each other and against the case's head. Every note's hash must match its own content, follow the note before
    /// it and carry the next number; the head must name the last note. The first problem is named; every finding is listed (numbers and kinds only, never text).
    /// </summary>
    public static CaseChainResult Verify(IReadOnlyList<CaseNoteFacts> notes, int headCount, byte[]? headHash)
    {
        ArgumentNullException.ThrowIfNull(notes);
        var findings = new List<string>();
        int? first = null;
        string? problem = null;
        void Broken(int seq, string what, string text)
        {
            first ??= seq;
            problem ??= what;
            findings.Add(text);
        }

        var expected = Genesis;
        for (var i = 0; i < notes.Count; i++)
        {
            var n = notes[i];
            if (n.Seq != i + 1)
            {
                Broken(n.Seq, NumberGap, $"{NumberGap}: note {n.Seq} stands where note {i + 1} should be (a note was removed or inserted)");
            }

            // A purged note (S1.72b, item 12) no longer holds what its hash covered: only its place in the chain (number, previous hash) is checked.
            if (!n.Purged && !HashOf(n.PrevHash, n).AsSpan().SequenceEqual(n.Hash))
            {
                Broken(n.Seq, RowChanged, $"{RowChanged}: note {n.Seq} does not match its hash");
            }
            else if (!n.PrevHash.AsSpan().SequenceEqual(expected))
            {
                Broken(n.Seq, LinkBroken, $"{LinkBroken}: note {n.Seq} does not follow the note before it");
            }

            expected = n.Hash;
        }

        var lastHash = notes.Count == 0 ? null : notes[^1].Hash;
        if (headCount != notes.Count || !(headHash ?? []).AsSpan().SequenceEqual(lastHash ?? []))
        {
            Broken(notes.Count == 0 ? 0 : notes[^1].Seq, HeadMismatch, $"{HeadMismatch}: the case records {headCount} notes and a head that does not match the last note kept");
        }

        return new CaseChainResult(findings.Count == 0, notes.Count, first, problem, findings);
    }

    private static void Append(StringBuilder b, string? value)
    {
        if (value is null)
        {
            b.Append("~;");
            return;
        }

        b.Append(Encoding.UTF8.GetByteCount(value).ToString(CultureInfo.InvariantCulture)).Append(':').Append(value).Append(';');
    }
}
