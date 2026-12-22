using Erp.BuildingBlocks.Contracts.Security;

namespace Erp.Kernel.Contracts.Documents;

/// <summary>Permissions of document delivery and printing (FR-KRN-DOC-07, -09 to -11).</summary>
public static class PrintPermissions
{
    public const string Send = "doc.generated_documents.send";
    public const string PrintersRead = "doc.printers.read";
    public const string PrintersManage = "doc.printers.manage";
    public const string JobsRead = "doc.print_jobs.read";
    public const string JobsCreate = "doc.print_jobs.create";

    /// <summary>The scope of the API client an on-premise print agent signs in with. No person holds it.</summary>
    public const string Agent = "doc.print_jobs.agent";

    public static IReadOnlyList<PermissionDefinition> All { get; } =
    [
        new(Send, "doc", "permissions.doc.generated_documents.send", false),
        new(PrintersRead, "doc", "permissions.doc.printers.read", false),
        new(PrintersManage, "doc", "permissions.doc.printers.manage", false),
        new(JobsRead, "doc", "permissions.doc.print_jobs.read", false),
        new(JobsCreate, "doc", "permissions.doc.print_jobs.create", false),
        new(Agent, "doc", "permissions.doc.print_jobs.agent", false, IsApiClient: true),
    ];
}

public sealed record PrinterWrite(string? Code, string Name, string Kind, Guid? LocationId, IReadOnlyList<string>? Routes, Guid ApiClientId, bool IsActive = true, long? RowVersion = null);

public sealed record PrinterView(Guid Id, string Code, string Name, string Kind, Guid? LocationId, IReadOnlyList<string> Routes, Guid ApiClientId, bool IsActive, long RowVersion);

/// <summary>One document per record. Without a printer, the routes of the active printers decide (template code or record type, then the place).</summary>
public sealed record PrintRequest(Guid TemplateId, IReadOnlyList<Guid> OwnerIds, Guid? PrinterId = null, Guid? LocationId = null, int Copies = 1, bool Draft = false);

public sealed record ReprintRequest(string Reason, Guid? PrinterId = null, int Copies = 1);

public sealed record PrintJobView(Guid Id, Guid CompanyId, Guid PrinterId, string PrinterCode, Guid GeneratedDocumentId, string Status, int Copies, int Attempts,
    string? ErrorCode, Guid? ReprintOfId, string? ReprintReason, DateTimeOffset CreatedAt, DateTimeOffset? FinishedAt);

/// <summary>A job an agent has taken: the printer and how many copies; the content is read separately.</summary>
public sealed record AgentJob(Guid Id, string PrinterCode, string Kind, string ContentType, int Copies);

public sealed record AgentResult(bool Ok, string? ErrorCode = null);

public sealed record AgentContent(string FileName, string ContentType, byte[] Content);

public interface IPrintService
{
    Task<IReadOnlyList<PrinterView>> PrintersAsync(CancellationToken cancellationToken);

    Task<PrinterView> AddPrinterAsync(PrinterWrite write, CancellationToken cancellationToken);

    Task<PrinterView> ChangePrinterAsync(Guid id, PrinterWrite write, CancellationToken cancellationToken);

    Task<IReadOnlyList<PrintJobView>> JobsAsync(string? status, int offset, int limit, CancellationToken cancellationToken);

    Task<IReadOnlyList<PrintJobView>> PrintAsync(PrintRequest request, CancellationToken cancellationToken);

    Task<PrintJobView> ReprintAsync(Guid jobId, ReprintRequest request, CancellationToken cancellationToken);

    Task<AgentJob?> ClaimAsync(CancellationToken cancellationToken);

    Task<AgentContent> ContentAsync(Guid jobId, CancellationToken cancellationToken);

    Task ReportAsync(Guid jobId, AgentResult result, CancellationToken cancellationToken);
}

/// <summary>Sending and signing a generated document (FR-KRN-DOC-07).</summary>
public interface IDocumentDeliveries
{
    /// <summary>Tells the record's own people the document is there; answers how many were told.</summary>
    Task<int> SendAsync(Guid generatedDocumentId, CancellationToken cancellationToken);

    Task<GeneratedDocumentInfo> SignAsync(Guid generatedDocumentId, CancellationToken cancellationToken);
}
