using System.Data.Common;
using Erp.BuildingBlocks.Application.Audit;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Performance.Reviews;

/// <summary>
/// The change log never records who rated in an anonymous review (slice S1.49b, CR-113; acceptance: no audit entry reveals the rater). For an anonymous assignment the entry leaves out the reviewer and the
/// reason for declining; for the answer of an anonymous assignment it leaves out the respondent, the answers and the score. Both entries name the system as the actor, with no address and no request, so the
/// log shows that a row changed and nothing about who did it. The assignment and its answers are still found in the change log by their ids, and every other review (self, manager, skip-level) is logged as usual.
/// </summary>
internal sealed class ReviewAuditAnonymity : IAuditAnonymity
{
    private static readonly IReadOnlySet<string> AssignmentColumns = new HashSet<string>(StringComparer.Ordinal) { "reviewer_employment_id", "decline_reason", "form_response_id", "announced_at", "reminder_stage" };
    private static readonly IReadOnlySet<string> ResponseColumns = new HashSet<string>(StringComparer.Ordinal) { "respondent_employment_id", "answers", "score" };

    public IReadOnlySet<string> Tables { get; } = new HashSet<string>(StringComparer.Ordinal) { "hrm.review_assignments", "hrm.form_responses" };

    public async Task<AuditAnonymised?> CheckAsync(string table, Guid entityId, DbConnection connection, DbTransaction? transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var sql = table == "hrm.review_assignments"
            ? "select exists (select 1 from hrm.review_assignments where id = $1 and is_anonymous)"
            : "select exists (select 1 from hrm.form_responses r join hrm.review_assignments a on a.id = r.context_id where r.id = $1 and r.context_type = 'review' and a.is_anonymous)";
        await using var command = new NpgsqlCommand(sql, (NpgsqlConnection)connection, (NpgsqlTransaction?)transaction);
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid, Value = entityId });
        var anonymous = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
        return anonymous ? new AuditAnonymised(table == "hrm.review_assignments" ? AssignmentColumns : ResponseColumns) : null;
    }
}
