namespace Erp.Kernel.Application.Identity;

/// <summary>What a leaver's sign-in may do now.</summary>
public enum LeaverRequest
{
    /// <summary>Not a leaver's sign-in: the account is as it was.</summary>
    None,

    /// <summary>Only what is open to leavers.</summary>
    Limited,

    /// <summary>Over: its last day has passed, or HR or an administrator ended it.</summary>
    Ended,
}

/// <summary>Whether a signed-in person is one who left and has the limited sign-in (gap part G24, R-3861); asked at every request, on every host.</summary>
public interface ILeaverRequestChecker
{
    /// <summary>What every address not marked for leavers answers them.</summary>
    const string Closed = "errors.user.leaver_closed";

    /// <summary>What the app on a phone answers at their sign-in: the limited sign-in is for a browser (R-3862).</summary>
    const string BrowserOnly = "errors.user.leaver_browser_only";

    Task<LeaverRequest> CheckAsync(Guid userId, CancellationToken cancellationToken);
}
