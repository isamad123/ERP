using System.Net.Sockets;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Migration;

/// <summary>
/// What the control plane records about a failed migration (slice S1.63a, ruling R-675): a code and a text built only from the migration file's name,
/// the SQLSTATE and the constraint name. The database's own message is never kept: it can quote a customer's values (a key, a name in a raised
/// exception), and a connection error can quote a host or a login. The operator who ran the migrator sees the full message in their own terminal.
/// </summary>
public static class MigrationFailure
{
    public const string BackupFailed = "backup_failed";
    public const string MigrationFailed = "migration_failed";
    public const string ChecksumChanged = "checksum_changed";
    public const string SetupFailed = "setup_failed";
    public const string Unreachable = "unreachable";
    public const string Failed = "failed";

    public static (string Code, string Text) Describe(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception switch
        {
            MigrationFailedException m => (MigrationFailed, $"{m.Script}: SQLSTATE {m.SqlState}{Constraint(m.ConstraintName)}"),
            MigrationChecksumException c => (ChecksumChanged, $"{c.Script}: changed after it was applied"),
            PostgresException p => (SetupFailed, $"SQLSTATE {p.SqlState}{Constraint(p.ConstraintName)}"),
            NpgsqlException or SocketException or TimeoutException => (Unreachable, "the database could not be reached"),
            _ => (Failed, exception.GetType().Name),
        };
    }

    private static string Constraint(string? name) => string.IsNullOrEmpty(name) ? string.Empty : $" ({name})";
}
