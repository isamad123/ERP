using System.Text.Json;
using Erp.Hrm.Application.Employments;
using Erp.IntegrationTests.Recruitment;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The isolation material of the employee-record and position routes of slice S1.73a instalment 2 (FR-HRM-POS-07, EMP-14, EMP-13, EMP-12, POS-05): A's job, ID card, bulk
/// update and restructure, made through A's API where the route needs one; the other customer's calls name A's ids and must never reach them (404 or refusal, nothing of
/// A's in the answer). Every route of the part is listed here so the suite never meets an unprobed endpoint.
/// </summary>
public sealed partial class HrmProbe
{
    private static bool RecordRoute(string pattern) =>
        pattern == "/api/hrm/jobs" || pattern.StartsWith("/api/hrm/jobs/", StringComparison.Ordinal)
        || pattern.StartsWith("/api/hrm/id-cards", StringComparison.Ordinal) || pattern.EndsWith("/id-cards", StringComparison.Ordinal)
        || pattern == "/api/hrm/employments/{id:guid}/primary"
        || pattern == "/api/hrm/bulk-updates" || pattern.StartsWith("/api/hrm/bulk-updates/", StringComparison.Ordinal)
        || pattern == "/api/hrm/restructures" || pattern.EndsWith("/steps", StringComparison.Ordinal) && pattern.StartsWith("/api/hrm/restructures/", StringComparison.Ordinal)
        || pattern.StartsWith("/api/hrm/restructures/{id:guid}/", StringComparison.Ordinal) && !pattern.EndsWith("/steps", StringComparison.Ordinal);

    /// <summary>
    /// For the public ID card check (S1.73a, probed by <see cref="CareersProbe"/>): in one customer, a hired employee with an ID card in force (written directly with a file id: the
    /// card's PDF is not what is under test), and the check opened (both call limits set). Returns the card's reference, the text its QR code holds.
    /// </summary>
    internal async Task<string> CardReferenceAsync(string code, string host, CancellationToken ct)
    {
        var token = fx.Tenancy.Token(code);
        var org = await OrgAsync(code, ct);
        var hired = (await PostAsync(host, token, "/api/hrm/employments", HireBody(org, "Carded"), ct)).GetProperty("employment");
        var employment = hired.GetProperty("id").GetGuid();
        var reference = IdCardRules.NewReference();
        await using var c = await fx.OpenAdminAsync(code, ct);
        await CareersSupport.ExecAsync(c, """
            insert into hrm.id_cards (id, company_id, employment_id, card_no, verify_code, issued_on, valid_to, language, status, file_id, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, $4, $5, current_date, null, 'en', 'issued', $6, now(), $7, now(), $7, 1)
            """, ct, Guid.CreateVersion7(), org.Company, employment, "IDC-P" + Guid.NewGuid().ToString("N")[..8], reference, Guid.CreateVersion7(), Guid.CreateVersion7());
        await CareersSupport.SetAsync(c, "hrm.idcard.verify_rate_per_minute", "10000", ct);
        await CareersSupport.SetAsync(c, "hrm.idcard.verify_customer_rate_per_minute", "100000", ct);
        return reference;
    }

    /// <summary>The statuses a batch passes after its approval request, in order (the database moves them forward only, review S1.73a L9).</summary>
    private static readonly string[] BatchStatuses = ["approved", "applying", "applied"];

