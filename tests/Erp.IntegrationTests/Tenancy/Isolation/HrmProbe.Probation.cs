using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The isolation material of the form of a probation review (G30): a person of A hired for the probe, whose employee type only one policy covers, and that policy names a published form of A.
/// The policy and its assignment are written by SQL, so the shared company's own set of probation policies stays as it is.
/// </summary>
public sealed partial class HrmProbe
{
    private static bool ReviewFormRoute(string pattern) => pattern == "/api/hrm/probations/{id:guid}/review-form";

    private async Task<(string Path, string? Body, List<string> Markers)> ReviewFormSetupAsync(Material a, ApiEndpoint endpoint, string tokenA, CancellationToken ct)
    {
        var employment = (await PostAsync(fx.HostA, tokenA, "/api/hrm/employments", HireBody(a.Org, "ReviewForm"), ct)).GetProperty("employment").GetProperty("id").GetGuid();
        await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
        Task Exec(string sql, params object?[] values) => Recruitment.CareersSupport.ExecAsync(c, sql, ct, values);
        var by = BaselineSeed.SystemUserId;
        var (form, version, policy) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var tag = "RF" + form.ToString("N")[^10..];
        var type = "probe_" + tag;
        await Exec("update hrm.employments set employee_type = $2 where id = $1", employment, type);
        await Exec("""
            insert into hrm.form_definitions (id, company_id, code, name_i18n, purpose, is_active, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, jsonb_build_object('en', $3::text), 'probation_review', true, now(), $4, now(), $4)
            """, form, a.Org.Company, tag, by);
        await Exec("""
            insert into hrm.form_versions (id, form_id, version, schema, status, created_at, created_by, updated_at, updated_by)
            select $1, $2, 1, schema, 'active', now(), $3, now(), $3 from hrm.form_versions where id = $4
            """, version, form, by, a.FormActive);
        await Exec("update hrm.form_definitions set active_version_id = $2 where id = $1", form, version);
        await Exec("""
            insert into hrm.policies (id, company_id, code, name_i18n, policy_type, source, is_active, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, jsonb_build_object('en', $3::text), 'probation', 'tenant', true, now(), $4, now(), $4)
            """, policy, a.Org.Company, tag, by);
        await Exec("""
            insert into hrm.policy_versions (id, policy_id, version, parameters, status, is_overridden, valid_from, created_at, created_by, updated_at, updated_by)
            values (gen_random_uuid(), $1, 1, jsonb_build_object('months', 3, 'reviewForm', $2::text), 'active', false, date '2020-01-01', now(), $3, now(), $3)
            """, policy, tag, by);
        await Exec("""
            insert into hrm.policy_assignments (id, company_id, policy_id, precedence, rule, valid_from, created_at, created_by, updated_at, updated_by)
            values (gen_random_uuid(), $1, $2, 0, jsonb_build_object('conditions', jsonb_build_array(jsonb_build_object('attribute', 'employee_type', 'operator', 'in', 'values', jsonb_build_array($3::text)))), date '2020-01-01', now(), $4, now(), $4)
            """, a.Org.Company, policy, type, by);
        var probation = await Recruitment.CareersSupport.ScalarAsync<Guid>(c, "select id from hrm.probation_records where employment_id = $1 and status = 'in_progress'", ct, employment);
        return (endpoint.Pattern.Replace("{id:guid}", probation.ToString(), StringComparison.Ordinal), endpoint.Method == "POST" ? Json(new { }) : null, [probation.ToString(), employment.ToString(), tag]);
    }
}
