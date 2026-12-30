#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text;
using Erp.IntegrationTests.Documents;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using static Erp.IntegrationTests.Recruitment.OfferSupport;

namespace Erp.IntegrationTests.Recruitment;

/// <summary>
/// The recruitment analytics and the typed costs of hiring through the real API, views, data scope and export engine (slice S1.66d item 21; FR-HRM-REC-14, FR-HRM-RPT): time to fill, time in
/// stage, source effectiveness, offer acceptance, pipeline conversion and cost per hire, no column naming a person, rates and costs as exact text, cost per hire only from what a person typed,
/// scoped by the requisition's data scope, and exportable as the person who asked.
/// </summary>
public sealed partial class OfferTests
{
    private const string Reports = Staff + "/reports";

    private async Task<(OfferCase Case, Guid Requisition)> HiredAsync()
    {
        var (c, offer) = await CountersignedAsync();
        var requisition = c.Rig.Posting.Requisition;
        await using (var o = await OwnerAsync(_h))
        {
            await CareersSupport.ExecAsync(o, "update hrm.requisitions set decided_at = $2 where id = $1", Ct, requisition, _h.Clock.UtcNow.AddDays(-30));
        }

        var hired = await _h.PostAsync(c.Rig.Hr, $"{Staff}/offers/{offer}/hire", HireBody(c, await VersionAsync(_h, offer), await StructureAsync(_h, c)), Ct);
        Assert.True(hired.Status == HttpStatusCode.Created, hired.Body);
        return (c, requisition);
    }

    private async Task<System.Text.Json.JsonElement> ReportAsync(Guid user, string code, Guid requisition, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var reply = await _h.GetAsync(user, $"{Reports}/{code}?requisitionId={requisition}", Ct);
        Assert.True(reply.Status == expected, reply.Body);
        return reply.Json;
    }

    [Fact]
    public async Task FR_HRM_REC_14_the_reports_are_made_from_the_hire_the_offer_the_applications_and_the_typed_costs()
    {
        var (c, requisition) = await HiredAsync();
        var reader = c.Rig.Recruiter;

        var fill = (await ReportAsync(reader, "time_to_fill", requisition)).GetProperty("items")[0];
        Assert.Equal(1, fill.GetProperty("hires").GetInt32());
        var days = decimal.Parse(fill.GetProperty("daysToFill").GetString()!, CultureInfo.InvariantCulture);
        Assert.InRange(days, 29.9m, 30.1m); // approval to the hire, in days, exact text
        Assert.Equal(1, fill.GetProperty("headcount").GetInt32());

        var sources = (await ReportAsync(reader, "sources", requisition)).GetProperty("items")[0];
        Assert.Equal("careers_page", sources.GetProperty("source").GetString());
        Assert.Equal(1, sources.GetProperty("hired").GetInt32());
        Assert.Equal(1, sources.GetProperty("offered").GetInt32());
        Assert.Equal("100.00", sources.GetProperty("hireRate").GetString());

        var offers = (await ReportAsync(reader, "offer_acceptance", requisition)).GetProperty("items")[0];
        Assert.Equal(1, offers.GetProperty("sent").GetInt32());
        Assert.Equal(1, offers.GetProperty("accepted").GetInt32());
        Assert.Equal("100.00", offers.GetProperty("acceptanceRate").GetString());

        // No cost has been typed: cost per hire has no row, because nothing is read from anywhere else.
        Assert.Equal(0, (await ReportAsync(reader, "cost_per_hire", requisition)).GetProperty("items").GetArrayLength());
        foreach (var (kind, amount) in new[] { ("agency", "1000.50"), ("advertising", "500") })
        {
            var added = await _h.PostAsync(reader, $"{Staff}/requisitions/{requisition}/costs", new { kind, amount, incurredOn = _h.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) }, Ct);
            Assert.True(added.Status == HttpStatusCode.Created, added.Body);
            Assert.Equal(Currency, added.Json.GetProperty("currencyCode").GetString()); // none given: the company's own currency
        }

        var cost = (await ReportAsync(reader, "cost_per_hire", requisition)).GetProperty("items")[0];
        Assert.Equal("1500.5", cost.GetProperty("totalCost").GetString());
        Assert.Equal(1, cost.GetProperty("hires").GetInt32());
        Assert.Equal("1500.5", cost.GetProperty("costPerHire").GetString());
        var summary = (await ReportAsync(reader, "cost_per_hire", requisition)).GetProperty("summary").GetProperty("byCurrency")[0];
        Assert.Equal("1500.5", summary.GetProperty("costPerHire").GetString());

        // The pipeline and stage reports answer (a hire through the API writes no stage moves), and no report names a person.
        foreach (var code in new[] { "time_in_stage", "pipeline_conversion" })
        {
            var json = await ReportAsync(reader, code, requisition);
            Assert.Contains("columns", json.GetRawText(), StringComparison.Ordinal);
        }

