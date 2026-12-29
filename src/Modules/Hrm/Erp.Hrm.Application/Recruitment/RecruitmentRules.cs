using System.Globalization;
using System.Text.Json;

namespace Erp.Hrm.Application.Recruitment;

/// <summary>Statuses and codes of the recruitment tables (slice S1.66a).</summary>
public static class RecruitmentCodes
{
    public const string Draft = "draft";
    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
    public const string Open = "open";
    public const string Filled = "filled";
    public const string Closed = "closed";
    public const string Cancelled = "cancelled";
    public const string Published = "published";
    public const string Active = "active";
    public const string Withdrawn = "withdrawn";

    public const string ProcessConsent = "process_application";
    public const string PoolConsent = "talent_pool";
    public const string Given = "given";
    public const string WithdrawnAction = "withdrawn";

    public const string SourceCareers = "careers_page";
    public const string SourceInternal = "internal";

    public const string PurposeApply = "apply";
    public const string PurposeSignIn = "sign_in";

    public static readonly string[] QuestionKinds = ["text", "choice", "number", "yes_no", "file"];
    public static readonly string[] KnockoutOps = ["eq", "neq", "lt", "gt", "in"];
}

/// <summary>The vacancy or budget check of a requisition (FR-HRM-REC-01; R-697): its result, the figures and the reason.</summary>
public sealed record BudgetDecision(string Result, decimal? Budget, decimal Filled, decimal Reserved, decimal Asked)
{
    public const string Ok = "ok";
    public const string NoVacancy = "no_vacancy";
    public const string NoBudget = "no_budget";

    public bool Passed => Result == Ok;
}

/// <summary>A knockout rule that fired on an answer: the question and the reason key (never a rejection by itself, R-699).</summary>
public sealed record KnockoutHit(Guid QuestionId, string Reason);

/// <summary>A screening question as the rules see it.</summary>
public sealed record QuestionRule(Guid Id, string Kind, bool Required, IReadOnlyList<string> Choices, JsonElement? Knockout);

/// <summary>
/// Pure rules of recruitment part a (slice S1.66 Build items 1 to 4; FR-HRM-REC-01 to -03): e-mail and phone normalising for the keyed hashes, the vacancy or
/// budget decision, the screening questions and answers, knockouts, and the formats of the form token and the candidate session. No number is the product's
/// except the technical limits named here (lengths, token life), which are not business rules.
/// </summary>
public static class RecruitmentRules
{
    public const int NameLength = 100;
    public const int TextAnswerLength = 2000;
    public const int MaxQuestions = 30;
    public const int CodeMinutes = 15;
    public const int CodeAttempts = 5;
    public const int CodesPerHour = 5;
    public const int SessionMinutes = 30;
    public const int SignInFailuresBeforeLock = 5;
    public const int SignInLockMinutes = 15;

    /// <summary>A form token is refused when it is younger than this (a person needs a few seconds to fill the form; a script does not).</summary>
    public static readonly TimeSpan FormMinimumAge = TimeSpan.FromSeconds(3);

    /// <summary>A form token is refused when it is older than this.</summary>
    public static readonly TimeSpan FormMaximumAge = TimeSpan.FromHours(2);

    /// <summary>The address in lower case, or null when it is not one plain e-mail address.</summary>
    public static string? NormalizeEmail(string? email)
    {
        var e = email?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(e) || e.Length > 254)
        {
            return null;
        }

        var at = e.IndexOf('@', StringComparison.Ordinal);
        if (at <= 0 || at != e.LastIndexOf('@') || at > 64 || at == e.Length - 1)
        {
            return null;
        }

