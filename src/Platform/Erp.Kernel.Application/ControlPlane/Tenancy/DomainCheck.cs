namespace Erp.Kernel.Application.ControlPlane.Tenancy;

/// <summary>
/// The anonymous answer that proves a custom domain reaches this installation (S1.74a-r1, FR-KRN-TEN-08, R-1254): true only for the token of a pending domain;
/// it never says which customer the domain belongs to.
/// </summary>
public interface IDomainCheck
{
    Task<bool> IsPendingTokenAsync(string token, CancellationToken cancellationToken);
}
