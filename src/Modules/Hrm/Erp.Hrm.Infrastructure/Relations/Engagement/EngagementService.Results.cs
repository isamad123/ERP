using Erp.Hrm.Application.Generated;
using System.Text.Json;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Domain.Generated;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Relations.Engagement;

internal sealed partial class EngagementService
{
    private sealed record Sheet(JsonElement Answers, string Key);

    private static string Seg(JsonElement segment, string key) =>
        segment.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "none";

    private static object Aggregate(Question q, IReadOnlyCollection<Sheet> sheets, bool withText)
    {
        var values = sheets.Where(s => s.Answers.TryGetProperty(q.Code, out _)).Select(s => s.Answers.GetProperty(q.Code)).ToList();
        switch (q.Type)
        {
            case "rating":
            {
                var n = values.Where(v => v.ValueKind == JsonValueKind.Number).Select(v => v.GetInt32()).ToList();
                return new { code = q.Code, text = q.Text, type = q.Type, answered = n.Count, average = EngagementRules.Average(n), distribution = Enumerable.Range(1, 5).Select(r => new { rating = r, count = n.Count(x => x == r) }) };
            }

            case "choice":
            {
                var picked = values.Select(v => v.GetString()).ToList();
                return new { code = q.Code, text = q.Text, type = q.Type, answered = picked.Count, options = q.Options.Select(o => new { code = o.Code, text = o.Text, count = picked.Count(p => p == o.Code), percent = EngagementRules.Percent(picked.Count(p => p == o.Code), picked.Count) }) };
            }

            default:
                // free text can name people, so it appears only in the overall result, in a stable alphabetical order that shows nothing of the order of arrival
                return new { code = q.Code, text = q.Text, type = q.Type, answered = values.Count, comments = withText ? values.Select(v => v.GetString()!).OrderBy(t => t, StringComparer.Ordinal).ToList() : null };
        }
    }

    public async Task<PeopleResult> SurveyResultsAsync(Guid id, string? by, CancellationToken cancellationToken)
    {
        if (!await MayAsync(EngagementPermissions.SurveysResults, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var survey = await db.Set<Survey>().AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, cancellationToken).ConfigureAwait(false);
        if (survey is null || !await AllowedAsync(survey, SurveyAccess.Scope, "results", cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        // one key per survey, fixed when it was made: two breakdowns of one survey would subtract to a group of one (review S1.72c-2 H2)
        if (by is not null && by != survey.BreakdownBy)
        {
            return PeopleResult.Invalid(ByInvalid);
        }

        if (survey.Status != "closed")
        {
            return PeopleResult.Conflict(NotClosed); // while it is open a result that moves would show how the next person answered (R-1552)
        }

        var rows = await db.Set<SurveyResponse>().AsNoTracking().Where(r => r.SurveyId == id).Select(r => new { r.Answers, r.Segment }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var sheets = rows.Select(r => new Sheet(r.Answers.RootElement, survey.BreakdownBy is { } key ? Seg(r.Segment.RootElement, key) : "none")).ToList();
        var asked = await db.Set<SurveyInvite>().AsNoTracking().CountAsync(i => i.SurveyId == id, cancellationToken).ConfigureAwait(false);
        var (floor, split) = EngagementRules.Kept(survey.MinGroup, await MinGroupAsync(cancellationToken).ConfigureAwait(false)); // the number of the day it closed stays (R-3351)
        var min = split ? floor : 0;
        await accessLog.RecordAsync("hrm.surveys", id, [by is null ? "results" : "results_by_" + by], "view", sheets.Count, cancellationToken).ConfigureAwait(false);

        if (sheets.Count < floor)
        {
            return Done(new { surveyId = id, shown = false, reason = "below_minimum_group", asked, responses = (int?)null, responseRate = (string?)null });
        }

        var questions = QuestionsOf(survey.Questions);
        var overall = questions.Select(q => Aggregate(q, sheets, withText: true)).ToList();
        object? breakdown = null;
        string? breakdownNote = null;
        if (by is not null)
        {
            var groups = sheets.GroupBy(s => s.Key).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            var shaped = EngagementRules.Shape([.. groups.Select(g => new SegmentCell(g.Key, g.Value.Count))], min);
            if (shaped.Suppressed)
            {
                breakdownNote = EngagementRules.BreakdownAllowed(min) ? "small_groups_hidden" : "minimum_group_not_set";
            }
            else
            {
                var names = new Dictionary<string, object?>(StringComparer.Ordinal);
                if (by is "unit" or "location")
                {
                    var ids = shaped.Shown.Select(c => Guid.TryParse(c.Key, out var g) ? g : (Guid?)null).Where(g => g is not null).Select(g => g!.Value).ToList();
                    var kind = by == "unit" ? OrgRecordKind.OrgUnit : OrgRecordKind.Location;
                    foreach (var r in await org.FindAsync(kind, ids, cancellationToken).ConfigureAwait(false))
                    {
                        names[r.Id.ToString("D")] = new { code = r.Code, name = r.Name };
                    }
                }

                var cells = shaped.Shown.Select(c => new { key = c.Key, label = names.GetValueOrDefault(c.Key), responses = c.Count, results = questions.Where(q => q.Type != "text").Select(q => Aggregate(q, groups[c.Key], withText: false)) }).ToList<object>();
                if (shaped.PoolShown)
                {
                    var pool = groups.Where(g => g.Value.Count < floor).SelectMany(g => g.Value).ToList();
                    cells.Add(new { key = "small_groups_combined", label = (object?)null, responses = pool.Count, results = questions.Where(q => q.Type != "text").Select(q => Aggregate(q, pool, withText: false)) });
                }

                breakdown = cells;
            }
        }

        return Done(new
        {
            surveyId = id,
            shown = true,
            reason = (string?)null,
            asked,
            responses = (int?)sheets.Count,
            responseRate = (string?)EngagementRules.Percent(sheets.Count, asked),
            minimumGroup = floor,
            results = overall,
            by,
            breakdown,
            breakdownNote,
        });
    }
}
