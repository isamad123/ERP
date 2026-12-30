using System.Data.Common;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Attendance.Sites;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Itg;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Engine;

/// <summary>
/// The import type <c>hrm.pay_inputs</c> (slice S1.86 item 6; FR-HRM-PAY-07 "importable from files", closes R-174; R-2414): one row is one one-time input, named by codes (company, employee
/// number, pay group, the first day of the pay period, component) and written by the pay-input service (<see cref="PayInputService"/>) on the import engine's transaction. This writer only turns
/// codes into records: the permission, the data scope, the edit access to amounts, the pay group, closed and locked periods, the component and "never your own pay" are the service's, so a
/// file can do nothing the page cannot. A row is stored with source <c>import</c> and its batch. It reports no record: an input is cancelled, never deleted by the rollback of a batch.
/// </summary>
internal sealed class PayInputImportWriter(HrmDbContext db, IPayInputService inputs) : IModuleImportWriter
{
    public const string TypeCode = "hrm.pay_inputs";
    public const string LookupUnknown = "errors.import.lookup_unknown";
    public const string PeriodUnknown = "errors.hrm.pay.input.period_unknown";

    public string Code => TypeCode;

    public async Task<ModuleImportOutcome> WriteAsync(ModuleImportRow row, Guid? existingId, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(transaction);
        if (row.BatchId is not { } batch)
        {
            throw new InvalidOperationException("A pay input is imported only as part of a batch."); // without it the row would pass for one typed by hand
        }

        await SiteImportSupport.AttachAsync(db, transaction, cancellationToken).ConfigureAwait(false);
        try
        {
            var v = row.Values;
            var company = SiteImportSupport.Id(v, "companyId");
            var number = SiteImportSupport.Text(v, "employeeNo");
            var employment = await db.Set<Employment>().AsNoTracking().Where(e => e.CompanyId == company && e.EmployeeNo == number)
                .Select(e => (Guid?)e.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (employment is null)
            {
                return ModuleImportOutcome.Failed(new ModuleImportError("employee_no", LookupUnknown));
            }

            var group = SiteImportSupport.Id(v, "payGroupId");
            var start = SiteImportSupport.Date(v, "periodStart");
            var period = await db.Set<PayPeriod>().AsNoTracking().Where(p => p.CompanyId == company && p.PayGroupId == group && p.StartDate == start)
                .Select(p => (Guid?)p.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (period is null)
            {
                return ModuleImportOutcome.Failed(new ModuleImportError("period_start", PeriodUnknown));
            }

            var line = new PayInputLine(employment, period, SiteImportSupport.Id(v, "componentId"), SiteImportSupport.Number(v, "amount"), SiteImportSupport.Number(v, "units"), null, null);
            var made = await inputs.AddAsync(new PayInputsRequest([line]), batch, cancellationToken).ConfigureAwait(false);
            // Pending: the row waits with the others of the file for a payroll manager (R-3415).
            return made.Outcome is PeopleOutcome.Created or PeopleOutcome.Pending ? ModuleImportOutcome.Done("created") : Refused(made);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>The service's refusal next to the column it is about. An employee outside the caller's scope reads like one who does not exist.</summary>
    private static ModuleImportOutcome Refused(PeopleResult result) =>
        result.FieldErrors is { Count: > 0 } fields
            ? ModuleImportOutcome.Failed([.. fields.SelectMany(f => f.Value.Select(key => new ModuleImportError(ColumnOf(f.Key, key), key == "errors.data.not_found" ? LookupUnknown : key)))])
            : ModuleImportOutcome.Failed(new ModuleImportError(null, result.Error ?? "errors.import.row_failed"));

    private static string? ColumnOf(string field, string key) => field[(field.LastIndexOf('.') + 1)..] switch
    {
        "employmentId" => "employee_no",
        "payPeriodId" => key == PayInputService.NotInGroup ? "pay_group" : "period_start",
        "componentId" => "component",
        "amount" => "amount",
        "units" => "units",
        _ => null,
    };
}
