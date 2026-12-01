using System.Text.Json;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;

namespace Erp.Hrm.Infrastructure.Payroll.Payslips;

/// <summary>
/// Tells an employee a payslip is ready (slice S1.40b Build item 8): the event <c>hrm.payslip.available</c> goes to the outbox in the caller's transaction, the notification consumer makes the
/// in-app item and the e-mail (text and link only: no amount and no password, GHR-06; the delivery log withholds the text of every <c>.payslip</c> event), and one row of the delivery log
/// records who asked, when and how it ended. The e-mail is a link to the employee's payslips: the file stays behind the sign-in (R-381).
/// </summary>
internal sealed class PayslipNotifier(HrmDbContext db)
{
    public const string NoUser = "errors.hrm.payslip.no_user";

    /// <summary>Adds the event and the delivery row to the context (the caller saves).</summary>
    public PayslipDelivery Queue(Payslip slip, Employment employment, PayPeriod period, int attempt, Guid? requestedBy, DateTimeOffset now, Guid by)
    {
        ArgumentNullException.ThrowIfNull(slip);
        ArgumentNullException.ThrowIfNull(employment);
        ArgumentNullException.ThrowIfNull(period);
        var delivery = new PayslipDelivery
        {
            Id = Guid.CreateVersion7(now), CompanyId = slip.CompanyId, PayslipId = slip.Id, EmploymentId = slip.EmploymentId, Channel = "email", Attempt = attempt, RequestedBy = requestedBy,
            CreatedAt = now, CreatedBy = by,
        };
        if (employment.UserRef is not { } user)
        {
            (delivery.Status, delivery.Reason) = ("skipped", NoUser);
        }
        else
        {
            delivery.Status = "queued";
            delivery.DeliveredAt = now;
            db.Add(new OutboxMessage
            {
                Id = Guid.CreateVersion7(now), OccurredAt = now, EventType = PayslipEvents.Available, AggregateType = "hrm.payslip", AggregateId = slip.Id,
                Payload = JsonSerializer.SerializeToDocument(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["payslip_id"] = slip.Id,
                    ["employment_id"] = employment.Id,
                    ["company_id"] = slip.CompanyId,
                    ["employee_no"] = employment.EmployeeNo,
                    ["employee_user_id"] = user,
                    ["period"] = $"{period.TaxYear}/{period.PeriodNo}",
                    ["link"] = $"/me/payslips?slip={slip.Id}",
                }, JsonSerializerOptions.Web),
                Headers = JsonSerializer.SerializeToDocument(new { actor = by }, JsonSerializerOptions.Web),
            });
        }

        db.Add(delivery);
        return delivery;
    }
}
