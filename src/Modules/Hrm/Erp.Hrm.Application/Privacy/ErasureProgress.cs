using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Kernel.Contracts.Privacy;

namespace Erp.Hrm.Application.Privacy;

/// <summary>
/// What an erasure has done so far, kept on the request step by step (S1.93, R-2847; GHR-05). An erasure that stops halfway is completed again later; the second run finds nothing left where the first one was, so
/// the record of the whole is the sum of both. A step that began and did not end is named: its number may be too low, because a part of it may have been done.
/// </summary>
public sealed class ErasureProgress
{
    private readonly Dictionary<Guid, Dictionary<string, (int Deleted, int Anonymised)>> _done = [];
    private readonly Dictionary<Guid, SortedSet<string>> _interrupted = [];
    private (Guid Person, string Category)? _running;

    /// <summary>The progress stored on a request that is not completed yet; nothing for a first run.</summary>
    public static ErasureProgress Read(JsonDocument? stored)
    {
        var progress = new ErasureProgress();
        if (stored is null || !stored.RootElement.TryGetProperty("progress", out var people))
        {
            return progress;
        }

        foreach (var person in people.EnumerateArray())
        {
            var id = person.GetProperty("personId").GetGuid();
            foreach (var step in person.GetProperty("done").Deserialize<List<PersonalDataErased>>(JsonSerializerOptions.Web)!)
            {
                progress.Add(id, step);
            }

            foreach (var category in person.GetProperty("interrupted").EnumerateArray())
            {
                progress.Interrupt(id, category.GetString()!);
            }

            if (person.TryGetProperty("running", out var running) && running.GetString() is { } unfinished)
            {
                progress.Interrupt(id, unfinished);
            }
        }

        return progress;
    }

    public void Start(Guid person, string category) => _running = (person, category);

    public void Finish(Guid person, PersonalDataErased step)
    {
        ArgumentNullException.ThrowIfNull(step);
        Add(person, step);
        _running = null;
    }

    /// <summary>What every run together did for the person, in the order the steps were first made.</summary>
    public IReadOnlyList<PersonalDataErased> DoneFor(Guid person) =>
        [.. _done.GetValueOrDefault(person, []).Select(d => new PersonalDataErased(d.Key, d.Value.Deleted, d.Value.Anonymised))];

    public IReadOnlyList<string> InterruptedFor(Guid person) => [.. _interrupted.GetValueOrDefault(person, [])];

    public JsonObject ToJson()
    {
        var people = _done.Keys.Union(_interrupted.Keys).Union(_running is { } r ? [r.Person] : []);
        return new JsonObject
        {
            ["progress"] = new JsonArray([.. people.Select(p => (JsonNode)new JsonObject
            {
                ["personId"] = p,
                ["done"] = JsonSerializer.SerializeToNode(DoneFor(p), JsonSerializerOptions.Web),
                ["interrupted"] = JsonSerializer.SerializeToNode(InterruptedFor(p), JsonSerializerOptions.Web),
                ["running"] = _running is { } now && now.Person == p ? now.Category : null,
            })]),
        };
    }

    private void Interrupt(Guid person, string category)
    {
        if (!_interrupted.TryGetValue(person, out var steps))
        {
            _interrupted[person] = steps = new SortedSet<string>(StringComparer.Ordinal);
        }

        steps.Add(category);
    }

    private void Add(Guid person, PersonalDataErased step)
    {
        if (!_done.TryGetValue(person, out var steps))
        {
            _done[person] = steps = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
        }

        var before = steps.GetValueOrDefault(step.Category);
        steps[step.Category] = (before.Deleted + step.Deleted, before.Anonymised + step.Anonymised);
    }
}
