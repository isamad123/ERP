using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Api;

namespace Erp.IntegrationTests.Api;

/// <summary>
/// Slice S1.53b (NFR-15, FR-KRN-INT-11, FR-HRM-API-01; policy <c>docs/runbooks/api-versioning.md</c>): release 1.0 is the first API version, so
/// the test proves the version rule: no header answers the current version, a served version is answered and named, any other is refused
/// before any work with the list of served versions, and the web application's pages are not touched by it.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "FR-KRN-INT-01")]
public sealed class ApiVersionTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForAsync(fx);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<(HttpStatusCode Status, string? Version, string? Supported, string Body)> GetAsync(Guid user, string path, params string[] versions)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        foreach (var v in versions)
        {
            request.Headers.TryAddWithoutValidation(ApiVersioning.Header, v);
        }

        using var response = await client.SendAsync(request, Ct);
        return (response.StatusCode,
            response.Headers.TryGetValues(ApiVersioning.Header, out var a) ? string.Join(",", a) : null,
            response.Headers.TryGetValues(ApiVersioning.SupportedHeader, out var s) ? string.Join(",", s) : null,
            await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task S153b_NFR_15_FR_KRN_INT_11_a_request_without_a_version_or_with_version_1_is_answered_by_version_1_and_names_it()
    {
        var user = await _h.UserAsync(Ct, null, "employee");
        var plain = await GetAsync(user, "/api/kernel/me");
        Assert.Equal(HttpStatusCode.OK, plain.Status);
        Assert.Equal("1", plain.Version);
        Assert.Equal("1", plain.Supported);

        var named = await GetAsync(user, "/api/kernel/me", "1");
        Assert.Equal(HttpStatusCode.OK, named.Status);
        Assert.Equal("1", named.Version);
        Assert.Equal(1, ApiVersioning.Current);
    }

    [Theory]
    [InlineData("2")]
    [InlineData("0")]
    [InlineData("1.1")]
    [InlineData("v1")]
    public async Task S153b_NFR_15_FR_HRM_API_01_a_version_the_host_does_not_serve_is_refused_with_the_served_versions_before_any_work(string asked)
    {
        var user = await _h.UserAsync(Ct);
        var refused = await GetAsync(user, "/api/kernel/me", asked);
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        using var problem = JsonDocument.Parse(refused.Body);
        Assert.Equal(ApiVersioning.UnsupportedKey, problem.RootElement.GetProperty("title").GetString());
        Assert.Equal(1, problem.RootElement.GetProperty("supported")[0].GetInt32());
        Assert.Equal("1", refused.Supported);
        Assert.Null(refused.Version);

        // Two different version headers are refused too: one request has one version.
        Assert.Equal(HttpStatusCode.BadRequest, (await GetAsync(user, "/api/kernel/me", "1", "2")).Status);

        // The refusal comes before tenant and access work: even an unknown host's answer is the version refusal, not a 404.
        using var stranger = TenancyFixture.Client(_h.App, "nobody.invalid", null);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/kernel/me");
        request.Headers.TryAddWithoutValidation(ApiVersioning.Header, asked);
        using var response = await stranger.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task S153b_NFR_15_the_health_check_is_not_an_api_answer_and_carries_no_version()
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), null);
        using var response = await client.GetAsync(new Uri("/health", UriKind.Relative), Ct);
        Assert.False(response.Headers.Contains(ApiVersioning.Header));
        Assert.False(response.Headers.Contains(ApiVersioning.SupportedHeader));
    }
}
