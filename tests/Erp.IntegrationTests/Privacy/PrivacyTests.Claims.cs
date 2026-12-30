using System.Net;
using Erp.IntegrationTests.Settlements;
using Erp.Kernel.Contracts.Privacy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Privacy;

/// <summary>Claims under benefit plans in the privacy tools (GHR-05, FR-HRM-PRV-04, FR-HRM-CMP-05): the person's copy lists them; once the period of the payroll records is over the receipts and the texts go and the amounts stay.</summary>
public sealed partial class PrivacyTests
{
    private async Task<Guid> ReceiptAsync(SettlementRig r, Guid claim, bool hold = false)
    {
        var id = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into doc.files (id, company_id, owner_type, owner_id, file_name, content_type, size_bytes, checksum, storage_key, version_no, is_sensitive, status, legal_hold, legal_hold_reason,
                                   key_version, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, 'hrm.benefit_claims', $3, 'TEST receipt.pdf', 'application/pdf', 10, 'x', 'tenants/x/files/' || $1::text, 1, true, 'clean', $5, case when $5 then 'TEST dispute' end, 1, now(), $4, now(), $4, 1)
            """, Ct, id, r.Company, claim, BaselineSeed.SystemUserId, hold);
        return id;
    }

    [Fact]
    public async Task GHR_05_FR_HRM_PRV_04_FR_HRM_CMP_05_a_persons_claims_are_in_their_copy_and_their_receipts_and_reasons_go_with_the_payroll_period_never_past_a_legal_hold()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var sender = await _h.UserAsync(Ct, null, "hr_admin");
        var plan = await _h.PostAsync(hr, "/api/hrm/comp/benefit-plans", new { companyId = r.Company, code = SettlementRig.Code("MED"), name = new { en = "TEST medical", ur = "ٹیسٹ طبی" }, kind = "medical", eligibilityRule = new { conditions = Array.Empty<object>() }, coverage = new { } }, Ct);
        Assert.True(plan.Status == HttpStatusCode.Created, plan.Body);
        async Task<(Guid Person, Guid Employment, Guid Claim, Guid Receipt)> LeaverAsync(bool hold)
        {
            var (employment, _) = await r.HireAsync(r.LastMonth.AddYears(-3), 30_000m);
            var enrolled = await _h.PostAsync(hr, "/api/hrm/comp/benefit-enrollments", new { planId = plan.Json.GetProperty("id").GetGuid(), employmentId = employment, validFrom = r.LastMonth.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) }, Ct);
            Assert.True(enrolled.Status == HttpStatusCode.Created, enrolled.Body);
            var claim = (await _h.PostAsync(sender, "/api/hrm/comp/benefit-claims", new { enrollmentId = enrolled.Json.GetProperty("id").GetGuid(), claimDate = r.LastMonth.AddDays(2).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), amountClaimed = 900m }, Ct)).Json.GetProperty("id").GetGuid();
            var receipt = await ReceiptAsync(r, claim, hold);
            var decided = await _h.PostAsync(hr, $"/api/hrm/comp/benefit-claims/{claim}/decide", new { decision = "approve", amountApproved = 450m, reason = "TEST half of the dental bill" }, Ct);
            Assert.True(decided.Status == HttpStatusCode.OK, decided.Body);
            Assert.Equal(receipt, await _h.ScalarAsync<Guid>("select file_ids[1] from hrm.benefit_claims where id = $1", Ct, claim));
            return (await PersonOfAsync(employment), employment, claim, receipt);
        }

        var gone = await LeaverAsync(hold: false);
        var held = await LeaverAsync(hold: true);

        // The person's copy: their claim as their own page shows it.
        var copy = await r.InCustomerScopeAsync(async services =>
        {
            var source = services.GetServices<IPersonalDataSource>().Single(s => s.ModuleCode == "hrm");
            return await source.ExportAsync(new PersonalDataSubject(gone.Person, [gone.Employment], [], hr), Ct);
        });
        var table = copy.Tables.Single(t => t.Table == "hrm.benefit_claims");
        var row = Assert.Single(table.Rows);
        Assert.Equal(("TEST half of the dental bill", "900", "450", 1), (row["decision_reason"]!.GetValue<string>(), decimal.Truncate(row["amount_claimed"]!.GetValue<decimal>()).ToString(System.Globalization.CultureInfo.InvariantCulture), decimal.Truncate(row["amount_approved"]!.GetValue<decimal>()).ToString(System.Globalization.CultureInfo.InvariantCulture), row["receipts"]!.GetValue<int>()));

        await LeftAsync(gone.Employment, 400, r);
        await LeftAsync(held.Employment, 400, r);
        await r.SettingAsync("hrm.privacy.retention.mode", "automatic");
        const string Left = "select (decision_reason is not null) || '|' || cardinality(file_ids) || '|' || amount_approved::numeric(19,2) || '|' || status from hrm.benefit_claims where id = $1";
        const string Receipt = "select status from doc.files where id = $1";

        // The period of the payroll records still runs: nothing goes.
        await PeriodsAsync(r, ("payroll", 120));
        await RunJobAsync();
        Assert.Equal("true|1|450.00|approved", await _h.ScalarAsync<string>(Left, Ct, gone.Claim));

        // It is over: the receipt is destroyed and the reason is cleared, the amount stays. A receipt under a legal hold keeps everything of its person.
        await PeriodsAsync(r, ("payroll", 6));
        await RunJobAsync();
        Assert.Equal("false|0|450.00|approved", await _h.ScalarAsync<string>(Left, Ct, gone.Claim));
        Assert.Equal("deleted", await _h.ScalarAsync<string>(Receipt, Ct, gone.Receipt));
        Assert.Equal("true|1|450.00|approved", await _h.ScalarAsync<string>(Left, Ct, held.Claim));
        Assert.Equal("clean", await _h.ScalarAsync<string>(Receipt, Ct, held.Receipt));
    }
}
