namespace Erp.Hrm.Contracts.Privacy;

/// <summary>The permissions of the privacy tools (slice S1.53a; GHR-05, FR-HRM-PRV-04, PRV-10).</summary>
public static class PrivacyPermissions
{
    /// <summary>
    /// Register a person's access or erasure request inside the data scope, see what an erasure would do, prepare an approved export, cancel a waiting request.
    /// Sensitive (a person's whole record). The approval is a second person's (document types below; FR-XM-32).
    /// </summary>
    public const string Manage = "hrm.privacy_requests.manage";

    /// <summary>
    /// FR-HRM-EMP-19 (S1.73a, R-958): an employee asks for a copy of their own data. Never names another person; HR approves and completes it
    /// (a second person decides, FR-XM-32).
    /// </summary>
    public const string RequestOwn = "hrm.privacy_requests.request_own";

    /// <summary>Read privacy requests and retention runs (generated permission).</summary>
    public const string Read = "hrm.privacy_requests.read";

    /// <summary>The hand-written codes (declared in permissions.json; kept in step by a unit test).</summary>
    public static IReadOnlyList<string> HandWritten { get; } = [RequestOwn, Manage];
}

/// <summary>The approval routes of the privacy tools (CR-108): the document is the privacy request.</summary>
public static class PrivacyFlows
{
    /// <summary>The release of a person's data export (access request).</summary>
    public const string Access = "hrm.privacy_request";

    /// <summary>An erasure or anonymisation, asked for by a person or found due by a retention run.</summary>
    public const string Erasure = "hrm.erasure_approval";

    /// <summary>The job that applies approved erasures, finds what retention made due and destroys expired exports.</summary>
    public const string PurgeJob = "hrm.retention_purge";

    /// <summary>The vault document type of an export (system option list item of <c>hrm.document_types</c>).</summary>
    public const string ExportDocumentType = "privacy_export";
}
