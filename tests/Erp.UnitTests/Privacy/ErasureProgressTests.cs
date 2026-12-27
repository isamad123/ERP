using System.Text.Json;
using Erp.Hrm.Application.Privacy;
using Erp.Kernel.Contracts.Privacy;

namespace Erp.UnitTests.Privacy;

/// <summary>S1.93 (R-2847; GHR-05): what several runs of one erasure did is added up, and a step that did not end is named.</summary>
public sealed class ErasureProgressTests
{
    [Fact]
    public void GHR_05_R_2847_three_runs_of_one_erasure_add_up_and_an_interrupted_step_stays_named()
    {
        var (one, two) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        ErasureProgress Again(ErasureProgress p) => ErasureProgress.Read(JsonDocument.Parse(p.ToJson().ToJsonString()));

        var first = ErasureProgress.Read(null);
        first.Start(one, "contact");
        first.Finish(one, new PersonalDataErased("contact", 3, 0));
        first.Start(one, "documents"); // some files are destroyed, then it stops

        var second = Again(first);
        second.Start(one, "documents");
        second.Finish(one, new PersonalDataErased("documents", 2, 0));
        second.Start(two, "contact");

        var third = Again(second);
        third.Start(one, "documents");
        third.Finish(one, new PersonalDataErased("documents", 1, 1));
        third.Finish(two, new PersonalDataErased("contact", 0, 0));

        Assert.Equal([new PersonalDataErased("contact", 3, 0), new PersonalDataErased("documents", 3, 1)], third.DoneFor(one));
        Assert.Equal(["documents"], third.InterruptedFor(one));
        Assert.Equal([new PersonalDataErased("contact", 0, 0)], third.DoneFor(two));
        Assert.Equal(["contact"], third.InterruptedFor(two));
        Assert.Empty(third.DoneFor(Guid.CreateVersion7()));

        Assert.Empty(ErasureProgress.Read(JsonDocument.Parse("""{"subjects": []}""")).DoneFor(one)); // the outcome of a completed request is no progress
    }
}
