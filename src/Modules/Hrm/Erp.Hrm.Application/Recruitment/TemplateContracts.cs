using System.Text.RegularExpressions;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Recruitment;

/// <summary>A text template of recruitment as HR writes it (G15, R-3533; FR-HRM-REC-02, -10): <c>posting</c> (a job advert, simple formatted text) or <c>offer</c> (the terms of an offer, plain text).</summary>
public sealed record RecruitmentTemplateWrite(string? Kind, string? Code, IReadOnlyDictionary<string, string>? Name, string? TextEn, string? TextUr, bool? IsActive, long? RowVersion);

/// <summary>
/// The texts job adverts and offers start from, and the choices the recruitment forms offer (G15, R-3533). The texts live in the option lists <c>hrm.posting_templates</c> and
/// <c>hrm.offer_templates</c>, which belong to the whole customer: writing them needs <c>hrm.pipelines.manage</c> for all companies.
/// </summary>
public interface IRecruitmentTemplates
{
    /// <summary>What the forms offer: the kinds of job, and the templates by name with the languages each has a text in. No text.</summary>
    Task<PeopleResult> ChoicesAsync(CancellationToken cancellationToken);

    Task<PeopleResult> ListAsync(CancellationToken cancellationToken);

    Task<PeopleResult> CreateAsync(RecruitmentTemplateWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> UpdateAsync(Guid id, RecruitmentTemplateWrite write, CancellationToken cancellationToken);
}

/// <summary>The pure rules of the templates.</summary>
public static partial class TemplateRules
{
    public const string Posting = "posting";
    public const string Offer = "offer";
    public const string UnknownWord = "errors.hrm.template.unknown_word";
    public const string TextRequired = "errors.hrm.template.text_required";
    public const int OfferLength = 20_000;

    /// <summary>The words in braces an offer text may use; each is replaced when the offer is sent for approval.</summary>
    public static readonly string[] OfferWords = ["candidate_name", "job_title", "start_date", "expires", "lines"];

    /// <summary>The words in braces of a text that are none of <see cref="OfferWords"/>: they would reach the candidate as they stand.</summary>
    public static IReadOnlyList<string> UnknownWords(string? text) =>
        text is null ? [] : [.. Braces().Matches(text).Select(m => m.Groups[1].Value).Where(w => !OfferWords.Contains(w, StringComparer.Ordinal)).Distinct(StringComparer.Ordinal)];

    [GeneratedRegex(@"\{([^{}\r\n]{0,60})\}")]
    private static partial Regex Braces();
}
