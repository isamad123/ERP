using Erp.BuildingBlocks.Application.Security;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Infrastructure.Access;

namespace Erp.UnitTests.Access;

/// <summary>R-3190 (FR-HRM-MSEC-09, MOB-81, FR-ADM-SEC-05): which fields a request may not show because the customer made them pay and the phone has not passed the check.</summary>
public sealed class PhoneFieldClosureUnitTests
{
    private sealed class Gate(bool allowed) : IDeviceSessionGate
    {
        public int Asked { get; private set; }

        public Task<DeviceGateResult> CheckAsync(string functionCode, CancellationToken cancellationToken)
        {
            Assert.Equal(MobileCodes.PayFunction, functionCode);
            Asked++;
            return Task.FromResult(allowed ? DeviceGateResult.Yes : new DeviceGateResult(false, MobileCodes.ErrorStepUpRequired));
        }
    }

    private static readonly FieldClassOverlay Classes = new(new Dictionary<(string Resource, string Key), string>
    {
        [("hrm.a", "fte")] = "salary", [("hrm.a", "note")] = "personal", [("hrm.a", "custom.allowance")] = "salary", [("hrm.b", "title")] = "restricted",
    });

    [Fact]
    public async Task FR_ADM_SEC_05_MOB_81_R3190_only_what_the_customer_made_pay_is_closed_and_the_gate_is_asked_once_and_only_for_such_a_table()
    {
        var before = FieldClassOverlay.Current;
        try
        {
            var gate = new Gate(allowed: false);
            var phone = new PhoneFieldClosure(gate);
            FieldClassOverlay.Current = null;
            Assert.Empty(await phone.ClosedAsync("hrm.a", TestContext.Current.CancellationToken));

            FieldClassOverlay.Current = Classes;
            Assert.Empty(await phone.ClosedAsync("hrm.b", TestContext.Current.CancellationToken));
            Assert.Empty(await phone.ClosedAsync("hrm.other", TestContext.Current.CancellationToken));
            Assert.Equal((0, false), (gate.Asked, phone.Closed));

            for (var i = 0; i < 2; i++)
            {
                Assert.Equal(["custom.allowance", "fte"], (await phone.ClosedAsync("hrm.a", TestContext.Current.CancellationToken)).Order(StringComparer.Ordinal));
            }

            Assert.Equal((1, true), (gate.Asked, phone.Closed));
        }
        finally
        {
            FieldClassOverlay.Current = before;
        }
    }

    [Fact]
    public async Task MOB_81_R3190_a_browser_a_checked_phone_and_a_host_without_phones_close_nothing()
    {
        var before = FieldClassOverlay.Current;
        try
        {
            FieldClassOverlay.Current = Classes;
            foreach (var phone in new[] { new PhoneFieldClosure(new Gate(allowed: true)), new PhoneFieldClosure() })
            {
                Assert.Empty(await phone.ClosedAsync("hrm.a", TestContext.Current.CancellationToken));
                Assert.False(phone.Closed);
            }
        }
        finally
        {
            FieldClassOverlay.Current = before;
        }
    }
}
