using System.Data.Common;
using Erp.BuildingBlocks.Application.Audit;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>
/// The change log never records the free text interviewers, assessors and recruiters write about a candidate (slice S1.66c, review H1, BR-12). The tables below reach the candidate only through an
/// application, so their text cannot be put under the candidate's audit key (a personal field class needs a person locator on the table itself); the entry therefore leaves the text out and
/// still names the writer, the time and the columns changed. The text itself is cleared by retention and erasure.
/// </summary>
internal sealed class RecruitmentAuditAnonymity : IAuditAnonymity
{
    private static readonly Dictionary<string, IReadOnlySet<string>> Hidden = new(StringComparer.Ordinal)
    {
        ["hrm.interviews"] = new HashSet<string>(StringComparer.Ordinal) { "link", "location", "change_reason" },
        ["hrm.scorecards"] = new HashSet<string>(StringComparer.Ordinal) { "comment" },
        ["hrm.scorecard_scores"] = new HashSet<string>(StringComparer.Ordinal) { "comment" },
        ["hrm.assessments"] = new HashSet<string>(StringComparer.Ordinal) { "summary" },
        ["hrm.offer_lines"] = new HashSet<string>(StringComparer.Ordinal) { "note" },
    };

    public IReadOnlySet<string> Tables { get; } = new HashSet<string>(Hidden.Keys, StringComparer.Ordinal);

    public Task<AuditAnonymised?> CheckAsync(string table, Guid entityId, DbConnection connection, DbTransaction? transaction, CancellationToken cancellationToken) =>
        Task.FromResult<AuditAnonymised?>(Hidden.TryGetValue(table, out var columns) ? new AuditAnonymised(columns, KeepActor: true) : null);
}
