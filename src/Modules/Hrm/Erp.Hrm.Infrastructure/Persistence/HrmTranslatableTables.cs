using Erp.Kernel.Contracts.Texts;

namespace Erp.Hrm.Infrastructure.Persistence;

/// <summary>HR's master data a translator may name (S1.74c, FR-KRN-LOC-05). Versioned records (policies, case types, published forms) are not listed.</summary>
public static class HrmTranslatableTables
{
    public static IReadOnlyList<TranslatableTable> All { get; } =
    [
        new("hrm.grades", SoftDeleted: true), new("hrm.shifts", SoftDeleted: true), new("hrm.leave_types", SoftDeleted: true), new("hrm.pay_groups", SoftDeleted: true),
        new("hrm.pay_components", SoftDeleted: true), new("hrm.salary_structures", SoftDeleted: true), new("hrm.loan_types", SoftDeleted: true),
        new("hrm.expense_categories", SoftDeleted: true), new("hrm.benefit_plans", SoftDeleted: true), new("hrm.courses", SoftDeleted: true),
        new("hrm.talent_pools", SoftDeleted: true), new("hrm.helpdesk_queues"), new("hrm.helpdesk_categories"), new("hrm.asset_types"),
    ];
}
