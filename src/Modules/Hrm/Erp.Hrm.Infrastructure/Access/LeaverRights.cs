using Erp.Hrm.Contracts.Letters;
using Erp.Hrm.Contracts.Payroll;
using Erp.Kernel.Contracts.Access;

namespace Erp.Hrm.Infrastructure.Access;

/// <summary>
/// What a person who left may still do with the limited sign-in (gap part G24, R-3419, R-3861): read their own settlement, payslips and tax certificates, and acknowledge the settlement (its statement
/// and letter are letters of the person: the two letter codes are for them, and the pages of letters stay closed). Only what the roles they hold gave them already, only their own; a new code here needs the product owner's word and its address in the test <c>LeaverAccessTests</c>.
/// </summary>
internal static class LeaverRights
{
    public static LeaverPermissions List { get; } = new("hrm", [SettlementPermissions.Acknowledge, PayslipPermissions.OwnRead, LetterPermissions.Read, LetterPermissions.Acknowledge]);
}
