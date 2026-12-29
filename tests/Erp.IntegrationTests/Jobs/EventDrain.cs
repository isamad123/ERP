using Erp.Kernel.Infrastructure.Jobs;

namespace Erp.IntegrationTests.Jobs;

/// <summary>Delivers everything that waits for a customer. A pass takes at most a hundred events of a schema, and the other tests of a shared customer leave theirs in front: a fixed number of passes is a guess (R-3220).</summary>
internal static class EventDrain
{
    private const int MostPasses = 300;

    public static async Task DrainAsync(this EventDispatcher dispatcher, string code, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        for (var pass = 0; pass < MostPasses; pass++)
        {
            if ((await dispatcher.DispatchOnceAsync(code, ct)).All(o => o.Delivered + o.Failed == 0))
            {
                return;
            }
        }

        Assert.Fail($"events of {code} still wait after {MostPasses} passes");
    }
}
