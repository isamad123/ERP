using System.Text.Json.Nodes;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Payroll;

/// <summary>
/// The body of <c>POST /api/hrm/pay/whatif</c> (slice S1.75a item 1, FR-HRM-PAY-36): the run whose stored snapshots are worked out again (or a period: its regular run), the change
/// set, and optionally the people to look at (nobody named: everybody of the run the caller may read with the salary class).
/// </summary>
public sealed record WhatIfInput(Guid? RunId, Guid? PayPeriodId, IReadOnlyList<WhatIfChange>? Changes, IReadOnlyList<Guid>? EmploymentIds);

/// <summary>
/// The what-if simulation (slice S1.75a item 1; FR-HRM-PAY-36): a calculation over a run's stored snapshots with a change set in place, by the pure engine, writing nothing and
/// never feeding a pay run. Permission <c>hrm.pay.simulate</c>, the run and the people in the caller's results scope, the salary class (else forbidden or left out), every
/// simulation in the access log. The same service gives the rows of the optional export.
/// </summary>
public interface IWhatIfService
{
    Task<PeopleResult> SimulateAsync(WhatIfInput input, CancellationToken cancellationToken);

    /// <summary>One page of the export's rows (a row per person and component) for a simulation, by employee number after <paramref name="after"/>; null when the caller may not run it.</summary>
    Task<WhatIfExportPage?> ExportPageAsync(WhatIfInput input, string? after, int people, CancellationToken cancellationToken);
}

/// <summary>A page of export rows and the cursor of the next page (null at the end).</summary>
public sealed record WhatIfExportPage(IReadOnlyList<JsonObject> Rows, string? Next);