        foreach (var code in new[] { "time_to_fill", "time_in_stage", "sources", "offer_acceptance", "pipeline_conversion", "cost_per_hire" })
        {
            var columns = (await ReportAsync(reader, code, requisition)).GetProperty("columns").EnumerateArray().Select(x => x.GetString()!).ToList();
            Assert.DoesNotContain(columns, x => x.Contains("name", StringComparison.OrdinalIgnoreCase) && x != "requisitionNo" || x.Contains("email", StringComparison.OrdinalIgnoreCase) || x.Contains("candidate", StringComparison.OrdinalIgnoreCase) || x.Contains("employee", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void FR_HRM_GHR_06_FR_HRM_REC_14_no_recruitment_view_row_has_a_member_that_names_or_locates_a_person_or_holds_a_salary_amount()
    {
        var rows = typeof(Erp.Hrm.Infrastructure.Recruitment.RecruitmentServices).Assembly.GetTypes()
            .Where(t => t.Namespace == "Erp.Hrm.Infrastructure.Recruitment" && typeof(Erp.Hrm.Infrastructure.Recruitment.IScopedRow).IsAssignableFrom(t) && t.IsClass).ToList();
        Assert.Equal(6, rows.Count);
        var banned = new[] { "firstname", "lastname", "email", "phone", "candidate", "person", "employeeno", "birth", "address", "salary", "wage", "national", "interviewer" };
        foreach (var row in rows)
        {
            foreach (var member in row.GetProperties().Select(p => p.Name.ToLowerInvariant()))
            {
                Assert.DoesNotContain(banned, b => member.Contains(b, StringComparison.Ordinal));
            }
        }
    }

    [Fact]
    public async Task FR_HRM_REC_14_the_reports_and_the_costs_need_their_permissions_and_the_requisitions_data_scope()
    {
        var (c, requisition) = await HiredAsync();
        var nobody = await _h.UserAsync(Ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(nobody, $"{Reports}/time_to_fill", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(nobody, $"{Staff}/requisitions/{requisition}/costs", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(c.Rig.Recruiter, $"{Reports}/no_such_report", Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(c.Rig.Recruiter, $"{Reports}/offer_acceptance?from=2027-02-01&to=2027-01-01", Ct)).Status);

        // A reader of reports who may not type costs reads them and cannot add or remove one.
        var reads = await _h.UserAsync(Ct);
        await _h.AssignAsync(reads, await _h.RoleAsync(Ct, ["hrm.recruitment_reports.read", "hrm.requisitions.read"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(reads, $"{Staff}/requisitions/{requisition}/costs", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(reads, $"{Staff}/requisitions/{requisition}/costs", new { kind = "agency", amount = "1", incurredOn = "2027-01-01" }, Ct)).Status);

        // A role whose scope is another unit sees no row of this requisition, in a report or among the costs.
        var scoped = await _h.UserAsync(Ct);
        var elsewhere = await _h.ScopeAsync("org_units", new { org_unit_ids = new[] { Guid.NewGuid() } }, Ct);
        await _h.AssignAsync(scoped, await _h.RoleAsync(Ct, ["hrm.recruitment_reports.read", "hrm.requisition_costs.manage", "hrm.requisitions.read"], [("hrm.requisitions", elsewhere)]), null, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(0, (await ReportAsync(scoped, "time_to_fill", requisition)).GetProperty("items").GetArrayLength());
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(scoped, $"{Staff}/requisitions/{requisition}/costs", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(scoped, $"{Staff}/requisitions/{requisition}/costs", new { kind = "agency", amount = "1", incurredOn = "2027-01-01" }, Ct)).Status);
    }

    [Fact]
    public async Task FR_HRM_REC_14_a_cost_is_in_the_companys_currency_never_negative_and_not_typed_for_a_draft()
    {
        var c = await DraftedAsync(_h, fx);
        var requisition = c.Rig.Posting.Requisition;
        var day = _h.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var url = $"{Staff}/requisitions/{requisition}/costs";
        var other = Currency == "XXX" ? "ZZZ" : "XXX";
        var wrongCurrency = await _h.PostAsync(c.Rig.Recruiter, url, new { kind = "agency", amount = "10", currencyCode = other, incurredOn = day }, Ct);
        Assert.Equal("errors.hrm.requisition.cost_currency_not_company", wrongCurrency.Json.GetProperty("errors").GetProperty("currencyCode")[0].GetString());
        foreach (var amount in new[] { "-1", "abc", "1.23456", "1e3" })
        {
            var bad = await _h.PostAsync(c.Rig.Recruiter, url, new { kind = "agency", amount, incurredOn = day }, Ct);
            Assert.Equal("errors.hrm.requisition.cost_amount_invalid", bad.Json.GetProperty("errors").GetProperty("amount")[0].GetString());
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(c.Rig.Recruiter, url, new { kind = " ", amount = "1", incurredOn = day }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(c.Rig.Recruiter, url, new { kind = "agency", amount = "1" }, Ct)).Status);
        var good = await _h.PostAsync(c.Rig.Recruiter, url, new { kind = "test fee", amount = "0", incurredOn = day, note = "TEST" }, Ct);
        Assert.True(good.Status == HttpStatusCode.Created, good.Body);

        var costId = good.Json.GetProperty("id").GetGuid();
        var listed = await _h.GetAsync(c.Rig.Recruiter, url, Ct);
        Assert.Equal("0", listed.Json.GetProperty("items")[0].GetProperty("amount").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await _h.PostAsync(c.Rig.Recruiter, $"{url}/{costId}/remove", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(c.Rig.Recruiter, $"{url}/{costId}/remove", new { }, Ct)).Status);

        // A request that was cancelled never had its approval: no cost is typed for it.
        var draft = Guid.CreateVersion7();
        await using (var o = await OwnerAsync(_h))
        {
            await CareersSupport.ExecAsync(o, """
                insert into hrm.requisitions (id, company_id, requisition_no, org_unit_id, job_title, headcount, status, created_at, created_by, updated_at, updated_by, row_version)
                select $1, company_id, '', org_unit_id, 'Draft request', 1, 'draft', now(), created_by, now(), created_by, 1 from hrm.requisitions where id = $2
                """, Ct, draft, requisition);
        }

        var notYet = await _h.PostAsync(c.Rig.Recruiter, $"{Staff}/requisitions/{draft}/costs", new { kind = "agency", amount = "1", incurredOn = day }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, notYet.Status);
        Assert.Equal("errors.hrm.requisition.cost_not_approved", notYet.Json.GetProperty("title").GetString());
    }

    private async Task<string> ExportAsync(Guid user, Guid company, string source, object query, IReadOnlyList<string> columns)
    {
        var asked = await _h.PostAsync(user, "/api/itg/exports", new { source, query, format = "csv", companyId = company, language = "en", reason = "TEST export for the recruitment tests", columns = columns.Select(x => new { field = x, label = x }).ToArray() }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var id = asked.Json.GetProperty("id").GetGuid();
        await using (var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            await rig.RunUntilIdleAsync(rig.Worker(extra: s => DocumentTestServices.Register(s, _h.FilesRoot)), Ct);
        }

        var view = await _h.GetAsync(user, $"/api/itg/exports/{id}", Ct);
        Assert.Equal("done", view.Json.GetProperty("status").GetString());
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var file = await client.GetAsync(new Uri($"/api/itg/exports/{id}/download", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        return Encoding.UTF8.GetString(await file.Content.ReadAsByteArrayAsync(Ct));
    }

    [Fact]
    public async Task FR_HRM_REC_14_a_recruitment_report_and_the_candidates_list_are_exported_as_the_person_who_asked()
    {
        var (c, requisition) = await HiredAsync();
        await _h.PostAsync(c.Rig.Recruiter, $"{Staff}/requisitions/{requisition}/costs", new { kind = "agency", amount = "42", incurredOn = _h.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) }, Ct);
        var user = c.Rig.Admin;
        await _h.AssignAsync(user, await _h.RoleAsync(Ct, ["itg.exports.run"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        var columns = (await ReportAsync(c.Rig.Recruiter, "cost_per_hire", requisition)).GetProperty("columns").EnumerateArray().Select(x => x.GetString()!).ToList();
        var file = await ExportAsync(user, c.Rig.Company, "hrm.rpt_rec_cost_per_hire", new { companyId = c.Rig.Company, requisitionId = requisition }, columns);
        Assert.Contains("42", file, StringComparison.Ordinal);
        Assert.Contains("REQ-T-", file, StringComparison.Ordinal);

        // The candidates' list: one row per application in the caller's view, with the name the candidate field plan allows.
        var list = await ExportAsync(user, c.Rig.Company, "hrm.recruitment_candidates", new { companyId = c.Rig.Company }, ["applicationId", "postingTitle", "status", "firstName", "lastName", "email"]);
        Assert.Contains("Ayesha", list, StringComparison.Ordinal);
        Assert.DoesNotContain("nationalId", list, StringComparison.Ordinal);

        // A person without the report permission cannot ask for the report's export.
        var nobody = await _h.UserAsync(Ct);
        await _h.AssignAsync(nobody, await _h.RoleAsync(Ct, ["itg.exports.run"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        var refused = await _h.PostAsync(nobody, "/api/itg/exports", new { source = "hrm.rpt_rec_cost_per_hire", query = new { }, format = "csv", companyId = c.Rig.Company, language = "en", columns = new[] { new { field = "requisitionNo", label = "x" } } }, Ct);
        Assert.NotEqual(HttpStatusCode.Accepted, refused.Status);
    }
}
