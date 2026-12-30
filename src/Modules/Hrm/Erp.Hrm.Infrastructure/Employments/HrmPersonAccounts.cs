using System.Data.Common;
using Erp.Kernel.Contracts.Access;
using Npgsql;
using NpgsqlTypes;

namespace Erp.Hrm.Infrastructure.Employments;

/// <summary>
/// The HR module's answer to "which accounts are one person" (X4, CR-264, R-3890, R-3891; FR-XM-32): the sign-ins of every employment of the person, an earlier one and one in another company included.
/// For a document it starts from the employment the document names, so it also finds the person when that employment has no sign-in of its own. <see cref="Documents"/> says for each approval type whose
/// document it is; a type about nobody in particular stands in <see cref="AboutNobody"/> with its reason, and a test asks that every type stands in one of the two.
/// </summary>
internal sealed class HrmPersonAccounts : IPersonAccounts
{
    /// <summary>For each approval type the people its document ($1) is about: a query of person ids.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Documents = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["hrm.employment_event"] = Of("employment_events"),
        ["hrm.strength_exception"] = Of("strength_exceptions"),
        ["hrm.regularization"] = Of("regularization_requests"),
        ["hrm.duty_request"] = Of("duty_requests"),
        ["hrm.leave_request"] = Of("leave_requests"),
        ["hrm.leave_cancellation"] = Of("leave_requests"),
        ["hrm.overtime"] = Of("overtime_entries"),
        ["hrm.attendance_penalty_waiver"] = Of("attendance_penalties"),
        ["hrm.attendance_adjustment"] = Of("attendance_adjustments"),
        ["hrm.loan_application"] = Of("loans"),
        ["hrm.loan_change"] = Of("loan_change_requests"),
        ["hrm.expense_claim"] = Of("expense_claims"),
        ["hrm.timesheet"] = Of("timesheets"),
        ["hrm.travel_request"] = Of("travel_requests"),
        ["hrm.enrolment"] = Of("session_enrollments"),
        ["hrm.bond_waiver"] = Of("training_bonds"),
        ["hrm.privacy_request"] = "select d.person_id from hrm.privacy_requests d where d.id = $1",
        ["hrm.erasure_approval"] = "select d.person_id from hrm.privacy_requests d where d.id = $1",
        ["hrm.increment_proposal"] = Of("increment_proposals"),
        ["hrm.form_response"] = Of("form_responses", "subject_employment_id"),
        ["hrm.letter"] = Of("employee_letters"),
        ["hrm.salary_letter"] = Of("employee_letters"),
        ["hrm.goal"] = Of("goals", "owner_employment_id"),
        ["hrm.separation"] = Of("separations"),
        ["hrm.probation_review"] = Of("probation_records"),
        ["hrm.change_request"] = Of("change_requests"),
        ["hrm.review_signoff"] = Of("review_participants"),
        ["hrm.calibration"] = Of("calibration_adjustments"),
        ["hrm.tax_declaration"] = Of("tax_declarations"),
        ["hrm.final_settlement"] = Of("final_settlements"),
        ["hrm.settlement_writeoff"] = "select e.person_id from hrm.final_settlement_items d join hrm.final_settlements s on s.id = d.settlement_id join hrm.employments e on e.id = s.employment_id where d.id = $1",
        ["hrm.location_exception"] = Of("attendance_exceptions"),
        ["hrm.task_review"] = "select e.person_id from hrm.task_assignees d join hrm.employments e on e.id = d.employment_id where d.task_id = $1 and d.active",
        ["hrm.bulk_update"] = "select e.person_id from hrm.bulk_update_items d join hrm.employments e on e.id = d.employment_id where d.bulk_update_id = $1 and d.status = 'planned'",
        ["hrm.bulk_update_rollback"] = "select e.person_id from hrm.bulk_update_items d join hrm.employments e on e.id = d.employment_id where d.bulk_update_id = $1 and d.status = 'applied'",
        ["hrm.restructure"] = "select e.person_id from hrm.restructures d cross join lateral jsonb_array_elements_text(coalesce(d.approved_people, '[]'::jsonb)) p(id) join hrm.employments e on e.id = p.id::uuid where d.id = $1",
        ["hrm.requisition"] = Of("requisitions", "hiring_manager_employment_id"),
        // The internal candidate the offer is made to, by whatever candidate record was merged into theirs, and the hiring manager (review S1.66d H3).
        ["hrm.offer"] = """
            with recursive same as (select d.candidate_id as id from hrm.offers d where d.id = $1 union select m.id from hrm.candidates m join same on m.merged_into_id = same.id)
            select e.person_id from same join hrm.candidates c on c.id = same.id join hrm.employments e on e.id = c.employment_id
            union select e.person_id from hrm.offers d join hrm.applications a on a.id = d.application_id join hrm.requisitions r on r.id = a.requisition_id
                join hrm.employments e on e.id = r.hiring_manager_employment_id where d.id = $1
            """,
        // The runs that pay out a claim, a held salary or part of the month early (S1.62b, S1.82a); in a regular run everybody is paid, whoever approves it.
        ["hrm.pay_run"] = """
            select e.person_id from hrm.pay_run_employees d join hrm.pay_runs r on r.id = d.pay_run_id join hrm.employments e on e.id = d.employment_id
            where d.pay_run_id = $1 and d.status <> 'excluded' and r.kind in ('expense_payment', 'held_release', 'early_salary')
            """,
    };

    /// <summary>The approval types whose document is about nobody in particular: the people who made it are known to the engine by their accounts.</summary>
    internal static readonly IReadOnlyDictionary<string, string> AboutNobody = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["hrm.attendance_period_lock"] = "a month of a whole company",
        ["hrm.attendance_period_reopen"] = "a month of a whole company",
        ["hrm.parallel_run_signoff"] = "a comparison of a whole run; who imported, compared or accepted is named by the module",
        ["hrm.temporary_site"] = "a place; whoever asked for it is named by the module",
        ["hrm.case_decision"] = "confidential: only the deciders named for the case are asked, and a party or a person with a conflict is judged by the person when they are named (CaseConflicts)",
    };

    private static string Of(string table, string column = "employment_id") => $"select e.person_id from hrm.{table} d join hrm.employments e on e.id = d.{column} where d.id = $1";

    public async Task<IReadOnlyList<Guid>> OfUsersAsync(IReadOnlyCollection<Guid> users, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(users);
        return users.Count == 0 ? [] : await ReadAsync("select m.person_id from hrm.employments m where m.user_ref = any($1)",
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = users.ToArray() }, transaction, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<Guid>> OfDocumentAsync(string documentType, Guid documentId, DbTransaction transaction, CancellationToken cancellationToken) =>
        Documents.TryGetValue(documentType, out var people) ? await ReadAsync(people, new NpgsqlParameter { Value = documentId }, transaction, cancellationToken).ConfigureAwait(false) : [];

    private static async Task<IReadOnlyList<Guid>> ReadAsync(string people, NpgsqlParameter value, DbTransaction transaction, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(transaction);
#pragma warning disable CA2100 // constant SQL text; the only value is a parameter
        await using var command = new NpgsqlCommand($"select distinct e.user_ref from hrm.employments e where e.user_ref is not null and e.person_id in ({people})", (NpgsqlConnection?)transaction.Connection, (NpgsqlTransaction)transaction);
#pragma warning restore CA2100
        command.Parameters.Add(value);
        var found = new List<Guid>();
        await using var r = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            found.Add(r.GetGuid(0));
        }

        return found;
    }
}
