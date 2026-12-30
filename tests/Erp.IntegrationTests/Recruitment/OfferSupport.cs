#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.IntegrationTests.Recruitment;

/// <summary>An offer a test is working on: the rig, the application and candidate, the pay component code and the offer's id.</summary>
internal sealed record OfferCase(PartBRig Rig, Guid Application, Guid Candidate, string Email, string Component, Guid Offer);

/// <summary>
/// Helpers of the offer tests (slice S1.66c): make an application with a pay component, draft, send for approval, approve every step and send an offer, read the secure link and the
/// code the candidate was e-mailed (decrypted with the customer's key exactly as the sender does), and answer the public offer page.
/// </summary>
internal static class OfferSupport
{
    public const string Staff = PartBRig.Root;
    public const string Pub = CareersSupport.Base;

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static string Iso(DateTimeOffset d) => d.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    /// <summary>A rig, an application (recruiter set on it) and a pay component of the company; the careers page is switched on.</summary>
    /// <summary>The currency of the test customer's companies (an offer line is in the company's own currency, review S1.66c M3); read once the rig exists.</summary>
    public static string Currency { get; private set; } = "USD";

    public static async Task<(PartBRig Rig, Guid Application, Guid Candidate, string Email, string Component)> SetUpAsync(AccessHarness h, TenancyFixture fx)
    {
        ArgumentNullException.ThrowIfNull(fx);
        var rig = await PartBRig.CreateAsync(h);
        await using (var c = await h.OwnerAsync(ct: Ct))
        {
            await CareersSupport.EnableAsync(c, Ct);
        }

        // The offer's budget step goes to the finance approvers when the customer has any (other tests in the namespace make them), so the approver holds both roles.
        Currency = await h.ScalarAsync<string>("select base_currency_code::text from org.companies where id = $1", Ct, rig.Company);
        rig.Admin = await h.UserAsync(Ct, null, "hr_admin", "finance_approver");
        var (application, candidate, email) = await rig.ApplyAsync();
        await h.ExecAsync("update hrm.applications set recruiter_user_id = $1 where id = $2", Ct, rig.Recruiter, application);
        var code = "BASIC" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var payroll = await h.UserAsync(Ct, null, "payroll_manager");
        var component = await h.PostAsync(payroll, "/api/hrm/pay-components", new
        {
            companyId = rig.Company, code, nameI18n = new { en = "Basic", ur = "بنیادی" }, kind = "earning", payslipOrder = 1, isRecurring = true,
            version = new { validFrom = h.Today.AddYears(-2).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), method = "fixed", proRataRule = "calendar_days", statutoryFlags = new Dictionary<string, bool> { ["taxable"] = true } },
        }, Ct);
        Assert.True(component.Status == HttpStatusCode.Created, component.Body);
        return (rig, application, candidate, email, code);
    }

    public static object Draft(Guid? application, string component, DateTimeOffset expires, decimal amount = 150000m, string title = "Accounts officer", string language = "en") => new
    {
        applicationId = application, jobTitle = title, startDate = DateOnly.FromDateTime(expires.UtcDateTime).AddDays(30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        expiresAt = Iso(expires), language, termsTemplateCode = "standard",
        lines = new[] { new { componentCode = component, amount, currencyCode = Currency, note = (string?)null } },
    };

    public static async Task<Guid> CreateAsync(AccessHarness h, Guid user, object body)
    {
        var made = await h.PostAsync(user, Staff + "/offers", body, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    /// <summary>The body of a change of a draft: the same terms as <see cref="Draft"/> with the row version the caller read.</summary>
    public static async Task<object> ChangeAsync(AccessHarness h, Guid offer, string component, DateTimeOffset expires) => new
    {
        rowVersion = await VersionAsync(h, offer), jobTitle = "Changed title", startDate = DateOnly.FromDateTime(expires.UtcDateTime).AddDays(30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        expiresAt = Iso(expires), language = "en", lines = new[] { new { componentCode = component, amount = 1m, currencyCode = Currency, note = (string?)null } },
    };

    public static async Task<long> VersionAsync(AccessHarness h, Guid offer) => await h.ScalarAsync<long>("select row_version from hrm.offers where id = $1", Ct, offer);

    /// <summary>Sends the draft for approval and approves every step as <paramref name="approver"/>; returns the step keys decided.</summary>
    public static async Task<List<string>> ApproveAsync(AccessHarness h, Guid sender, Guid approver, Guid offer)
    {
        var submitted = await h.PostAsync(sender, $"{Staff}/offers/{offer}/submit", new { rowVersion = await VersionAsync(h, offer) }, Ct);
        Assert.True(submitted.Status == HttpStatusCode.Accepted, submitted.Body);
        var instance = submitted.Json.GetProperty("workflowInstanceId").GetGuid();
        var steps = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            if (await h.ScalarAsync<long>("select count(*) from wf.workflow_tasks where instance_id = $1 and status = 'pending'", Ct, instance) == 0)
            {
                break;
            }

            var task = await h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", Ct, instance);
            steps.Add(await h.ScalarAsync<string>("select step_key from wf.workflow_tasks where id = $1", Ct, task));
            var approved = await h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "ok" }, Ct);
            Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        }

        return steps;
    }

    /// <summary>The offer drafted, approved and sent; returns the offer's id and the token of its link.</summary>
    public static async Task<(Guid Offer, string Token)> SentAsync(AccessHarness h, TenancyFixture fx, OfferCase c)
    {
        var offer = c.Offer;
        await ApproveAsync(h, c.Rig.Recruiter, c.Rig.Admin, offer);
        var sent = await h.PostAsync(c.Rig.Recruiter, $"{Staff}/offers/{offer}/send", new { rowVersion = await VersionAsync(h, offer) }, Ct);
        Assert.True(sent.Status == HttpStatusCode.OK, sent.Body);
        return (offer, await TokenAsync(h, fx, c.Email));
    }

    public static async Task<OfferCase> DraftedAsync(AccessHarness h, TenancyFixture fx, decimal amount = 150000m, int days = 7)
    {
        var (rig, application, candidate, email, component) = await SetUpAsync(h, fx);
        var offer = await CreateAsync(h, rig.Recruiter, Draft(application, component, h.Clock.UtcNow.AddDays(days), amount));
        return new OfferCase(rig, application, candidate, email, component, offer);
    }

    /// <summary>The secret of the newest e-mail of an event to an address, decrypted as the sender job decrypts it.</summary>
    public static async Task<string> SecretAsync(AccessHarness h, TenancyFixture fx, string email, string eventCode, string key)
    {
        await using var c = await h.OwnerAsync(ct: Ct);
        var secret = await CareersSupport.ScalarAsync<byte[]>(c, "select secret from ntf.outbound_messages where recipient = $1 and event_code = $2 order by created_at desc, xmin::text::bigint desc limit 1", Ct, email, eventCode);
        var field = await fx.Secrets.GetAsync(TenantFieldKeys.Reference(h.Code), Ct) ?? throw new InvalidOperationException("no field key");
        var plain = new AesGcmFieldEncryptor(Convert.FromBase64String(field), TenantFieldKeys.KeyVersion).Decrypt(secret, Kernel.Infrastructure.Notifications.Email.EmailOutbox.SecretPurpose);
        return JsonSerializer.Deserialize<Dictionary<string, string>>(plain)![key];
    }

    public static async Task<string> TokenAsync(AccessHarness h, TenancyFixture fx, string email)
    {
        var link = await SecretAsync(h, fx, email, "hrm.candidate.offer_link", "link");
        return link[(link.LastIndexOf('/') + 1)..];
    }

    public static Task<CareersReply> PublicAsync(AccessHarness h, HttpMethod method, string path, object? json = null, string? address = null, string? session = null) =>
        CareersSupport.SendAsync(h.App, TenancyFixture.HostOf(h.Code), method, path, json, null, address, session, ct: Ct);

    /// <summary>Asks for the offer's code and reads it from the e-mail.</summary>
    public static async Task<string> CodeAsync(AccessHarness h, TenancyFixture fx, string token, string email, string? address = null)
    {
        var asked = await PublicAsync(h, HttpMethod.Post, $"{Pub}/offers/{token}/code", new { }, address);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        return await SecretAsync(h, fx, email, "hrm.candidate.offer_code", "code");
    }

    public static async Task<CareersReply> AcceptAsync(AccessHarness h, TenancyFixture fx, string token, string email, string? address = null)
    {
        var code = await CodeAsync(h, fx, token, email, address);
        return await PublicAsync(h, HttpMethod.Post, $"{Pub}/offers/{token}/decision", new { decision = "accept", code, consent = "I accept" }, address);
    }

    public static async Task<string> SessionAsync(AccessHarness h, TenancyFixture fx, string email)
    {
        var form = await PublicAsync(h, HttpMethod.Get, Pub);
        var token = form.Json.GetProperty("accountToken").GetString()!;
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        var asked = await PublicAsync(h, HttpMethod.Post, Pub + "/codes", new { email, purpose = "sign_in", @for = "account", formToken = token });
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        await using var c = await h.OwnerAsync(ct: Ct);
        var code = await CareersSupport.CodeAsync(fx, c, h.Code, email, Ct);
        var signed = await PublicAsync(h, HttpMethod.Post, Pub + "/session", new { email, code, formToken = token });
        Assert.True(signed.Status == HttpStatusCode.OK, signed.Body);
        return signed.Json.GetProperty("session").GetString()!;
    }

    /// <summary>A candidate who can sign in: the account row and the e-mail hash the careers service uses (made by SQL like an application does).</summary>
    public static async Task MakeSignableAsync(AccessHarness h, TenancyFixture fx, Guid candidate, string email)
    {
        var hash = await CareersSupport.EmailHashAsync(fx, h.Code, email, Ct);
        await using var c = await h.OwnerAsync(ct: Ct);
        await CareersSupport.ExecAsync(c, "update hrm.candidates set email_hash = $1 where id = $2", Ct, hash, candidate);
        await CareersSupport.ExecAsync(c, """
            insert into hrm.candidate_accounts (id, candidate_id, email_verified_at, failed_count, session_epoch, created_at, created_by, updated_at, updated_by, row_version)
            values (gen_random_uuid(), $1, now(), 0, 1, now(), $2, now(), $2, 1)
            """, Ct, candidate, Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId);
    }

    public static async Task<T> OwnerScalarAsync<T>(AccessHarness h, string sql, params object?[] values)
    {
        await using var c = await h.OwnerAsync(ct: Ct);
        return await CareersSupport.ScalarAsync<T>(c, sql, Ct, values);
    }

    public static Task<NpgsqlConnection> OwnerAsync(AccessHarness h) => h.OwnerAsync(ct: Ct);

    public static string Utf8(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    /// <summary>A salary structure with the offer's pay component in it, made through the real pay set-up API.</summary>
    public static async Task<Guid> StructureAsync(AccessHarness h, OfferCase c, string name = "Structure", bool approval = false)
    {
        await using (var o = await OwnerAsync(h))
        {
            await CareersSupport.SetAsync(o, "hrm.pay.change_approval", "false", Ct); // the structure is written at once
        }

        var admin = await h.UserAsync(Ct, null, "payroll_manager");
        var today = h.Today;
        var component = await h.ScalarAsync<Guid>("select id from hrm.pay_components where company_id = $1 and code = $2", Ct, c.Rig.Company, c.Component);
        var structure = await h.PostAsync(admin, "/api/hrm/salary-structures", new { companyId = c.Rig.Company, code = "S" + Guid.NewGuid().ToString("N")[..8], nameI18n = new { en = name, ur = "ڈھانچہ" } }, Ct);
        Assert.True(structure.Status == HttpStatusCode.Created, structure.Body);
        var id = structure.Json.GetProperty("id").GetGuid();
        var set = await h.PutAsync(admin, $"/api/hrm/salary-structures/{id}", new
        {
            rowVersion = await h.ScalarAsync<long>("select row_version from hrm.salary_structures where id = $1", Ct, id),
            components = new { validFrom = today.AddYears(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), items = new[] { new { componentId = component, evaluationOrder = 1, defaultAmount = (decimal?)1m, defaultPercent = (decimal?)null, isMandatory = true } } },
        }, Ct);
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        if (approval)
        {
            await using var o = await OwnerAsync(h);
            await CareersSupport.SetAsync(o, "hrm.pay.change_approval", "true", Ct);
        }

        return id;
    }
}
