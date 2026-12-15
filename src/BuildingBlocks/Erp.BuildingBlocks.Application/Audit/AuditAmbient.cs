
namespace Erp.BuildingBlocks.Application.Audit;

/// <summary>
/// What the server knows about the current request for the audit log (slice S1.07): the correlation id it created, the
/// client address and the source. Set once per request by the correlation middleware; hand-written services that write
/// SQL directly (identity, access) read it here, because their helpers are static.
/// </summary>
public sealed record AuditRequestInfo(Guid CorrelationId, string? IpAddress, string Source);

/// <summary>The current request's <see cref="AuditRequestInfo"/>, flowing with the async call (null outside a request).</summary>
public static class AuditAmbient
{
    private static readonly AsyncLocal<AuditRequestInfo?> CurrentValue = new();

    public static AuditRequestInfo? Current
    {
        get => CurrentValue.Value;
        set => CurrentValue.Value = value;
    }

    private static readonly AsyncLocal<Guid?> AiConfirmer = new();

    /// <summary>
    /// The source when no request is running: the migrator and other operator processes act as the system. Inside an AI-assisted scope
    /// (<see cref="BeginAiAssisted"/>) the source is <c>ai</c>.
    /// </summary>
    public static string Source => AiConfirmer.Value is not null ? AuditSources.Ai : Current?.Source ?? AuditSources.System;

    /// <summary>The person confirming the changes of the current AI-assisted scope, or null outside one.</summary>
    public static Guid? AiConfirmedBy => AiConfirmer.Value;

    /// <summary>
    /// Marks every change written until the returned scope is disposed as made through AI and confirmed by <paramref name="audit"/>'s signed-in person
    /// (FR-KRN-AUD-06; slice S1.74a, R-1269). Server-side only: the confirming person is the request's own user, never a value from input, and a scope
    /// without a person (system, job, API client) is refused. The change log records source <c>ai</c> and that person as the actor.
    /// </summary>
    public static IDisposable BeginAiAssisted(IAuditContext audit)
    {
        ArgumentNullException.ThrowIfNull(audit);
        if (audit.ActorUserId is not { } person || audit.ActorKind != ActorKinds.User)
        {
            throw new InvalidOperationException("An AI-assisted change needs a signed-in person to confirm it.");
        }

        var previous = AiConfirmer.Value;
        AiConfirmer.Value = person;
        return new Scope(previous);
    }

    private sealed class Scope(Guid? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (!_disposed)
            {
                AiConfirmer.Value = previous;
                _disposed = true;
            }
        }
    }
}
