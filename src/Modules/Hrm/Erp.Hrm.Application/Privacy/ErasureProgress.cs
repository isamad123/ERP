using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Kernel.Contracts.Privacy;

namespace Erp.Hrm.Application.Privacy;

/// <summary>
/// What an erasure has done so far, kept on the request person by person (S1.93, R-2847, R-2858; GHR-05): <c>{"progress": {"&lt;person&gt;": {done, interrupted, running}}}</c>. An erasure that stops halfway is
/// completed again later; the second run finds nothing left where the first one was, so the record of the whole is the sum of both. Before a person's first step every step that is about to come is kept as
/// <c>running</c>: when the process is lost in between, each of them is named as interrupted (its number may be too low), and none that was done is missing.
/// </summary>
public sealed class ErasureProgress
{
    private readonly Dictionary<Guid, Person> _people = [];

    private sealed class Person
    {
        public Dictionary<string, (int Deleted, int Anonymised)> Done { get; } = new(StringComparer.Ordinal);

        public SortedSet<string> Interrupted { get; } = new(StringComparer.Ordinal);

        public List<string> Running { get; set; } = [];

        public string? Current { get; set; }
    }

    /// <summary>The progress stored on a request that is not completed yet; nothing for a first run.</summary>
    public static ErasureProgress Read(JsonDocument? stored)
    {
        var progress = new ErasureProgress();
        if (stored is null || !stored.RootElement.TryGetProperty("progress", out var people))
        {
            return progress;
        }

        foreach (var entry in people.EnumerateObject())
        {
            var person = progress.Of(Guid.Parse(entry.Name));
            foreach (var step in entry.Value.GetProperty("done").Deserialize<List<PersonalDataErased>>(JsonSerializerOptions.Web)!)
            {
                Add(person, step);
            }

            person.Interrupted.UnionWith(entry.Value.GetProperty("interrupted").EnumerateArray().Select(c => c.GetString()!));
            person.Interrupted.UnionWith(entry.Value.GetProperty("running").EnumerateArray().Select(c => c.GetString()!));
        }

        return progress;
    }

    /// <summary>The person is next, with these steps to come.</summary>
    public void Start(Guid person, IEnumerable<string> steps) => Of(person).Running = [.. steps];

    public void Begin(Guid person, string category) => Of(person).Current = category;

    public void Finish(Guid person, PersonalDataErased step)
    {
        ArgumentNullException.ThrowIfNull(step);
        var state = Of(person);
        Add(state, step);
        state.Running.Remove(step.Category);
        state.Current = null;
    }

    /// <summary>Every step of the person has ended.</summary>
    public void End(Guid person) => (Of(person).Running, Of(person).Current) = ([], null);

    /// <summary>A step failed: only that one was under way, the steps after it were not begun.</summary>
    public void Stop(Guid person)
    {
        var state = Of(person);
        state.Running = state.Current is { } current ? [current] : [];
    }

    /// <summary>What every run together did for the person, in the order the steps were first made.</summary>
    public IReadOnlyList<PersonalDataErased> DoneFor(Guid person) =>
        _people.TryGetValue(person, out var state) ? [.. state.Done.Select(d => new PersonalDataErased(d.Key, d.Value.Deleted, d.Value.Anonymised))] : [];

    public IReadOnlyList<string> InterruptedFor(Guid person) => _people.TryGetValue(person, out var state) ? [.. state.Interrupted] : [];

    /// <summary>The result of a person for the record of the whole: what was done and, when there was one, the step that was interrupted.</summary>
    public JsonObject ResultFor(Guid person)
    {
        var result = new JsonObject { ["personId"] = person, ["done"] = JsonSerializer.SerializeToNode(DoneFor(person), JsonSerializerOptions.Web) };
        if (InterruptedFor(person) is { Count: > 0 } interrupted)
        {
            result["interrupted"] = JsonSerializer.SerializeToNode(interrupted, JsonSerializerOptions.Web);
        }

        return result;
    }

    /// <summary>The entries of these people alone, as they are kept under <c>progress</c>: a save carries no other person's steps.</summary>
    public JsonObject Entries(IEnumerable<Guid> people)
    {
        ArgumentNullException.ThrowIfNull(people);
        return new JsonObject(people.Where(_people.ContainsKey).Distinct().Select(p => KeyValuePair.Create(p.ToString(), (JsonNode?)new JsonObject
        {
            ["done"] = JsonSerializer.SerializeToNode(DoneFor(p), JsonSerializerOptions.Web),
            ["interrupted"] = JsonSerializer.SerializeToNode(InterruptedFor(p), JsonSerializerOptions.Web),
            ["running"] = JsonSerializer.SerializeToNode(_people[p].Running, JsonSerializerOptions.Web),
        })));
    }

    private Person Of(Guid id)
    {
        if (!_people.TryGetValue(id, out var state))
        {
            _people[id] = state = new Person();
        }

        return state;
    }

    private static void Add(Person person, PersonalDataErased step)
    {
        var before = person.Done.GetValueOrDefault(step.Category);
        person.Done[step.Category] = (before.Deleted + step.Deleted, before.Anonymised + step.Anonymised);
    }
}
