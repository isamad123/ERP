#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Documents;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Access;

/// <summary>
/// A customer whose administrators class fields (FR-ADM-SEC-05), with people who have the same rights for every record: one may not read what has the class salary, one may read it, one may change it. In a customer
/// of its own, because a class holds for the whole customer.
/// </summary>
public abstract class ClosedPagesRig(TenancyFixture fx, string customer) : IAsyncLifetime
{
    private protected AccessHarness _h = null!;
    private protected Guid _admin;
    private protected Guid _plain;
    private protected Guid _reader;
    private protected Guid _writer;

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, customer);
        _h.Clock.Reset();
        _admin = await _h.UserAsync(Ct, null, "tenant_admin");
        await using var c = await _h.OwnerAsync(null, Ct);
        var rights = await AccessHarness.ScalarAsync<string[]>(c, "select array_agg(code) from iam.permissions where (code like 'hrm.%' and code not like 'hrm.trails.%') or code = 'itg.exports.run'", Ct);
        // Two people with the same rights for every record; only the second may read what has the class salary.
        _plain = await UserAsync(await _h.RoleAsync(Ct, rights, [("*", "all")]));
        _writer = await UserAsync(await _h.RoleAsync(Ct, rights, [("*", "all")], [("*", "class:salary", "editable")])); // hires, whatever the other tests classed
        _reader = await UserAsync(await _h.RoleAsync(Ct, rights, [("*", "all")], [("*", "class:salary", "read_only")]));
    }

    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        _h.Clock.Reset();
        return ValueTask.CompletedTask;
    }

    protected async Task<Guid> UserAsync(Guid role)
    {
        var user = await _h.UserAsync(Ct);
        await _h.AssignAsync(user, role, null, _h.Today.AddDays(-1), null, Ct);
        return user;
    }

    protected async Task ClassAsync(string table, params string[] fields)
    {
        foreach (var field in fields)
        {
            var given = await _h.PostAsync(_admin, "/api/cfg/field-classifications", new { resource = table, fieldKey = field, fieldClass = "salary", reason = "TEST" }, Ct);
            Assert.True(given.Status == HttpStatusCode.Created, table + "." + field + ": " + given.Body);
        }
    }

    protected async Task<Guid> RowAsync(string table, Guid company, params (string Column, object? Value)[] values) =>
        (Guid)(await _h.RowAsync(table, company, values.ToDictionary(v => v.Column, v => v.Value, StringComparer.Ordinal), Ct))["id"]!;

    /// <summary>The names in the answer, at any depth, that hold a value.</summary>
    protected static HashSet<string> Shown(JsonElement json)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        Walk(json);
        return names;

        void Walk(JsonElement e)
        {
            if (e.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in e.EnumerateArray()) { Walk(item); }
            }
            else if (e.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in e.EnumerateObject())
                {
                    if (p.Value.ValueKind != JsonValueKind.Null) { names.Add(p.Name); }
                    Walk(p.Value);
                }
            }
        }
    }

    protected async Task<Answer> OkAsync(Guid user, string path)
    {
        var answer = await _h.GetAsync(user, path, Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, path + ": " + answer.Body);
        return answer;
    }

    protected async Task ShowsAsync(Guid user, string path, bool shows, params string[] names)
    {
        var shown = Shown((await OkAsync(user, path)).Json);
        Assert.True(names.All(n => shown.Contains(n) == shows), $"{path} {(shows ? "should show" : "should leave out")} {string.Join(", ", names)}; it shows {string.Join(", ", shown.Order(StringComparer.Ordinal))}");
    }

    protected async Task<Guid> HireAsync(Guid company, (Guid OrgUnit, Guid Branch) place, object assignment)
    {
        var made = await _h.PostAsync(_writer, "/api/hrm/employments", new { personId = await RowAsync("hrm.persons", Guid.Empty), companyId = company, employeeType = "permanent", joiningDate = Iso(_h.Today.AddDays(-200)), assignment }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created && place.OrgUnit != Guid.Empty, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    /// <summary>The file of a list as this person gets it: asked for, made by the worker, downloaded.</summary>
    protected async Task<string> ExportAsync(Guid user, string source, object query, Guid company, params string[] columns)
    {
        var asked = await _h.PostAsync(user, "/api/itg/exports", new
        {
            source, query, format = "csv", companyId = company, language = "en", reason = "TEST", columns = columns.Select(c => new { field = c, label = c }).ToArray(),
        }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        await using (var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            await rig.RunUntilIdleAsync(rig.Worker(extra: x => DocumentTestServices.Register(x, _h.FilesRoot)), Ct);
        }

        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var file = await client.GetAsync(new Uri($"/api/itg/exports/{asked.Json.GetProperty("id").GetGuid()}/download", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        return Encoding.UTF8.GetString(await file.Content.ReadAsByteArrayAsync(Ct)).TrimEnd();
    }
}