        if (e.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '<' or '>' or '"' or ',' or ';' or '(' or ')' or '[' or ']' or '\\'))
        {
            return null;
        }

        var domain = e[(at + 1)..];
        return domain.Contains('.', StringComparison.Ordinal) && !domain.StartsWith('.') && !domain.EndsWith('.') && !domain.Contains("..", StringComparison.Ordinal) ? e : null;
    }

    /// <summary>The digits of a phone number (7 to 15, a leading plus allowed), or null.</summary>
    public static string? PhoneDigits(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone))
        {
            return null;
        }

        var p = phone.Trim();
        if (p.Length > 30 || p.Any(c => !(char.IsAsciiDigit(c) || c is '+' or ' ' or '-' or '(' or ')')))
        {
            return null;
        }

        var digits = new string([.. p.Where(char.IsAsciiDigit)]);
        return digits.Length is >= 7 and <= 15 ? digits : null;
    }

    /// <summary>A name as typed: trimmed, 1 to 100 characters, no control character; null otherwise.</summary>
    public static string? Name(string? value)
    {
        var v = value?.Trim();
        return string.IsNullOrEmpty(v) || v.Length > NameLength || v.Any(char.IsControl) ? null : v;
    }

    /// <summary>
    /// The vacancy or budget decision (R-697). Position model: the budgeted FTE of the position in force less the FTE its holders fill less the headcount
    /// of other requisitions approved or open for it; headcount model: the sanctioned count of the unit and grade less the people in it less the other
    /// requisitions' headcount; no budget row (or no position in force) is no budget.
    /// </summary>
    public static BudgetDecision Decide(decimal? budget, decimal filled, decimal reserved, int headcount)
    {
        if (budget is null)
        {
            return new BudgetDecision(BudgetDecision.NoBudget, null, filled, reserved, headcount);
        }

        return budget.Value - filled - reserved >= headcount
            ? new BudgetDecision(BudgetDecision.Ok, budget, filled, reserved, headcount)
            : new BudgetDecision(BudgetDecision.NoVacancy, budget, filled, reserved, headcount);
    }

    /// <summary>The problems of a question as written by a recruiter (field name to key); empty when it is fine.</summary>
    public static IReadOnlyList<string> CheckQuestion(string? kind, JsonElement? text, IReadOnlyList<string> choices, JsonElement? knockout)
    {
        var problems = new List<string>();
        if (kind is null || !RecruitmentCodes.QuestionKinds.Contains(kind, StringComparer.Ordinal))
        {
            problems.Add("kind");
            return problems;
        }

        if (text is not { ValueKind: JsonValueKind.Object } t || !t.TryGetProperty("en", out var en) || en.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(en.GetString())
            || t.EnumerateObject().Any(p => p.Name is not ("en" or "ur") || p.Value.ValueKind != JsonValueKind.String || (p.Value.GetString() ?? string.Empty).Length > 500))
        {
            problems.Add("text");
        }

        if (kind == "choice" && (choices.Count == 0 || choices.Count > 30 || choices.Distinct(StringComparer.Ordinal).Count() != choices.Count || choices.Any(c => string.IsNullOrWhiteSpace(c) || c.Length > 40)))
        {
            problems.Add("options");
        }

        if (knockout is { ValueKind: JsonValueKind.Object } k)
        {
            if (kind is "text" or "file" || !k.TryGetProperty("op", out var op) || op.ValueKind != JsonValueKind.String || !RecruitmentCodes.KnockoutOps.Contains(op.GetString(), StringComparer.Ordinal)
                || !k.TryGetProperty("value", out var value) || !KnockoutValueFits(kind, op.GetString()!, value, choices))
            {
                problems.Add("knockout");
            }
        }
        else if (knockout is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined })
        {
            problems.Add("knockout");
        }

        return problems;
    }

    private static bool KnockoutValueFits(string kind, string op, JsonElement value, IReadOnlyList<string> choices) => kind switch
    {
        "number" => op is "eq" or "neq" or "lt" or "gt" && value.ValueKind == JsonValueKind.Number,
        "yes_no" => op is "eq" or "neq" && value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "choice" => op is "in"
            ? value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0 && value.EnumerateArray().All(v => v.ValueKind == JsonValueKind.String && choices.Contains(v.GetString(), StringComparer.Ordinal))
            : op is "eq" or "neq" && value.ValueKind == JsonValueKind.String && choices.Contains(value.GetString(), StringComparer.Ordinal),
        _ => false,
    };

    /// <summary>
    /// The answer of one question checked and normalised: null with an error key when it is wrong, the stored value otherwise (null for an unanswered
    /// optional question). File questions are checked by the file path, not here.
    /// </summary>
    public static (JsonElement? Value, string? Error) Answer(QuestionRule question, JsonElement? given)
    {
        ArgumentNullException.ThrowIfNull(question);
        var empty = given is null || given.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
                    || (given.Value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(given.Value.GetString()));
        if (empty)
        {
            return question.Required ? (null, "required") : (null, null);
        }

        var v = given!.Value;
        switch (question.Kind)
        {
            case "text":
                if (v.ValueKind != JsonValueKind.String)
                {
                    return (null, "invalid");
                }

                var text = v.GetString()!.Trim();
                return text.Length > TextAnswerLength || text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))
                    ? (null, "too_long")
                    : (JsonSerializer.SerializeToElement(text), null);
            case "number":
                if (v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var n))
                {
                    return (JsonSerializer.SerializeToElement(n), null);
                }

                // No thousands separator: "1,5" has two readings and must not become 15; the careers page sends plain digits.
                return v.ValueKind == JsonValueKind.String && decimal.TryParse(v.GetString(), NumberStyles.Number & ~NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var parsed)
                    ? (JsonSerializer.SerializeToElement(parsed), null)
                    : (null, "invalid");
            case "yes_no":
                return v.ValueKind is JsonValueKind.True or JsonValueKind.False ? (v.Clone(), null) : (null, "invalid");
            case "choice":
                return v.ValueKind == JsonValueKind.String && question.Choices.Contains(v.GetString(), StringComparer.Ordinal) ? (v.Clone(), null) : (null, "invalid");
            default:
                return (null, "invalid");
        }
    }

    /// <summary>The knockout rules that fire on the given answers (stored values). A knockout only asks a recruiter to look (R-699).</summary>
    public static IReadOnlyList<KnockoutHit> Knockouts(IEnumerable<QuestionRule> questions, IReadOnlyDictionary<Guid, JsonElement> answers)
    {
        ArgumentNullException.ThrowIfNull(questions);
        ArgumentNullException.ThrowIfNull(answers);
        var hits = new List<KnockoutHit>();
        foreach (var q in questions)
        {
            if (q.Knockout is not { ValueKind: JsonValueKind.Object } rule || !answers.TryGetValue(q.Id, out var answer))
            {
                continue;
            }

            var op = rule.GetProperty("op").GetString();
            var value = rule.GetProperty("value");
            var fires = q.Kind switch
            {
                "number" when answer.TryGetDecimal(out var a) && value.TryGetDecimal(out var b) => op switch { "eq" => a == b, "neq" => a != b, "lt" => a < b, "gt" => a > b, _ => false },
                "yes_no" => op switch { "eq" => answer.ValueKind == value.ValueKind, "neq" => answer.ValueKind != value.ValueKind, _ => false },
                "choice" => op switch
                {
                    "eq" => answer.GetString() == value.GetString(),
                    "neq" => answer.GetString() != value.GetString(),
                    "in" => value.EnumerateArray().Any(x => x.GetString() == answer.GetString()),
                    _ => false,
                },
                _ => false,
            };
            if (fires)
            {
                hits.Add(new KnockoutHit(q.Id, "knockout." + op));
            }
        }

        return hits;
    }

    /// <summary>The text of a form token: the issue time (Unix seconds) and the keyed hash over the posting and that time.</summary>
    public static string FormToken(long issuedUnix, string mac) => issuedUnix.ToString(CultureInfo.InvariantCulture) + "." + mac;

    /// <summary>Reads a form token: its issue time and keyed hash, or null when it is not one.</summary>
    public static (long IssuedUnix, string Mac)? ReadFormToken(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 100)
        {
            return null;
        }

        var dot = token.IndexOf('.', StringComparison.Ordinal);
        return dot > 0 && long.TryParse(token.AsSpan(0, dot), NumberStyles.None, CultureInfo.InvariantCulture, out var issued) && dot < token.Length - 1
            ? (issued, token[(dot + 1)..])
            : null;
    }

    /// <summary>Whether a token issued at <paramref name="issued"/> may be used at <paramref name="now"/> (not too young, not too old).</summary>
    public static bool FormTokenFresh(DateTimeOffset issued, DateTimeOffset now) => now - issued >= FormMinimumAge && now - issued <= FormMaximumAge;

    /// <summary>The text of a candidate session: candidate id, session epoch, expiry (Unix seconds) and the keyed hash over them.</summary>
    public static string SessionToken(Guid candidateId, int epoch, long expiresUnix, string mac) =>
        string.Create(CultureInfo.InvariantCulture, $"{candidateId:N}.{epoch}.{expiresUnix}.{mac}");

    /// <summary>Reads a candidate session token, or null when it is not one.</summary>
    public static (Guid CandidateId, int Epoch, long ExpiresUnix, string Mac)? ReadSessionToken(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 200)
        {
            return null;
        }

        var parts = token.Split('.');
        return parts.Length == 4 && Guid.TryParseExact(parts[0], "N", out var id) && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var epoch)
               && long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var exp) && parts[3].Length > 0
            ? (id, epoch, exp, parts[3])
            : null;
    }

    /// <summary>Whether a public posting id is well formed (32 lower-case hexadecimal characters).</summary>
    public static bool IsPublicId(string? value) => value is { Length: 32 } && value.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    /// <summary>Whether the posting takes applications from the careers page at <paramref name="now"/>: published, for everybody by then (<see cref="PostingAudience"/>), opened and not closed.</summary>
    public static bool Accepting(string status, bool internalOnly, DateTimeOffset? publicFrom, DateTimeOffset? opensAt, DateTimeOffset? closesAt, DateTimeOffset now) =>
        status == RecruitmentCodes.Published && PostingAudience.IsPublic(internalOnly, publicFrom, now) && (opensAt is null || opensAt <= now) && (closesAt is null || closesAt > now);

    /// <summary>Whether an internal posting (shown to employees only) takes applications now (S1.66d, item 22): published, <c>internal_only</c> and inside its dates.</summary>
    public static bool AcceptingInternal(string status, bool internalOnly, DateTimeOffset? opensAt, DateTimeOffset? closesAt, DateTimeOffset now) =>
        status == RecruitmentCodes.Published && internalOnly && (opensAt is null || opensAt <= now) && (closesAt is null || closesAt > now);
}
