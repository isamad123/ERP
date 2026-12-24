using Erp.Kernel.Application.Sync;
using Erp.Kernel.Contracts.Sync;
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
        var first = await lanes.EnterAsync("a", PhoneWriteKind.Command, Ct);
        var second = await lanes.EnterAsync("a", PhoneWriteKind.Command, Ct);
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Null(await lanes.EnterAsync("a", PhoneWriteKind.Command, Ct)); // both are taken
        Assert.NotNull(await lanes.EnterAsync("b", PhoneWriteKind.Command, Ct)); // another customer has lanes of its own

        first.Dispose();
        first.Dispose(); // given back once, however often it is disposed
        Assert.NotNull(await lanes.EnterAsync("a", PhoneWriteKind.Command, Ct));
        Assert.Null(await lanes.EnterAsync("a", PhoneWriteKind.Command, Ct));
    }

    [Fact]
    public async Task FR_HRM_API_07_S176c_a_waiting_write_goes_on_as_soon_as_a_lane_is_given_back()
    {
        var lanes = new PhoneWriteLanes(Options(4)); // one lane
        var held = await lanes.EnterAsync("a", PhoneWriteKind.Command, Ct);
        var waiting = lanes.EnterAsync("a", PhoneWriteKind.Command, Ct);
        Assert.False(waiting.IsCompleted);
        held!.Dispose();
        Assert.NotNull(await waiting);
    }

    /// <summary>Review S1.76c L4: writes that may take long (an upload's end waits for the virus scan) hold three of five lanes at most, so punches always have one left.</summary>
    [Fact]
    public async Task FR_HRM_API_07_S176c_long_writes_never_take_every_lane()
    {
        var lanes = new PhoneWriteLanes(Options(20), TimeSpan.Zero); // five lanes, no waiting
        var scans = new List<IDisposable?>();
        for (var i = 0; i < 3; i++)
        {
            scans.Add(await lanes.EnterAsync("a", PhoneWriteKind.Lengthy, Ct));
        }

        Assert.DoesNotContain(null, scans);
        Assert.Null(await lanes.EnterAsync("a", PhoneWriteKind.Lengthy, Ct));
        var punch = await lanes.EnterAsync("a", PhoneWriteKind.Command, Ct);
        Assert.NotNull(punch);
        Assert.NotNull(await lanes.EnterAsync("a", PhoneWriteKind.Command, Ct));
        Assert.Null(await lanes.EnterAsync("a", PhoneWriteKind.Command, Ct)); // all five are taken

        scans[0]!.Dispose(); // gives back the lane and its place among the long ones
        Assert.NotNull(await lanes.EnterAsync("a", PhoneWriteKind.Lengthy, Ct));
        punch.Dispose();
        Assert.Null(await lanes.EnterAsync("a", PhoneWriteKind.Lengthy, Ct)); // a lane is free, but not for a fourth long one
    }

    /// <summary>When a push run goes on (review S1.76c H1): not after a rate limit or an open breaker, and not when a group brought only temporary failures.</summary>
    [Fact]
    [Trait("Requirement", "FR-KRN-NTF-08")]
    public void FR_KRN_NTF_08_S176c_a_run_ends_when_the_provider_takes_no_more()
    {
        Assert.True(PushSendJob.Taking([PushDelivery.Delivered, PushDelivery.Delivered]));
        Assert.True(PushSendJob.Taking([PushDelivery.Retry, PushDelivery.Delivered])); // one message's own trouble
        Assert.True(PushSendJob.Taking([PushDelivery.Retry, PushDelivery.Unregistered])); // the provider answers about messages
        Assert.True(PushSendJob.Taking([null, null])); // tokens that ended: nothing was asked
        Assert.False(PushSendJob.Taking([PushDelivery.Retry, PushDelivery.Retry]));
        Assert.False(PushSendJob.Taking([PushDelivery.Retry, null]));
        Assert.False(PushSendJob.Taking([PushDelivery.Delivered, PushDelivery.Busy]));
    }
}
