using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Payroll;

/// <summary>
/// One payroll team's view of every company it works for (slice S1.75b, FR-HRM-PAY-37, FR-XM-27, R-2069): per pay group in the caller's scope the period that holds a day, its runs with
/// their stage, the open problems, the payments and the journal. Read only; an amount is shown per run in its own currency and never added across companies or currencies.
/// </summary>
public interface IPayCompaniesService
{
    Task<PeopleResult> OverviewAsync(DateOnly? day, CancellationToken cancellationToken);
}