    private async Task<(string Path, string? Body, List<string> Markers)> RecordSetupAsync(Material a, ApiEndpoint endpoint, string tokenA, CancellationToken ct)
    {
        var markers = new List<string>();
        var company = a.Org.Company;

        async Task<JsonElement> CallAsync(HttpMethod method, string path, object body)
        {
            var reply = await SendAsync(fx.HostA, tokenA, method, path, Json(body), hints: false, ct);
            Assert.True((int)reply.Status is >= 200 and < 300, path + ": " + reply.Body);
            return JsonDocument.Parse(reply.Body).RootElement.Clone();
        }

        async Task<Guid> JobAsync()
        {
            var made = await CallAsync(HttpMethod.Post, "/api/hrm/jobs", new
            {
                companyId = company,
                jobCode = "PJ" + Guid.NewGuid().ToString("N")[..10],
                title = "Probe job",
                description = "Probe description",
                competencies = new[] { new { code = "probe", level = "basic" } },
                validFrom = "2020-01-01",
            });
            var id = made.GetProperty("id").GetGuid();
            markers.Add(id.ToString());
            return id;
        }

        // An employment of A without a card in force: the probe's own (the card of an earlier call is ended by SQL, a move the card rules allow).
        async Task<Guid> FreeEmploymentAsync()
        {
            await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
            await CareersSupport.SetAsync(c, "hrm.idcard.verify_base_url", "\"https://probe.example.test\"", ct); // a card is printed only with an https verify address (review S1.73a L10)
            var employment = await CareersSupport.ScalarAsync<Guid>(c, "select id from hrm.employments where company_id = $1 and status in ('active', 'on_notice') order by employee_no limit 1", ct, company);
            await CareersSupport.ExecAsync(c, "update hrm.id_cards set status = 'revoked', ended_at = now(), ended_by = $2, end_reason = 'probe', row_version = row_version + 1 where employment_id = $1 and status = 'issued'", ct, employment, Guid.CreateVersion7());
            markers.Add(employment.ToString());
            return employment;
        }

        // A card of A in force (made through A's API; the token user holds the permission and the scope in the isolation host).
        async Task<Guid> CardAsync()
        {
            var made = await CallAsync(HttpMethod.Post, $"/api/hrm/employments/{await FreeEmploymentAsync()}/id-cards", new { language = "en" });
            var id = made.GetProperty("id").GetGuid();
            markers.Add(id.ToString());
            return id;
        }

        // A's batch of one new employee (the kinds of change that wait for approval per person are emptied for the customer, as an administrator would set it), in the status the
        // route needs (the statuses after draft are set directly: approving and applying are tested elsewhere).
        async Task<Guid> BatchAsync(string status)
        {
            await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
            await CareersSupport.SetAsync(c, "hrm.employment_events.approval_kinds", "[]", ct);
            var org = a.Org;
            var hired = await CallAsync(HttpMethod.Post, "/api/hrm/employments", new
            {
                person = new { firstName = "Blk" + Guid.NewGuid().ToString("N")[..8], lastName = "Probe", gender = "female", dateOfBirth = "1992-04-05" },
                companyId = org.Company, employeeType = "permanent", joiningDate = "2024-01-01", assignment = new { orgUnitId = org.OrgUnit, branchId = org.Branch, title = "Probe officer" },
            });
            var employment = hired.GetProperty("employment").GetProperty("id").GetGuid();
            var made = await CallAsync(HttpMethod.Post, "/api/hrm/bulk-updates", new
            {
                companyId = org.Company, field = "title", value = "Probe senior", kind = "promotion", reasonCode = "merit", effectiveDate = "2025-01-01",
                selection = new { mode = "list", ids = new[] { employment } },
            });
            var id = made.GetProperty("id").GetGuid();
            markers.Add(id.ToString());
            markers.Add(employment.ToString());
            // A real approval request (review S1.73a M1: applying needs the batch's own approval), then the statuses after it set directly, forward one at a time (L9).
            if (status != "draft")
            {
                await CallAsync(HttpMethod.Post, $"/api/hrm/bulk-updates/{id}/submit", new { });
                foreach (var next in BatchStatuses.Take(Array.IndexOf(BatchStatuses, status) + 1))
                {
                    await CareersSupport.ExecAsync(c, "update hrm.bulk_updates set status = $2, row_version = row_version + 1 where id = $1", ct, id, next);
                }
            }

            return id;
        }

        // A's restructure draft with one step (a merge of two new positions of A's company, which the position model needs: set as the customer's administrator would), in the status
        // the route needs (the statuses after draft are set directly: approving is tested elsewhere).
        async Task<Guid> RestructureAsync(string status, bool withSteps = true)
        {
            await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
            await CareersSupport.SetAsync(c, "hrm.org.model", "\"position\"", ct);
            var made = await CallAsync(HttpMethod.Post, "/api/hrm/restructures", new { companyId = company, name = "Probe " + Guid.NewGuid().ToString("N")[..6], effectiveDate = "2099-01-01", reasonCode = "business_need", reason = "Probe" });
            var id = made.GetProperty("id").GetGuid();
            markers.Add(id.ToString());
            if (withSteps)
            {
                var from = "RP" + Guid.NewGuid().ToString("N")[..10];
                var into = "RP" + Guid.NewGuid().ToString("N")[..10];
                foreach (var code in new[] { from, into })
                {
                    await CallAsync(HttpMethod.Post, "/api/hrm/positions", new { companyId = company, positionCode = code, title = "Probe " + code, orgUnitId = a.Org.OrgUnit, budgetedFte = 1, validFrom = "2024-01-01" });
                    markers.Add(code);
                }

                await CallAsync(HttpMethod.Put, $"/api/hrm/restructures/{id}/steps", new { steps = new[] { new { kind = "merge", plan = new { from, into, addBudget = true } } } });
            }

            // A real approval request, which fixes the people moved (review S1.73a M4), then the approval set directly.
            if (status != "draft")
            {
                await CallAsync(HttpMethod.Post, $"/api/hrm/restructures/{id}/submit", new { });
                await CareersSupport.ExecAsync(c, "update hrm.restructures set status = $2, row_version = row_version + 1 where id = $1", ct, id, status);
            }

            return id;
        }

        var key = endpoint.Method + " " + endpoint.Pattern;
        switch (key)
        {
            case "POST /api/hrm/jobs":
                return ("/api/hrm/jobs", Json(new { companyId = company, jobCode = "PN" + Guid.NewGuid().ToString("N")[..10], title = "Probe job" }), markers);
            case "POST /api/hrm/jobs/{id:guid}/versions":
                return ($"/api/hrm/jobs/{await JobAsync()}/versions", Json(new { effectiveDate = "2099-01-01", expectedVersionNo = 1, title = "Probe job v2" }), markers);
            case "POST /api/hrm/jobs/{id:guid}/status":
                return ($"/api/hrm/jobs/{await JobAsync()}/status", Json(new { status = "retired", rowVersion = 1 }), markers);
            case "GET /api/hrm/jobs/{id:guid}/description":
            case "GET /api/hrm/jobs/{id:guid}/positions":
                return (endpoint.Pattern.Replace("{id:guid}", (await JobAsync()).ToString(), StringComparison.Ordinal), null, markers);
            case "POST /api/hrm/employments/{id:guid}/id-cards":
                return ($"/api/hrm/employments/{await FreeEmploymentAsync()}/id-cards", Json(new { language = "en" }), markers);
            case "POST /api/hrm/id-cards/{id:guid}/replace":
                return ($"/api/hrm/id-cards/{await CardAsync()}/replace", Json(new { language = "en", reason = "Probe" }), markers);
            case "POST /api/hrm/id-cards/{id:guid}/end":
                return ($"/api/hrm/id-cards/{await CardAsync()}/end", Json(new { status = "lost", reason = "Probe" }), markers);
            case "GET /api/hrm/id-cards/{id:guid}/file":
                return ($"/api/hrm/id-cards/{await CardAsync()}/file", null, markers);
            case "POST /api/hrm/employments/{id:guid}/primary":
            {
                // A's person with two current employments (the customer allows concurrent ones: written as the customer's administrator would set it): the second, not main,
                // is the one the route makes main; the change waits for a second person, so the answer is "held".
                await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
                await CareersSupport.SetAsync(c, "hrm.employments.concurrent_allowed", "true", ct);
                var org = a.Org;
                var first = await CallAsync(HttpMethod.Post, "/api/hrm/employments", new
                {
                    person = new { firstName = "Pri" + Guid.NewGuid().ToString("N")[..8], lastName = "Probe", gender = "female", dateOfBirth = "1991-02-03" },
                    companyId = org.Company, employeeType = "permanent", joiningDate = "2024-01-01", assignment = new { orgUnitId = org.OrgUnit, branchId = org.Branch, title = "Probe officer" },
                });
                var firstId = first.GetProperty("employment").GetProperty("id").GetGuid();
                var person = await CareersSupport.ScalarAsync<Guid>(c, "select person_id from hrm.employments where id = $1", ct, firstId);
                var second = await CallAsync(HttpMethod.Post, "/api/hrm/employments", new
                {
                    personId = person, companyId = org.Company, employeeType = "consultant", joiningDate = "2024-02-01", concurrent = true,
                    assignment = new { orgUnitId = org.OrgUnit, branchId = org.Branch, title = "Probe consultant" },
                });
                var secondId = second.GetProperty("id").GetGuid();
                markers.Add(secondId.ToString());
                return ($"/api/hrm/employments/{secondId}/primary", Json(new { reason = "Probe" }), markers);
            }

            case "POST /api/hrm/bulk-updates":
            {
                await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
                await CareersSupport.SetAsync(c, "hrm.employment_events.approval_kinds", "[]", ct);
                var employment = await CareersSupport.ScalarAsync<Guid>(c, "select id from hrm.employments where company_id = $1 and status in ('active', 'on_notice') order by employee_no limit 1", ct, company);
                markers.Add(employment.ToString());
                return ("/api/hrm/bulk-updates", Json(new
                {
                    companyId = company, field = "title", value = "Probe senior", kind = "promotion", reasonCode = "merit", effectiveDate = "2025-01-01",
                    selection = new { mode = "list", ids = new[] { employment } },
                }), markers);
            }

            case "POST /api/hrm/bulk-updates/{id:guid}/submit":
                return ($"/api/hrm/bulk-updates/{await BatchAsync("draft")}/submit", Json(new { }), markers);
            case "POST /api/hrm/bulk-updates/{id:guid}/cancel":
                return ($"/api/hrm/bulk-updates/{await BatchAsync("draft")}/cancel", Json(new { }), markers);
            case "POST /api/hrm/bulk-updates/{id:guid}/apply":
                return ($"/api/hrm/bulk-updates/{await BatchAsync("approved")}/apply", Json(new { limit = 10 }), markers);
            case "POST /api/hrm/bulk-updates/{id:guid}/rollback":
                return ($"/api/hrm/bulk-updates/{await BatchAsync("applied")}/rollback", Json(new { reasonCode = "vacancy" }), markers);
            case "POST /api/hrm/restructures":
                return ("/api/hrm/restructures", Json(new { companyId = company, name = "Probe " + Guid.NewGuid().ToString("N")[..6], effectiveDate = "2099-01-01", reasonCode = "business_need", reason = "Probe" }), markers);
            case "PUT /api/hrm/restructures/{id:guid}/steps":
                return ($"/api/hrm/restructures/{await RestructureAsync("draft")}/steps", Json(new { steps = Array.Empty<object>() }), markers);
            case "GET /api/hrm/restructures/{id:guid}/impact":
                return ($"/api/hrm/restructures/{await RestructureAsync("draft")}/impact", null, markers);
            case "POST /api/hrm/restructures/{id:guid}/submit":
                return ($"/api/hrm/restructures/{await RestructureAsync("draft")}/submit", Json(new { }), markers);
            case "POST /api/hrm/restructures/{id:guid}/cancel":
                return ($"/api/hrm/restructures/{await RestructureAsync("draft", withSteps: false)}/cancel", Json(new { }), markers);
            case "POST /api/hrm/restructures/{id:guid}/publish":
                return ($"/api/hrm/restructures/{await RestructureAsync("approved")}/publish", Json(new { }), markers);
            default:
                throw new InvalidOperationException($"No probe material for record endpoint {key}; extend HrmProbe.Records.");
        }
    }
}
