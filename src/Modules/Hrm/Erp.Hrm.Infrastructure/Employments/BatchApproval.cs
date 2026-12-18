namespace Erp.Hrm.Infrastructure.Employments;

/// <summary>
/// The approval of a whole batch standing in for each person's approval (review S1.73a M1; product owner ruling 2026-12-15, R-1350): while a bulk update or a restructure that a
/// second person approved is being applied, the employment events it writes for the people the approver saw in its preview are recorded as applied instead of being held again
/// for each person, whatever <c>hrm.employment_events.approval_kinds</c> says. Only the bulk-update and restructure services open it, in-process, for the event kind of their
/// batch and the people their approval fixed; nothing in a request can open it. FR-XM-32 holds through the batch's own approval: its requester, its creator and every person it
/// changes are subjects of that approval and never approve it.
/// </summary>
internal sealed class BatchApproval
{
    private Opened? _current;

    /// <summary>Opens the batch's approval for one person's change of <paramref name="kind"/>; disposing the answer closes it.</summary>
    public IDisposable Begin(string kind, Guid employmentId, Guid workflowInstanceId)
    {
        ArgumentException.ThrowIfNullOrEmpty(kind);
        if (_current is not null)
        {
            throw new InvalidOperationException("A batch approval is already open.");
        }

        var opened = new Opened(kind, employmentId, workflowInstanceId);
        _current = opened;
        return new Closer(this, opened);
    }

    /// <summary>The approval of the batch that covers this person's change of this kind, or null (a correction of an earlier event is never covered).</summary>
    public Guid? Covering(string kind, Guid employmentId, Guid? correctsEventId) =>
        _current is { } c && correctsEventId is null && string.Equals(c.Kind, kind, StringComparison.Ordinal) && c.EmploymentId == employmentId ? c.WorkflowInstanceId : null;

    private sealed record Opened(string Kind, Guid EmploymentId, Guid WorkflowInstanceId);

    private sealed class Closer(BatchApproval owner, Opened opened) : IDisposable
    {
        public void Dispose()
        {
            if (ReferenceEquals(owner._current, opened))
            {
                owner._current = null;
            }
        }
    }
}
