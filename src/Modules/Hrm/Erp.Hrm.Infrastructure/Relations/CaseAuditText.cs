using System.Data.Common;
using Erp.BuildingBlocks.Application.Audit;

namespace Erp.Hrm.Infrastructure.Relations;

/// <summary>
/// The change log never records the free-text reasons of a case (review S1.72 part b M3; R-1302, GHR-05): why a case was closed, held or released, why a member
/// left, a stage move's reason, an action's note and an export's reason and decision note. The change log is never purged, so a reason kept there would outlive the
/// case's retention; the entry still names the writer, the time and every other column. The text itself lives only in the case's own rows, which the purge empties
/// (and whose updates then copy nothing into the change log either).
/// </summary>
internal sealed class CaseAuditText : IAuditAnonymity
{
    private static readonly Dictionary<string, IReadOnlySet<string>> Hidden = new(StringComparer.Ordinal)
    {
        ["hrm.cases"] = new HashSet<string>(StringComparer.Ordinal) { "close_reason", "legal_hold_reason", "hold_release_reason" },
        ["hrm.case_members"] = new HashSet<string>(StringComparer.Ordinal) { "removed_reason" },
        ["hrm.case_stage_log"] = new HashSet<string>(StringComparer.Ordinal) { "reason" },
        ["hrm.case_actions"] = new HashSet<string>(StringComparer.Ordinal) { "resolution_note" },
        ["hrm.case_exports"] = new HashSet<string>(StringComparer.Ordinal) { "reason", "decision_note" },
    };

    public IReadOnlySet<string> Tables { get; } = new HashSet<string>(Hidden.Keys, StringComparer.Ordinal);

    public Task<AuditAnonymised?> CheckAsync(string table, Guid entityId, DbConnection connection, DbTransaction? transaction, CancellationToken cancellationToken) =>
        Task.FromResult<AuditAnonymised?>(Hidden.TryGetValue(table, out var columns) ? new AuditAnonymised(columns, KeepActor: true) : null);
}
