using System.Text.Json;
using Erp.Hrm.Contracts.Documents;
using Erp.Hrm.Application.Documents;
using Erp.Hrm.Application.Letters;
using Erp.Hrm.Contracts.Letters;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Application.SelfService;
using Erp.Hrm.Application.Tasks;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Contracts.Tasks;
using Erp.Kernel.Contracts.Settings;

namespace Erp.Hrm.Infrastructure.SelfService;

/// <summary>
/// Global search (slice S1.71a, FR-HRM-MUX-11): a composition of the lists the person already has, each asked for its own records and filtered here by exact or prefix match
/// (<see cref="DirectoryMatch"/>). A source the caller may not use (no permission, not licensed, no employment) gives nothing: its own answer says so.
/// </summary>
internal sealed class MeSearchService(
    IMeService me,
    IEngagementService engagement,
    ITaskService tasks,
    IHelpdeskService helpdesk,
    IDocumentVaultService vault,
    ILetterService letters,
    ILicensedFeatures licences) : IMeSearch
{
    private const int PerSource = 10;

    public const string QueryInvalid = "errors.hrm.search.query_invalid";

    public async Task<PeopleResult> SearchAsync(string? q, CancellationToken cancellationToken)
    {
        var term = q?.Trim() ?? string.Empty;
        if (term.Length is < DirectoryMatch.MinLength or > DirectoryMatch.MaxLength)
        {
            return PeopleResult.Invalid(QueryInvalid);
        }

        var groups = new List<SearchGroup>();
        var relations = await licences.IsLicensedAsync(CaseNames.Entitlement, cancellationToken).ConfigureAwait(false);
        if (relations)
        {
            Add(groups, "people", await PeopleAsync(term, cancellationToken).ConfigureAwait(false));
        }

        if (await licences.IsLicensedAsync(TaskNames.Entitlement, cancellationToken).ConfigureAwait(false))
        {
            Add(groups, "tasks", await TasksAsync(term, cancellationToken).ConfigureAwait(false));
        }

        Add(groups, "requests", await RequestsAsync(term, cancellationToken).ConfigureAwait(false));
        if (relations)
        {
            Add(groups, "helpdesk", await TicketsAsync(term, cancellationToken).ConfigureAwait(false));
        }

        Add(groups, "documents", await DocumentsAsync(term, cancellationToken).ConfigureAwait(false));
        Add(groups, "letters", await LettersAsync(term, cancellationToken).ConfigureAwait(false));
        return new PeopleResult(PeopleOutcome.Done, Body: new { q = term, groups });
    }

    private static void Add(List<SearchGroup> groups, string kind, IReadOnlyList<SearchHit> hits)
    {
        if (hits.Count > 0)
        {
            groups.Add(new SearchGroup(kind, hits.Count > PerSource ? [.. hits.Take(PerSource)] : hits));
        }
    }

    private async Task<IReadOnlyList<SearchHit>> PeopleAsync(string term, CancellationToken ct)
    {
        var body = Body(await engagement.DirectoryAsync(null, null, null, term, PerSource, ct).ConfigureAwait(false));
        return [.. Items(body, "people").Select(p => new SearchHit(
            Id(p, "employmentId"),
            Text(p, "name") ?? Text(p, "employeeNo") ?? string.Empty,
            Join(Text(p, "employeeNo"), Text(p, "title")),
            null))];
    }

    private async Task<IReadOnlyList<SearchHit>> TasksAsync(string term, CancellationToken ct)
    {
        var body = Body(await tasks.MineAsync(new TaskQuery(null, null, null, null, null, term, 50, 0), ct).ConfigureAwait(false));
        return [.. Items(body, "items").Where(t => Matches(term, Text(t, "taskNo"), Text(t, "title")))
            .Select(t => new SearchHit(Id(t, "id"), Text(t, "title") ?? string.Empty, Text(t, "taskNo"), Text(t, "status")))];
    }

    private async Task<IReadOnlyList<SearchHit>> RequestsAsync(string term, CancellationToken ct)
    {
        var rows = Items(Body(await me.ServiceRequestsAsync(null, ct).ConfigureAwait(false)), "items");
        if (rows.Count == 0)
        {
            return [];
        }

        var labels = Labels(Body(await me.ServiceKindsAsync(ct).ConfigureAwait(false)));
        return [.. rows.Where(r => Matches(term, Text(r, "requestNo"), [.. labels.GetValueOrDefault(Text(r, "kind") ?? string.Empty, [])]))
            .Select(r => new SearchHit(Id(r, "id"), Text(r, "requestNo") ?? string.Empty, Text(r, "kind"), Text(r, "status")))];
    }

    private async Task<IReadOnlyList<SearchHit>> TicketsAsync(string term, CancellationToken ct)
    {
        var body = Body(await helpdesk.MineAsync(ct).ConfigureAwait(false));
        var rows = body is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray().ToList() : [];
        return [.. rows.Where(t => Matches(term, Text(t, "ticketNo"), Text(t, "subject")))
            .Select(t => new SearchHit(Id(t, "id"), Text(t, "subject") ?? string.Empty, Text(t, "ticketNo"), Text(t, "status")))];
    }

    private async Task<IReadOnlyList<SearchHit>> DocumentsAsync(string term, CancellationToken ct)
    {
        var rows = Items(Body(await vault.ListAsync(new VaultQuery(null, null, null, null, null, true, 1, 100), ct).ConfigureAwait(false)), "items");
        if (rows.Count == 0)
        {
            return [];
        }

        var types = Labels(Body(await vault.TypesAsync(ct).ConfigureAwait(false)));
        return [.. rows.Where(d => Matches(term, null, [Text(d, "title"), .. types.GetValueOrDefault(Text(d, "documentType") ?? string.Empty, [])]))
            .Select(d => new SearchHit(Id(d, "id"), Text(d, "title") ?? Text(d, "documentType") ?? string.Empty, Text(d, "documentType"), Text(d, "status")))];
    }

    private async Task<IReadOnlyList<SearchHit>> LettersAsync(string term, CancellationToken ct)
    {
        var rows = Items(Body(await letters.ListAsync(new LetterQuery(null, null, null, true, false, 1, 100), ct).ConfigureAwait(false)), "items");
        if (rows.Count == 0)
        {
            return [];
        }

        var types = Labels(Body(await letters.TypesAsync(ct).ConfigureAwait(false)));
        return [.. rows.Where(l => Matches(term, Text(l, "letterNo"), [.. types.GetValueOrDefault(Text(l, "letterType") ?? string.Empty, [])]))
            .Select(l => new SearchHit(Id(l, "id"), Text(l, "letterNo") ?? string.Empty, Text(l, "letterType"), Text(l, "status")))];
    }

    /// <summary>The number exactly or by its start, or one of the texts by the start of the whole or of a word.</summary>
    private static bool Matches(string term, string? number, params string?[] texts) =>
        (number is not null && number.StartsWith(term, StringComparison.OrdinalIgnoreCase)) || texts.Any(t => DirectoryMatch.Starts(t, term));

    /// <summary>A source's answer as JSON; a refusal (no permission, no employment) is nothing.</summary>
    private static JsonElement? Body(PeopleResult result) =>
        result.Outcome is PeopleOutcome.Done or PeopleOutcome.Created && result.Body is { } body ? JsonSerializer.SerializeToElement(body, body.GetType(), JsonSerializerOptions.Web) : null;

    private static List<JsonElement> Items(JsonElement? body, string name) =>
        body is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? [.. list.EnumerateArray()] : [];

    /// <summary>The names of the codes of a catalogue answer: <c>{items:[{code, label:{en,ur}}]}</c>.</summary>
    private static Dictionary<string, string[]> Labels(JsonElement? body)
    {
        var result = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var item in Items(body, "items"))
        {
            if (Text(item, "code") is not { } code)
            {
                continue;
            }

            var label = item.TryGetProperty("label", out var l) ? l : item.TryGetProperty("name", out var n) ? n : default;
            result[code] = label.ValueKind == JsonValueKind.Object ? [.. label.EnumerateObject().Select(p => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : string.Empty)] : [];
        }

        return result;
    }

    private static string? Text(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static Guid Id(JsonElement row, string name) => Guid.TryParse(Text(row, name), out var id) ? id : Guid.Empty;

    private static string? Join(string? a, string? b) => a is null ? b : b is null ? a : a + " · " + b;
}
