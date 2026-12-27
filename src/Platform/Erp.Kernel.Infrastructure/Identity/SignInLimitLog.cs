using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Audit;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Identity;
using Erp.Kernel.Infrastructure.Audit;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Identity;

/// <summary>The security event <c>iam.sign_in.limit_reached</c> (<see cref="ISignInLimitLog"/>). The request was already answered, so a database that cannot be reached loses the event and nothing else.</summary>
public sealed class SignInLimitLog(ITenantConnectionProvider database, IClock clock, ILogger<SignInLimitLog> log) : ISignInLimitLog
{
    public const string EventType = "iam.sign_in.limit_reached";

    private static readonly Action<ILogger, Exception?> NotWritten =
        LoggerMessage.Define(LogLevel.Warning, new EventId(6112, "SignInLimitNotWritten"), "The security event of a sign-in limit could not be written.");

    public async Task RecordAsync(string signInStep, int limit, string? address, CancellationToken cancellationToken)
    {
        try
        {
            await using var c = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
            await AuditDb.AppendSecurityEventAsync(c, null, new SecurityEventRecord(clock.UtcNow, EventType, null, signInStep, Severities.Warning,
                new JsonObject { ["limit"] = limit, ["ip_address"] = address, ["correlation_id"] = AuditAmbient.Current?.CorrelationId }, BaselineSeed.SystemUserId), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is NpgsqlException or InvalidOperationException) // no customer bound (an unknown host name) or no database
        {
            NotWritten(log, e);
        }
    }
}
