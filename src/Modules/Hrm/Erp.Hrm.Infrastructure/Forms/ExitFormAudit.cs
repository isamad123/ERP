using System.Data.Common;
using Erp.BuildingBlocks.Application.Audit;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Forms;

/// <summary>
/// The change log never records what a leaver answered in the exit form (slice S1.71c, FR-HRM-ONB-05, R-1742): a line manager reads the history of the team's records, so the answers and the
/// score are left out of the entry. Who wrote it and when stay; the answers live only in the response itself.
/// </summary>
internal sealed class ExitFormAudit : IAuditAnonymity
{
    private static readonly IReadOnlySet<string> Hidden = new HashSet<string>(StringComparer.Ordinal) { "answers", "score" };

    public IReadOnlySet<string> Tables { get; } = new HashSet<string>(StringComparer.Ordinal) { "hrm.form_responses" };

    public async Task<AuditAnonymised?> CheckAsync(string table, Guid entityId, DbConnection connection, DbTransaction? transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var command = new NpgsqlCommand("select exists (select 1 from hrm.form_responses where id = $1 and context_type = 'exit')", (NpgsqlConnection)connection, (NpgsqlTransaction?)transaction);
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid, Value = entityId });
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true ? new AuditAnonymised(Hidden, KeepActor: true) : null;
    }
}
