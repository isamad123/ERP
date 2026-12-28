using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Contracts.Api;
using Erp.Kernel.Contracts.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Erp.Kernel.Api.Identity;

/// <summary>
/// What a customer classed, on the addresses whose service shows a table as it is stored (<see cref="PlainTablesMetadata"/>; R-3202, FR-ADM-SEC-05): the answer leaves out each such field, and the figures
/// worked out from it, unless the caller may read it. Such an answer mixes the rows of many people, so only a caller whose roles open the field on every row sees it; at an address of one record the
/// record's own rules decide. Without a class of the customer's own nothing is looked up and the answer is not touched.
/// </summary>
internal sealed class PlainAnswers
{
    private readonly HashSet<string> _names = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _open = new(StringComparer.Ordinal);
    private readonly List<PlainTable> _tables = [];

    private Guid? _record;
    private string? _recordTable;

    /// <summary>What is left out and a person types, by table: the save guard refuses to change it unseen.</summary>
    public Dictionary<string, IReadOnlyCollection<string>> NotTyped { get; } = new(StringComparer.Ordinal);

    /// <summary>Null when the address shows nothing the customer classed.</summary>
    public static async ValueTask<PlainAnswers?> OfAsync(EndpointFilterInvocationContext call, FieldClassOverlay classes, CancellationToken cancellationToken)
    {
        var http = call.HttpContext;
        var metadata = http.GetEndpoint()?.Metadata;
        if (metadata?.GetMetadata<PlainTablesMetadata>() is not { ByDesign: false } page || metadata.GetMetadata<GeneratedEndpointMetadata>() is not null)
        {
            return null;
        }

        PlainAnswers? answers = null;
        foreach (var table in page.Tables)
        {
            var keys = classes.KeysOf(table.Table).Where(k => table.Shows(k) && !table.Asked.Contains(k, StringComparer.Ordinal)).ToList();
            if (keys.Count == 0)
            {
                continue;
            }

            if (answers is null && page.Own is { } own
                && await http.RequestServices.GetServices<IOwnRecord>().Single(o => o.Table == own).IsOwnAsync(Guid.TryParse(http.GetRouteValue("id")?.ToString(), out var mine) ? mine : null, [.. call.Arguments], cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            answers ??= new PlainAnswers();
            answers._tables.Add(table);
            var resource = http.RequestServices.GetRequiredService<ResourceCatalog>().Find(table.Table);
            IReadOnlySet<string> closed;
            if (resource is null)
            {
                closed = keys.ToHashSet(StringComparer.Ordinal);
            }
            else if (page.Record == table.Table && resource.ReadAccess is { } read && Guid.TryParse(http.GetRouteValue("id")?.ToString(), out var id))
            {
                var record = await read(http.RequestServices, id, cancellationToken).ConfigureAwait(false);
                closed = keys.Where(k => record?.Shows(k) != true).ToHashSet(StringComparer.Ordinal);
                (answers._record, answers._recordTable) = (id, table.Table);
            }
            else if (table.ReadWith is var (scope, permissions))
            {
                closed = await http.RequestServices.GetRequiredService<IFieldAccess>()
                    .ClosedAsync(resource.Fields, resource.IsScoped, http.RequestServices.GetRequiredService<IPermissionChecker>(), scope, permissions, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                closed = await http.RequestServices.GetRequiredService<IFieldAccess>().ClosedAsync(resource.Fields, resource.IsScoped, null, cancellationToken).ConfigureAwait(false);
            }

            foreach (var key in keys)
            {
                if (closed.Contains(key))
                {
                    answers._names.UnionWith(table.NamesOf(key));
                }
                else
                {
                    (answers._open.TryGetValue(table.Table, out var open) ? open : answers._open[table.Table] = []).Add(key);
                }
            }

            if (keys.Where(k => closed.Contains(k) && !table.WorkedOut.Contains(k, StringComparer.Ordinal)).ToList() is { Count: > 0 } typed)
            {
                answers.NotTyped[table.Table] = typed;
            }
        }

        return answers;
    }

    /// <summary>The answer without what the caller may not read. A file cannot be cut, so it is refused; the services whose files leave the values out themselves name the columns as asked.</summary>
    public async Task<object?> ApplyAsync(HttpContext http, object? answer)
    {
        if (answer is IFileHttpResult or ContentHttpResult or Utf8ContentHttpResult)
        {
            return _names.Count > 0 ? NotShown() : answer;
        }

        var value = answer is IValueHttpResult held ? held.Value : answer is IResult ? null : answer;
        if (value is null or string)
        {
            return answer;
        }

        var options = http.RequestServices.GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;
        if (value is ProblemDetails problem)
        {
            foreach (var (key, facts) in problem.Extensions.Where(e => _names.Count > 0 && e.Value is not null).ToList())
            {
                if (_names.Contains(key))
                {
                    problem.Extensions.Remove(key);
                }
                else
                {
                    var node = JsonSerializer.SerializeToNode(facts, facts!.GetType(), options);
                    Cut(node, _names);
                    problem.Extensions[key] = node;
                }
            }

            return answer;
        }

        var body = JsonSerializer.SerializeToNode(value, value.GetType(), options);
        await LogAsync(http, body).ConfigureAwait(false);
        if (_names.Count == 0)
        {
            return answer;
        }

        Cut(body, _names);
        return Results.Json(body, options, statusCode: (answer as IStatusCodeHttpResult)?.StatusCode);
    }

    public static IResult NotShown() => Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "errors.access.forbidden");

    /// <summary>
    /// Takes the names out at every depth. A list of records stays, each of them cut; an object or a list of plain values under such a name is left empty, so whoever reads the answer still finds its shape;
    /// a plain value goes, as a field the field rules hide does.
    /// </summary>
    internal static void Cut(JsonNode? node, IReadOnlySet<string> names)
    {
        switch (node)
        {
            case JsonArray list:
                foreach (var item in list)
                {
                    Cut(item, names);
                }

                break;
            case JsonObject record:
                foreach (var (name, value) in record.ToList())
                {
                    if (!names.Contains(name) || value is null || (value is JsonArray { Count: > 0 } rows && rows.All(r => r is JsonObject)))
                    {
                        Cut(value, names);
                    }
                    else if (value is JsonObject or JsonArray)
                    {
                        record[name] = value is JsonObject ? new JsonObject() : new JsonArray();
                    }
                    else
                    {
                        record.Remove(name);
                    }
                }

                break;
        }
    }

    /// <summary>Showing a classed value is logged, as everywhere (FR-KRN-AUD-03): one row for each table.</summary>
    private async Task LogAsync(HttpContext http, JsonNode? body)
    {
        foreach (var (table, keys) in _open)
        {
            var entry = _tables.First(t => t.Table == table);
            var shown = keys.Select(k => (Key: k, Rows: entry.NamesOf(k).Max(n => Count(body, n)))).Where(k => k.Rows > 0).ToList();
            if (shown.Count > 0)
            {
                await http.RequestServices.GetRequiredService<ISensitiveAccessLog>()
                    .RecordAsync(table, table == _recordTable ? _record : null, [.. shown.Select(k => k.Key)], "view", shown.Max(k => k.Rows), http.RequestAborted).ConfigureAwait(false);
            }
        }
    }

    private static int Count(JsonNode? node, string name) => node switch
    {
        JsonArray list => list.Sum(i => Count(i, name)),
        JsonObject record => record.Sum(p => (p.Key == name && p.Value is not null and not JsonArray ? 1 : 0) + Count(p.Value, name)),
        _ => 0,
    };
}
