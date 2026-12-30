namespace Erp.Kernel.Contracts.Access;

/// <summary>
/// A kind of record whose existence is no secret, so an administrator may ask "can this person do this with it, and why" without reading the record (G26, B117, R-3926; FR-ADM-ROL-05). They name it by the
/// number everybody knows it by; the answer is yes or no with the roles as its reason, never a detail of the record, and it is the same "no" for a number that does not exist. A module registers one for each such kind.
/// <b>Every kind without one stays silent</b>: only somebody who can read the record gets an answer about it.
/// </summary>
public interface IExplainableRecord
{
    /// <summary>The resource, for example <c>hrm.employments</c>.</summary>
    string Resource { get; }

    /// <summary>The record with this number in the company; null when there is none.</summary>
    Task<Guid?> FindAsync(Guid companyId, string number, CancellationToken cancellationToken);
}
