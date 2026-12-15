using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;

namespace Erp.IntegrationTests.ApiClients;

/// <summary>
/// Slice S1.74a (CR-164, R-1261; FR-KRN-IAM-05): OAuth client credentials (RFC 6749 section 4.4) over the API clients of S1.27c. A client exchanges its id and secret
/// for a short-lived bearer token at <c>/api/iam/oauth/token</c>; the token carries the scopes asked for (never more than the client's) and every call with it is checked
/// against the client again (status, expiry, allow list, scopes) and passes the same gate as an API key (scopes, never <c>/api/iam</c>).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ApiClientTokenTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Clients = "/api/iam/api-clients";
    private const string PushScope = "hrm.attendance_devices.push";
    private const string AssessmentScope = "hrm.assessments.push";
    private const string Inside = "10.1.2.3";
    private static readonly string[] Allow = ["10.1.2.0/24"];
    private static readonly string[] BothScopes = [PushScope, AssessmentScope];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        await SetSettingAsync("iam.maker_checker.sensitive_roles", "false");
    }

    public async ValueTask DisposeAsync() => await SetSettingAsync("iam.maker_checker.sensitive_roles", "true");

    [Fact]
    public async Task FR_KRN_IAM_05_a_client_gets_a_token_with_its_secret_and_the_token_opens_exactly_what_the_key_opens()
    {
        var made = await CreateAsync(BothScopes);
        var (status, token) = await TokenAsync(made.ClientId, made.Secret, basic: true);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Bearer", token.GetProperty("token_type").GetString());
        Assert.InRange(token.GetProperty("expires_in").GetInt32(), 60, 3600);
        Assert.Equal(string.Join(' ', BothScopes.Order(StringComparer.Ordinal)), token.GetProperty("scope").GetString());
        var bearer = token.GetProperty("access_token").GetString()!;

        // In its scopes: the push endpoint answers (404: an unknown device, after the gate let it in), as with the key.
        Assert.Equal(HttpStatusCode.NotFound, await CallAsync(bearer));
        // Never /api/iam, never an endpoint outside its scopes.
        Assert.Equal(HttpStatusCode.Forbidden, await CallAsync(bearer, "/api/iam/api-clients", HttpMethod.Get));
        Assert.Equal(HttpStatusCode.Forbidden, await CallAsync(bearer, "/api/org/companies", HttpMethod.Get));

        // The form works as well as HTTP Basic.
        Assert.Equal(HttpStatusCode.OK, (await TokenAsync(made.ClientId, made.Secret, basic: false)).Status);
    }

    [Fact]
    public async Task FR_KRN_IAM_05_a_token_asks_only_for_a_narrower_scope_and_a_wrong_secret_or_grant_gets_no_token()
    {
        var made = await CreateAsync([PushScope]);
        var (narrowStatus, narrow) = await TokenAsync(made.ClientId, made.Secret, basic: true, scope: PushScope);
        Assert.Equal(HttpStatusCode.OK, narrowStatus);
        Assert.Equal(PushScope, narrow.GetProperty("scope").GetString());

        var (wider, widerBody) = await TokenAsync(made.ClientId, made.Secret, basic: true, scope: PushScope + " " + AssessmentScope);
        Assert.Equal(HttpStatusCode.BadRequest, wider);
        Assert.Equal("invalid_scope", widerBody.GetProperty("error").GetString());
        var (wrong, wrongBody) = await TokenAsync(made.ClientId, made.Secret + "x", basic: true);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong);
        Assert.Equal("invalid_client", wrongBody.GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await TokenAsync(made.ClientId, made.Secret, basic: true, grant: "password")).Status);
        // A refused secret is a security event, as for a key, and never holds the secret.
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.security_events where event_type = 'iam.api_key_refused' and subject = $1::text", Ct, made.Id) >= 1);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from aud.security_events where details::text like '%' || $1 || '%'", Ct, made.Secret));

        // From outside the allow list: no token.
        Assert.Equal(HttpStatusCode.Forbidden, (await TokenAsync(made.ClientId, made.Secret, basic: true, ip: "192.0.2.7")).Status);
    }

    [Fact]
    public async Task FR_KRN_IAM_05_revoking_the_client_or_calling_from_outside_its_allow_list_stops_its_token_at_once()
    {
        var manager = await ManagerAsync();
        var made = await CreateAsync([PushScope], manager);
        var bearer = (await TokenAsync(made.ClientId, made.Secret, basic: true)).Body.GetProperty("access_token").GetString()!;
        Assert.Equal(HttpStatusCode.NotFound, await CallAsync(bearer));
        Assert.Equal(HttpStatusCode.Forbidden, await CallAsync(bearer, ip: "192.0.2.7"));

        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(manager, $"{Clients}/{made.Id}/revoke", null, Ct)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, await CallAsync(bearer));
    }

    [Fact]
    public async Task FR_KRN_IAM_05_a_token_of_one_customer_is_refused_on_another_customers_host()
    {
        var made = await CreateAsync([PushScope]);
        var bearer = (await TokenAsync(made.ClientId, made.Secret, basic: true)).Body.GetProperty("access_token").GetString()!;
        var other = await _h.ProvisionAsync("ot", Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, await CallAsync(bearer, host: other));
        Assert.Equal(HttpStatusCode.Unauthorized, (await TokenAsync(made.ClientId, made.Secret, basic: true, host: other)).Status);
    }

    // ------------------------------------------------------------------ material

    private Task SetSettingAsync(string key, string json) =>
        _h.ExecAsync("""
            insert into cfg.setting_values (id, setting_key, layer, scope_id, value, created_at, created_by, updated_at, updated_by)
            values ($1, $2, 'tenant', null, $3::jsonb, now(), $4, now(), $4)
            on conflict (setting_key, layer, scope_id) do update set value = excluded.value
            """, Ct, Guid.CreateVersion7(), key, json, BaselineSeed.SystemUserId);

    private async Task<Guid> ManagerAsync()
    {
        var user = await _h.UserAsync(Ct);
        await _h.AssignAsync(user, await _h.RoleAsync(Ct, ["iam.api_clients.manage", "iam.api_clients.read", "iam.maker_checker.approve"]), null, _h.Today.AddDays(-1), null, Ct);
        return user;
    }

    private sealed record Made(Guid Id, string ClientId, string Secret);

    private async Task<Made> CreateAsync(string[] scopes, Guid? manager = null)
    {
        var by = manager ?? await ManagerAsync();
        var answer = await _h.PostAsync(by, Clients, new { name = "Gateway " + Guid.NewGuid().ToString("N")[..8], scopes, ipAllow = Allow, rateLimitPerMinute = 600 }, Ct);
        Assert.True(answer.Status == HttpStatusCode.Created, answer.Body);
        return new Made(answer.Json.GetProperty("id").GetGuid(), answer.Text("clientId")!, answer.Text("secret")!);
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> TokenAsync(string clientId, string secret, bool basic, string? scope = null, string grant = "client_credentials", string ip = Inside, string? host = null)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(host ?? _h.Code));
        using var request = new HttpRequestMessage(HttpMethod.Post, ClientTokenPath);
        var form = new Dictionary<string, string> { ["grant_type"] = grant };
        if (basic)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.EscapeDataString(clientId) + ":" + Uri.EscapeDataString(secret))));
        }
        else
        {
            form["client_id"] = clientId;
            form["client_secret"] = secret;
        }

        if (scope is not null)
        {
            form["scope"] = scope;
        }

        request.Content = new FormUrlEncodedContent(form);
        request.Headers.Add("X-Test-Remote-Address", ip);
        using var response = await client.SendAsync(request, Ct);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        return (response.StatusCode, JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.Clone());
    }

    private static string ClientTokenPath => ApiClientCodes.TokenPath;

    private async Task<HttpStatusCode> CallAsync(string bearer, string path = "", HttpMethod? method = null, string ip = Inside, string? host = null)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(host ?? _h.Code), bearer);
        using var request = new HttpRequestMessage(method ?? HttpMethod.Post, path.Length > 0 ? path : $"/api/hrm/attendance/devices/{Guid.NewGuid()}/push");
        request.Headers.Add("X-Test-Remote-Address", ip);
        if ((method ?? HttpMethod.Post) != HttpMethod.Get)
        {
            request.Content = new StringContent("""{"records":[]}""", Encoding.UTF8, "application/json");
        }

        using var response = await client.SendAsync(request, Ct);
        return response.StatusCode;
    }
}
