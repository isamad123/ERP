using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Identity;
using Erp.IntegrationTests.Tenancy;
using Microsoft.AspNetCore.Builder;
using Npgsql;

namespace Erp.IntegrationTests.Recruitment;

/// <summary>A published posting made by SQL for the careers tests and probes: its requisition, its id, its public id and its question.</summary>
public sealed record CareersPosting(Guid Company, Guid Requisition, Guid Posting, string PublicId, string Title, Guid Question);

/// <summary>One answer of the careers API.</summary>
public sealed record CareersReply(HttpStatusCode Status, string Body, HttpResponseMessage? Raw = null)
{
    public JsonElement Json => JsonDocument.Parse(Body).RootElement.Clone();

    public string? Title => Body.Length > 0 && Body[0] == '{' && Json.TryGetProperty("title", out var t) ? t.GetString() : null;
}

/// <summary>
/// Helpers of the public careers tests (slice S1.66a): switch a customer's careers page on (as an administrator would, in its database), make a published posting
/// with one question, read the code a candidate was e-mailed (decrypted with the customer's key exactly as the sender does) and mint a form token as the service
/// mints it (the token must be a few seconds old, so a probe mints one with an earlier issue time instead of waiting).
/// </summary>
public static class CareersSupport
{
    public const string Base = "/api/public/careers";
    public const string NoticeVersion = "test-notice-1";

    /// <summary>Opens the careers page of the customer: switch, notice, call limits, pool period and one identifier kind.</summary>
    public static async Task EnableAsync(NpgsqlConnection c, CancellationToken ct, int perAddress = 10_000, int perCustomer = 100_000, int poolMonths = 12)
    {
        ArgumentNullException.ThrowIfNull(c);
        foreach (var (key, json) in new[]
        {
            ("hrm.rec.careers_enabled", "true"), ("hrm.rec.public_rate_per_minute", perAddress.ToString(CultureInfo.InvariantCulture)),
            ("hrm.rec.public_customer_rate_per_minute", perCustomer.ToString(CultureInfo.InvariantCulture)), ("hrm.rec.privacy_notice_version", JsonSerializer.Serialize(NoticeVersion)),
            ("hrm.rec.privacy_notice_en", "\"We keep your application to consider you for the job. TEST notice.\""), ("hrm.rec.privacy_notice_ur", "\"ہم آپ کی درخواست ملازمت پر غور کے لیے رکھتے ہیں۔\""),
            ("hrm.rec.pool_default_months", poolMonths.ToString(CultureInfo.InvariantCulture)), ("hrm.rec.national_id_kinds", "[\"test_id\"]"),
        })
        {
            await SetAsync(c, key, json, ct);
        }
    }

