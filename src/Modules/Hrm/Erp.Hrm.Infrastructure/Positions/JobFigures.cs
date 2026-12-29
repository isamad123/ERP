using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Generated;

namespace Erp.Hrm.Infrastructure.Positions;

/// <summary>
/// What the caller may read of the posts and the people in them once a customer classed one of those fields (R-3202; FR-ADM-SEC-05), for the organisation chart, the strength report and the list of holders:
/// their figures add up many people, so a field is open only to a caller who may read it for everybody in the company. Until a customer classes one, everything is open and nothing is looked up.
/// </summary>
/// <param name="Fte">The working share of a person: a holder's own, and every filled figure.</param>
/// <param name="Budget">The budget of a post.</param>
/// <param name="Sanctioned">The sanctioned count of a unit and grade (the headcount model).</param>
/// <param name="PersonTitle">The job title of a person.</param>
/// <param name="PostTitle">The title of a post.</param>
/// <param name="PersonGrade">The grade of a person.</param>
/// <param name="PostGrade">The grade of a post.</param>
/// <param name="BudgetGrade">The grade a sanctioned count is for.</param>
internal sealed record JobFigures(bool Fte, bool Budget, bool Sanctioned, bool PersonTitle, bool PostTitle, bool PersonGrade, bool PostGrade, bool BudgetGrade)
{
    private readonly List<(string Resource, string[] Fields)> _shown = [];

    /// <summary>Vacant, over and whether a post is filled need both figures.</summary>
    public bool Both => Fte && Budget;

    /// <summary>A post's title names what its holder is, and the other way round: in a list that shows both people and posts one closed title closes the other.</summary>
    public bool Title => PersonTitle && PostTitle;

    public bool Grade => PersonGrade && PostGrade && BudgetGrade;

    public static async Task<JobFigures> OfAsync(IFieldAccess fields, Guid companyId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var job = await fields.ClosedAsync(EmploymentAssignmentAccess.Fields, EmploymentAssignmentAccess.Scope.IsScoped, companyId, cancellationToken).ConfigureAwait(false);
        var post = await fields.ClosedAsync(PositionAccess.Fields, PositionAccess.Scope.IsScoped, companyId, cancellationToken).ConfigureAwait(false);
        var budget = await fields.ClosedAsync(HeadcountBudgetAccess.Fields, HeadcountBudgetAccess.Scope.IsScoped, companyId, cancellationToken).ConfigureAwait(false);
        var figures = new JobFigures(!job.Contains("fte"), !post.Contains("budgeted_fte"), !budget.Contains("sanctioned_count"), !job.Contains("title"), !post.Contains("title"), !job.Contains("grade_id"),
            !post.Contains("grade_id"), !budget.Contains("grade_id"));
        figures.Note(EmploymentAssignmentAccess.Fields, job, "fte", "title", "grade_id");
        figures.Note(PositionAccess.Fields, post, "budgeted_fte", "title", "grade_id");
        figures.Note(HeadcountBudgetAccess.Fields, budget, "sanctioned_count", "grade_id");
        return figures;
    }

    /// <summary>Logs that classed fields were shown (FR-KRN-AUD-03): nothing without a class.</summary>
    public async Task LogAsync(ISensitiveAccessLog log, string action, int rows, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(log);
        foreach (var (resource, shown) in rows == 0 ? [] : _shown)
        {
            await log.RecordAsync(resource, null, shown, action, rows, cancellationToken).ConfigureAwait(false);
        }
    }

    private void Note(FieldCatalog catalog, IReadOnlySet<string> closed, params string[] used)
    {
        if (FieldClassOverlay.Current?.KeysOf(catalog.Resource).Where(k => used.Contains(k, StringComparer.Ordinal) && !closed.Contains(k)).ToArray() is { Length: > 0 } shown)
        {
            _shown.Add((catalog.Resource, shown));
        }
    }
}
