using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Payments;
using Erp.IntegrationTests.PayRuns;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.ParallelRuns;

/// <summary>
/// A company with a locked payroll run of two employees (A: 50,000 basic, B: 40,000, no other component, so net equals basic) and the people of the parallel-run tool (slice S1.62a): an importer who
/// compares and reviews, an accepter who may also review, and an approver who signs off. The legacy file is built here as CSV; amounts are fictional TEST figures.
/// </summary>
internal sealed class ParallelRig
{
    public const string Runs = "/api/hrm/parallel-runs";
    public const string Mappings = "/api/hrm/parallel-mappings";

    private readonly AccessHarness _h;
    private readonly TenancyFixture _fx;

    private ParallelRig(AccessHarness h, TenancyFixture fx, PaymentRig pay)
    {
        _h = h;
        _fx = fx;
        Pay = pay;
    }

    public PaymentRig Pay { get; }

    public Guid Company => Pay.Rig.Company;

    public Guid Run { get; private set; }

    public Guid A { get; private set; }

    public Guid B { get; private set; }

    public string NoA { get; private set; } = string.Empty;

    public string NoB { get; private set; } = string.Empty;

    public Guid Importer { get; private set; }

    public Guid Reviewer { get; private set; }

    public Guid Approver { get; private set; }

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static string[] ManageRights { get; } =
    [
        "hrm.parallel_runs.read", "hrm.parallel_runs.manage", "hrm.parallel_run_lines.read", "hrm.parallel_run_differences.read", "hrm.parallel_run_mappings.read",
        "hrm.pay_runs.read", "hrm.pay.results.read", "hrm.pay_results.read", "hrm.pay_result_lines.read", "hrm.employments.read", "hrm.pay_components.read",
        "itg.exports.run",
    ];

    public static async Task<ParallelRig> CreateAsync(AccessHarness h, TenancyFixture fx, bool lockRun = true)
    {
        var pay = await PaymentRig.CreateAsync(h, fx);
        var rig = new ParallelRig(h, fx, pay)
        {
            A = await pay.EmployeeAsync(50_000m, pay.Bank_(1, "remainder")),
            B = await pay.EmployeeAsync(40_000m, pay.Bank_(1, "remainder")),
        };
        rig.NoA = await h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, rig.A);
        rig.NoB = await h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, rig.B);
        rig.Importer = await rig.PersonAsync(ManageRights, "editable");
        rig.Reviewer = await rig.PersonAsync(ManageRights, "editable");
        rig.Approver = await h.UserAsync(Ct, null, "payroll_approver");
        if (lockRun)
        {
            rig.Run = await pay.LockedRunAsync();
        }

        return rig;
    }

    public async Task<Guid> PersonAsync(string[] rights, string salary)
    {
        var user = await _h.UserAsync(Ct);
        await _h.AssignAsync(user, await _h.RoleAsync(Ct, rights, [("*", "all")], salary is "none" ? [] : [("*", "class:salary", salary)]), null, Pay.Rig.Today.AddDays(-1), null, Ct);
        return user;
    }

    /// <summary>The lines of the legacy file as CSV text (header EmpNo, Code, Amount).</summary>
    public static byte[] Csv(params (string No, string Code, string Amount)[] rows) =>
        Encoding.UTF8.GetBytes("EmpNo,Code,Amount\n" + string.Concat(rows.Select(r => $"{r.No},{r.Code},{r.Amount}\n")));

    public static readonly string MappingJson = "{\"employeeKey\":\"EmpNo\",\"componentCode\":\"Code\",\"amount\":\"Amount\"}";

    public async Task<(HttpStatusCode Status, JsonElement Body)> FormAsync(Guid user, string path, IEnumerable<(string Name, string Value)> fields, byte[]? file = null, string fileName = "legacy.csv")
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var form = new MultipartFormDataContent();
        foreach (var (name, value) in fields)
        {
            form.Add(new StringContent(value), name);
        }

        if (file is not null)
        {
            var content = new ByteArrayContent(file);
            content.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
            form.Add(content, "file", fileName);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(path, UriKind.Relative)) { Content = form };
        using var response = await client.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        return (response.StatusCode, text.Length > 0 && text[0] is '{' or '[' ? JsonDocument.Parse(text).RootElement.Clone() : default);
    }

    public static string Iso(DateOnly d) => PayRunRig.Iso(d);

    public async Task<Guid> MapAsync(string kind, string legacy, string target, DateOnly? from = null)
    {
        var made = await _h.PostAsync(Importer, Mappings, new { companyId = Company, kind, legacyCode = legacy, target, validFrom = PayRunRig.Iso(from ?? Pay.Rig.Period.Start.AddDays(-400)) }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    public async Task<Guid> CreateRunAsync(string label = "Old system March", decimal? amount = 5m, decimal? percent = 0.001m)
    {
        var made = await _h.PostAsync(Importer, Runs, new { payRunId = Run, legacyLabel = label, toleranceAmount = amount, tolerancePercent = percent }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    public async Task<JsonElement> ImportAsync(Guid id, byte[] file, bool preview = false, string? mapping = null)
    {
        var (status, body) = await FormAsync(Importer, $"{Runs}/{id}/import", [("mapping", mapping ?? MappingJson), ("preview", preview ? "true" : "false")], file);
        Assert.True(status is HttpStatusCode.Created or HttpStatusCode.OK, body.ToString());
        return body;
    }

    public async Task<Answer> CompareAsync(Guid id, Guid? user = null) => await _h.PostAsync(user ?? Importer, $"{Runs}/{id}/compare", null, Ct);

    public async Task<JsonElement[]> DifferencesAsync(Guid id, Guid? user = null, string query = "")
    {
        var answer = await _h.GetAsync(user ?? Importer, $"{Runs}/{id}/differences?limit=500{query}", Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        return [.. answer.Json.GetProperty("items").EnumerateArray()];
    }

    /// <summary>The standard legacy file: A matches, B's basic is 3 off (within the tolerance of 5), B's net is 500 off, one code has no mapping and one key belongs to nobody.</summary>
    public async Task<Guid> ComparedAsync()
    {
        await MapAsync("component", "BASIC_OLD", Pay.Basic.Code);
        await MapAsync("component", "NET", "net");
        var id = await CreateRunAsync();
        await ImportAsync(id, Csv((NoA, "BASIC_OLD", "50000.00"), (NoA, "NET", "50000"), (NoB, "BASIC_OLD", "40003"), (NoB, "NET", "40500"), (NoB, "XTRA", "100"), ("GHOST-1", "BASIC_OLD", "123")));
        var compared = await CompareAsync(id);
        Assert.True(compared.Status == HttpStatusCode.OK, compared.Body);
        return id;
    }

    /// <summary>The importer accepts every difference that is not explained yet: only then can the sign-off be asked for (G23, R-3638).</summary>
    public async Task AcceptAllAsync(Guid id, string reason = "legacy error")
    {
        var open = (await DifferencesAsync(id, query: "&unexplained=true")).Select(d => d.GetProperty("id").GetGuid()).ToArray();
        var accepted = await _h.PostAsync(Importer, $"{Runs}/{id}/accept", new { differenceIds = open, reason, accepted = true }, Ct);
        Assert.True(accepted.Status == HttpStatusCode.OK, accepted.Body);
    }
}