    public static async Task SetAsync(NpgsqlConnection c, string key, string json, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(c);
        await using var command = new NpgsqlCommand("""
            insert into cfg.setting_values (id, setting_key, layer, scope_id, value, created_at, created_by, updated_at, updated_by)
            values ($1, $2, 'tenant', null, $3::jsonb, now(), $4, now(), $4)
            on conflict (setting_key, layer, scope_id) do update set value = excluded.value, updated_at = excluded.updated_at, row_version = cfg.setting_values.row_version + 1
            """, c);
        command.Parameters.Add(new NpgsqlParameter { Value = Guid.CreateVersion7() });
        command.Parameters.Add(new NpgsqlParameter { Value = key });
        command.Parameters.Add(new NpgsqlParameter { Value = json });
        command.Parameters.Add(new NpgsqlParameter { Value = BaselineSeed.SystemUserId });
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// An approved requisition and a published posting of the company's first unit with one yes/no question whose "no" asks a recruiter to look (knockout).
    /// <paramref name="status"/> may be draft, published or closed.
    /// </summary>
    public static async Task<CareersPosting> PostingAsync(NpgsqlConnection c, Guid company, CancellationToken ct, string status = "published", string title = "Probe officer", DateTimeOffset? closesAt = null, int headcount = 1)
    {
        ArgumentNullException.ThrowIfNull(c);
        var by = BaselineSeed.SystemUserId;
        await ExecAsync(c, """
            insert into org.org_unit_types (id, code, name_i18n, created_at, created_by, updated_at, updated_by)
            select $1, 'CAREERS-T', '{"en":"Careers unit type","ur":"کیریئر یونٹ کی قسم"}'::jsonb, now(), $2, now(), $2 where not exists (select 1 from org.org_unit_types)
            """, ct, Guid.CreateVersion7(), BaselineSeed.SystemUserId);
        await ExecAsync(c, """
            insert into org.org_units (id, company_id, code, name_i18n, unit_type_id, created_at, created_by, updated_at, updated_by)
            select $1, $2, 'CAREERS-' || left(replace($1::text, '-', ''), 8), '{"en":"Careers unit","ur":"کیریئر یونٹ"}'::jsonb, t.id, now(), $3, now(), $3
            from org.org_unit_types t where not exists (select 1 from org.org_units u where u.company_id = $2 and not u.is_deleted and u.is_active) order by t.created_at limit 1
            """, ct, Guid.CreateVersion7(), company, BaselineSeed.SystemUserId);
        var unit = await ScalarAsync<Guid>(c, "select id from org.org_units where company_id = $1 and not is_deleted and is_active order by created_at limit 1", ct, company);
        var requisition = Guid.CreateVersion7();
        var posting = Guid.CreateVersion7();
        var question = Guid.CreateVersion7();
        var publicId = Convert.ToHexStringLower(Guid.NewGuid().ToByteArray());
        await ExecAsync(c, """
            insert into hrm.requisitions (id, company_id, requisition_no, org_unit_id, job_title, headcount, status, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, '', $3, $4, $6, 'draft', now(), $5, now(), $5, 1)
            """, ct, requisition, company, unit, title, by, headcount);
        await ExecAsync(c, "update hrm.requisitions set status = 'pending' where id = $1", ct, requisition);
        await ExecAsync(c, "update hrm.requisitions set status = 'approved', requisition_no = 'REQ-T-' || left(replace($1::text, '-', ''), 12) where id = $1", ct, requisition);
        await ExecAsync(c, """
            insert into hrm.job_postings (id, company_id, requisition_id, public_id, title, description, org_unit_id, language, internal_only, status, custom, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, $4, $5, '<p>We are hiring.</p>', $6, 'en', false, 'draft', '{}'::jsonb, now(), $7, now(), $7, 1)
            """, ct, posting, company, requisition, publicId, title, unit, by);
        await ExecAsync(c, """
            insert into hrm.posting_questions (id, posting_id, sort_order, kind, required, text_i18n, knockout, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, 1, 'yes_no', true, '{"en":"Can you start within a month?","ur":"کیا آپ ایک ماہ میں شروع کر سکتے ہیں؟"}'::jsonb, '{"op":"eq","value":false}'::jsonb, now(), $3, now(), $3, 1)
            """, ct, question, posting, by);
        if (status != "draft")
        {
            await ExecAsync(c, "update hrm.job_postings set status = 'published', published_at = now() - interval '1 minute', published_by = $2, closes_at = $3 where id = $1", ct, posting, by, (object?)closesAt ?? DBNull.Value);
            await ExecAsync(c, "update hrm.requisitions set status = 'open' where id = $1", ct, requisition);
        }

        if (status == "closed")
        {
            await ExecAsync(c, "update hrm.job_postings set status = 'closed', closed_at = now() where id = $1", ct, posting);
        }

        return new CareersPosting(company, requisition, posting, publicId, title, question);
    }

    /// <summary>The code e-mailed to <paramref name="email"/> last (event hrm.candidate.code), decrypted as the sender job decrypts it.</summary>
    public static async Task<string> CodeAsync(TenancyFixture fx, NpgsqlConnection c, string tenant, string email, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(fx);
        var secret = await ScalarAsync<byte[]>(c, "select secret from ntf.outbound_messages where recipient = $1 and event_code = 'hrm.candidate.code' order by created_at desc, xmin::text::bigint desc limit 1", ct, email);
        var key = await fx.Secrets.GetAsync(TenantFieldKeys.Reference(tenant), ct) ?? throw new InvalidOperationException("no field key for " + tenant);
        var plain = new AesGcmFieldEncryptor(Convert.FromBase64String(key), TenantFieldKeys.KeyVersion).Decrypt(secret, Kernel.Infrastructure.Notifications.Email.EmailOutbox.SecretPurpose);
        return JsonSerializer.Deserialize<Dictionary<string, string>>(plain)!["code"];
    }

    /// <summary>A keyed hash as a service stores it, made with the customer's key (G21: a start code of the shared check-in screen).</summary>
    public static async Task<byte[]> KeyedHashAsync(TenancyFixture fx, string tenant, string value, string purpose, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(fx);
        var key = await fx.Secrets.GetAsync(TenantFieldKeys.Reference(tenant), ct) ?? throw new InvalidOperationException("no field key for " + tenant);
        return new AesGcmFieldEncryptor(Convert.FromBase64String(key), TenantFieldKeys.KeyVersion).BlindIndex(Encoding.UTF8.GetBytes(value), purpose);
    }

    /// <summary>The keyed hash of an offer link's token as the offer service stores it (S1.66c), made with the customer's key.</summary>
    public static async Task<byte[]> OfferTokenHashAsync(TenancyFixture fx, string tenant, string token, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(fx);
        var key = await fx.Secrets.GetAsync(TenantFieldKeys.Reference(tenant), ct) ?? throw new InvalidOperationException("no field key for " + tenant);
        return new AesGcmFieldEncryptor(Convert.FromBase64String(key), TenantFieldKeys.KeyVersion).BlindIndex(Encoding.UTF8.GetBytes(token), "hrm.offers.token_hash");
    }

    /// <summary>An offer already sent to the application's candidate, made by SQL along the moves the database allows; returns its offer id and link token.</summary>
    public static async Task<(Guid Offer, string Token)> SentOfferAsync(TenancyFixture fx, NpgsqlConnection c, string tenant, Guid application, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(fx);
        ArgumentNullException.ThrowIfNull(c);
        var offer = Guid.CreateVersion7();
        var token = Convert.ToHexStringLower(Guid.NewGuid().ToByteArray());
        var by = BaselineSeed.SystemUserId;
        await ExecAsync(c, """
            insert into hrm.offers (id, application_id, candidate_id, version, job_title, start_date, expires_at, language, status, created_at, created_by, updated_at, updated_by, row_version)
            select $1, a.id, a.candidate_id, 1, 'Probe officer', current_date + 30, now() + interval '30 days', 'en', 'draft', now(), $2, now(), $2, 1 from hrm.applications a where a.id = $3
            """, ct, offer, by, application);
        await ExecAsync(c, "insert into hrm.offer_lines (id, offer_id, component_code, amount, currency_code, created_at, created_by, updated_at, updated_by, row_version) values (gen_random_uuid(), $1, 'BASIC', 1000, 'TST', now(), $2, now(), $2, 1)", ct, offer, by);
        await ExecAsync(c, "update hrm.offers set status = 'pending', submitted_at = now() where id = $1", ct, offer);
        await ExecAsync(c, "update hrm.offers set status = 'approved', decided_at = now() where id = $1", ct, offer);
        await ExecAsync(c, "update hrm.offers set status = 'sent', sent_at = now(), terms_text = 'Probe terms', document_sha256 = repeat('a', 64), token_hash = $2 where id = $1", ct, offer, await OfferTokenHashAsync(fx, tenant, token, ct));
        return (offer, token);
    }

    /// <summary>The secret of the newest e-mail of an event to an address, decrypted as the sender job decrypts it.</summary>
    public static async Task<string> SecretAsync(TenancyFixture fx, NpgsqlConnection c, string tenant, string email, string eventCode, string key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(fx);
        var secret = await ScalarAsync<byte[]>(c, "select secret from ntf.outbound_messages where recipient = $1 and event_code = $2 order by created_at desc, xmin::text::bigint desc limit 1", ct, email, eventCode);
        var field = await fx.Secrets.GetAsync(TenantFieldKeys.Reference(tenant), ct) ?? throw new InvalidOperationException("no field key for " + tenant);
        var plain = new AesGcmFieldEncryptor(Convert.FromBase64String(field), TenantFieldKeys.KeyVersion).Decrypt(secret, Kernel.Infrastructure.Notifications.Email.EmailOutbox.SecretPurpose);
        return JsonSerializer.Deserialize<Dictionary<string, string>>(plain)![key];
    }

    /// <summary>A form token for the posting (its public id) or "account", issued at <paramref name="issued"/>, made with the customer's key as the careers service makes it.</summary>
    public static async Task<string> FormTokenAsync(TenancyFixture fx, string tenant, string form, DateTimeOffset issued, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(fx);
        var key = await fx.Secrets.GetAsync(TenantFieldKeys.Reference(tenant), ct) ?? throw new InvalidOperationException("no field key for " + tenant);
        var unix = issued.ToUnixTimeSeconds();
        var hash = new AesGcmFieldEncryptor(Convert.FromBase64String(key), TenantFieldKeys.KeyVersion).BlindIndex(Encoding.UTF8.GetBytes(form + "|" + unix.ToString(CultureInfo.InvariantCulture)), "hrm.job_postings.form_token");
        return unix.ToString(CultureInfo.InvariantCulture) + "." + Convert.ToBase64String(hash[..18]).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>The keyed hash of an e-mail address as the careers service stores it (the address is never stored beside a code).</summary>
    public static async Task<byte[]> EmailHashAsync(TenancyFixture fx, string tenant, string email, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(fx);
        var key = await fx.Secrets.GetAsync(TenantFieldKeys.Reference(tenant), ct) ?? throw new InvalidOperationException("no field key for " + tenant);
        return new AesGcmFieldEncryptor(Convert.FromBase64String(key), TenantFieldKeys.KeyVersion).BlindIndex(Encoding.UTF8.GetBytes(email), "hrm.candidates.email_hash");
    }

    /// <summary>The application form as the careers page sends it: part <c>data</c> and the files.</summary>
    public static MultipartFormDataContent Form(object data, params (string Field, string FileName, byte[] Content)[] files)
    {
        var form = new MultipartFormDataContent { { new StringContent(JsonSerializer.Serialize(data, JsonSerializerOptions.Web), Encoding.UTF8), "data" } };
        foreach (var (field, name, content) in files)
        {
            var part = new ByteArrayContent(content);
            part.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            form.Add(part, field, name);
        }

        return form;
    }

    public static byte[] Pdf(string text = "resume") => Encoding.UTF8.GetBytes("%PDF-1.7\n" + text + "\n%%EOF\n");

    /// <summary>Calls the careers API on a host as an anonymous client from an address (and optionally with a candidate session or a staff token).</summary>
    public static async Task<CareersReply> SendAsync(WebApplication app, string host, HttpMethod method, string path, object? json = null, HttpContent? content = null, string? address = null,
        string? session = null, string? token = null, IEnumerable<(string Name, string Value)>? headers = null, CancellationToken ct = default)
    {
        using var client = TenancyFixture.Client(app, host, token);
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        if (json is not null)
        {
            request.Content = new StringContent(json is string s ? s : JsonSerializer.Serialize(json, JsonSerializerOptions.Web), Encoding.UTF8, "application/json");
        }
        else if (content is not null)
        {
            request.Content = content;
        }

        request.Headers.TryAddWithoutValidation("X-Test-Remote-Address", address ?? "198.51.100.10");
        if (session is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Candidate-Session", session);
        }

        foreach (var (name, value) in headers ?? [])
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        var response = await client.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        return new CareersReply(response.StatusCode, body, response);
    }

    public static async Task ExecAsync(NpgsqlConnection c, string sql, CancellationToken ct, params object?[] values)
    {
        ArgumentNullException.ThrowIfNull(c);
        await using var command = new NpgsqlCommand(sql, c);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value ?? DBNull.Value });
        }

        await command.ExecuteNonQueryAsync(ct);
    }

    public static async Task<T> ScalarAsync<T>(NpgsqlConnection c, string sql, CancellationToken ct, params object?[] values)
    {
        ArgumentNullException.ThrowIfNull(c);
        await using var command = new NpgsqlCommand(sql, c);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value ?? DBNull.Value });
        }

        return (T)(await command.ExecuteScalarAsync(ct))!;
    }
}
