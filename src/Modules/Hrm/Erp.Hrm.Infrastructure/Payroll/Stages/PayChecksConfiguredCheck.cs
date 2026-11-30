using System.Text.Json;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Generated;
using Erp.Kernel.Contracts.Settings;

namespace Erp.Hrm.Infrastructure.Payroll.Stages;

/// <summary>
/// <c>pay_checks_configured</c> (slice S1.38a, ruling Q2; FR-HRM-PAY-11, -13; R-243): the company has set the thresholds and lists of the payroll checks that have
/// no product default: the change warning (<c>hrm.pay.variance_threshold_percent</c>), the second approver above a change
/// (<c>hrm.pay.dual_approval_variance_percent</c>) and the identifier kinds that count as a tax identifier (<c>hrm.pay.tax_id_kinds</c>). While one is not set
/// its check is off, and this item fails so the checklist says so (no employee is named).
/// </summary>
internal sealed class PayChecksConfiguredCheck(ISettings settings) : IPayReadinessCheck
{
    public string Code => "pay_checks_configured";

    public async Task<ReadinessOutcome> CheckAsync(ReadinessContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var at = new SettingContext(context.CompanyId, null);
        var variance = (await settings.GetAsync(HrmSettingKeys.HrmPayVarianceThresholdPercent, at, cancellationToken).ConfigureAwait(false)).Value;
        var dual = (await settings.GetAsync(HrmSettingKeys.HrmPayDualApprovalVariancePercent, at, cancellationToken).ConfigureAwait(false)).Value;
        var kinds = (await settings.GetAsync(HrmSettingKeys.HrmPayTaxIdKinds, at, cancellationToken).ConfigureAwait(false)).Value;
        var set = Positive(variance) && Positive(dual) && kinds.ValueKind == JsonValueKind.Array && kinds.GetArrayLength() > 0;
        return new ReadinessOutcome(set ? ReadinessStatus.Passed : ReadinessStatus.Failed);
    }

    private static bool Positive(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var d) && d > 0m;
}
