using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.Sync;

namespace Erp.UnitTests.Sync;

/// <summary>The lanes of phone writes (slice S1.76c, R-1812; FR-HRM-API-07, NFR-10): how many run at once, who waits, and that one customer's phones never hold up another's.</summary>
[Trait("Requirement", "FR-HRM-API-07")]
public sealed class PhoneWriteLanesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ControlPlaneOptions Options(int pool) => new() { ConnectionString = "Host=unused", MaxPoolSizePerTenant = pool };

    [Theory]
    [InlineData(20, 5)]
    [InlineData(40, 10)]
    [InlineData(3, 1)]
    [InlineData(1, 1)]
    public void FR_HRM_API_07_S176c_a_quarter_of_the_pool_and_never_none(int pool, int lanes) => Assert.Equal(lanes, PhoneWriteLanes.LanesFor(pool));

    [Fact]
    public async Task FR_HRM_API_07_S176c_a_write_waits_for_a_free_lane_of_its_own_customer_and_is_told_to_come_back_when_none_comes_free()
    {
        var lanes = new PhoneWriteLanes(Options(8), TimeSpan.Zero); // two lanes, no waiting
        var first = await lanes.EnterAsync("a", Ct);
        var second = await lanes.EnterAsync("a", Ct);
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Null(await lanes.EnterAsync("a", Ct)); // both are taken
        Assert.NotNull(await lanes.EnterAsync("b", Ct)); // another customer has lanes of its own

        first.Dispose();
        first.Dispose(); // given back once, however often it is disposed
        Assert.NotNull(await lanes.EnterAsync("a", Ct));
        Assert.Null(await lanes.EnterAsync("a", Ct));
    }

    [Fact]
    public async Task FR_HRM_API_07_S176c_a_waiting_write_goes_on_as_soon_as_a_lane_is_given_back()
    {
        var lanes = new PhoneWriteLanes(Options(4)); // one lane
        var held = await lanes.EnterAsync("a", Ct);
        var waiting = lanes.EnterAsync("a", Ct);
        Assert.False(waiting.IsCompleted);
        held!.Dispose();
        Assert.NotNull(await waiting);
    }
}
