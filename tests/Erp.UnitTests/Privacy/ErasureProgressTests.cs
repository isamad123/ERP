using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Hrm.Application.Privacy;
using Erp.Kernel.Contracts.Privacy;

namespace Erp.UnitTests.Privacy;

/// <summary>S1.93 (R-2847; GHR-05): what several runs of one erasure did is added up, and a step that did not end is named.</summary>
public sealed class ErasureProgressTests
{
    private static readonly string[] Steps = ["contact", "documents"];

    private static ErasureProgress Again(ErasureProgress p, params Guid[] people) =>
        ErasureProgress.Read(JsonDocument.Parse(new JsonObject { ["progress"] = p.Entries(people) }.ToJsonString()));

    [Fact]
    public void GHR_05_R_2847_three_runs_of_one_erasure_add_up_and_an_interrupted_step_stays_named()
    {
        var (one, two) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var first = ErasureProgress.Read(null);
        first.Start(one, Steps);
        first.Begin(one, "contact");
        first.Finish(one, new PersonalDataErased("contact", 3, 0));
        first.Begin(one, "documents"); // some files are destroyed, then it fails
        first.Stop(one);

        var second = Again(first, one);
        Assert.Equal(["documents"], second.InterruptedFor(one));
        second.Start(one, ["documents"]);
        second.Begin(one, "documents");
        second.Finish(one, new PersonalDataErased("documents", 2, 0));
        second.End(one);
        second.Start(two, ["contact"]);
        second.Begin(two, "contact");
        second.Stop(two);

        var third = Again(second, one, two);
        third.Start(one, ["documents"]);
        third.Finish(one, new PersonalDataErased("documents", 1, 1));
        third.Finish(two, new PersonalDataErased("contact", 0, 0));

        Assert.Equal([new PersonalDataErased("contact", 3, 0), new PersonalDataErased("documents", 3, 1)], third.DoneFor(one));
        Assert.Equal(["documents"], third.InterruptedFor(one));
        Assert.Equal([new PersonalDataErased("contact", 0, 0)], third.DoneFor(two));
        Assert.Equal(["contact"], third.InterruptedFor(two));
        Assert.Empty(third.DoneFor(Guid.CreateVersion7()));

        Assert.Empty(ErasureProgress.Read(JsonDocument.Parse("""{"subjects": []}""")).DoneFor(one)); // the outcome of a completed request is no progress
    }

    [Fact]
    public void GHR_05_R_2887_a_process_that_is_lost_leaves_every_announced_step_named_and_an_entry_holds_one_person_only()
    {
        var (one, two) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var lost = ErasureProgress.Read(null);
        lost.Start(one, Steps);
        lost.End(one);
        lost.Start(two, Steps); // saved here; the steps that follow are never reported
        var saved = lost.Entries([two]);
        Assert.Equal([two.ToString()], saved.Select(e => e.Key));

        var again = Again(lost, two);
        Assert.Equal(Steps, again.InterruptedFor(two));
        Assert.Empty(again.InterruptedFor(one));

        // The result names them too when the second run finds nothing left to do, or nobody (R-2888).
        Assert.Equal(Steps, again.ResultFor(two)["interrupted"]!.AsArray().Select(c => c!.GetValue<string>()));
        Assert.False(again.ResultFor(one).ContainsKey("interrupted"));
    }
}
