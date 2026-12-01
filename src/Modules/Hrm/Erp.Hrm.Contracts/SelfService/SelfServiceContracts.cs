namespace Erp.Hrm.Contracts.SelfService;

/// <summary>Permissions of the portal's hand-written actions (the generated writes of both request tables are closed).</summary>
public static class SelfServicePermissions
{
    public const string ChangeCreate = "hrm.change_requests.create";
    public const string ServiceCreate = "hrm.service_requests.create";
    public const string ServiceCancel = "hrm.service_requests.cancel";

    /// <summary>HR works the queue of requests that are not letters: takes one up, fulfils or rejects it.</summary>
    public const string ServiceHandle = "hrm.service_requests.handle";

    public static IReadOnlyList<string> HandWritten { get; } = [ChangeCreate, ServiceCreate, ServiceCancel, ServiceHandle];
}
