using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Compliance;

/// <summary>Make a return: the return template, the locked runs it is made from, the label of its period, the compliance task it is for (optional) and, for a regeneration, why.</summary>
public sealed record ReturnGenerateRequest(Guid? TemplateId, IReadOnlyList<Guid>? PayRunIds, string? PeriodLabel, Guid? ComplianceTaskId, string? Reason);

/// <summary>The filters of the returns list.</summary>
public sealed record ReturnListQuery(Guid? CompanyId, string? ReturnCode, string? PeriodLabel, bool IncludeSuperseded, int Limit, int Offset);

/// <summary>Make the annual tax certificates of a tax year for a company (everyone with results), or for one employment; <c>Regenerate</c> makes a new version of those already made.</summary>
public sealed record CertificateGenerateRequest(Guid? CompanyId, int? TaxYear, Guid? EmploymentId, Guid? TemplateId, bool Regenerate, string? Reason);

/// <summary>The filters of the certificates list.</summary>
public sealed record CertificateListQuery(Guid? CompanyId, int? TaxYear, Guid? EmploymentId, bool IncludeSuperseded, int Limit, int Offset);

/// <summary>A stored return or certificate file answered to the caller.</summary>
public sealed record ReturnFile(string FileName, string ContentType, byte[] Content);

/// <summary>Returns over locked pay runs, from return templates (slice S1.46b Build item 5; FR-HRM-CPL-02, FR-XM-05).</summary>
public interface IReturnService
{
    Task<PeopleResult> GenerateAsync(ReturnGenerateRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> ListAsync(ReturnListQuery query, CancellationToken cancellationToken);

    Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> FileAsync(Guid id, CancellationToken cancellationToken);
}

/// <summary>Annual tax statements and certificates per tax year (slice S1.46b Build item 6; FR-HRM-CPL-05): HR generates for all with a job, an employee reads only their own.</summary>
public interface ITaxCertificateService
{
    Task<PeopleResult> GenerateAsync(CertificateGenerateRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> ListAsync(CertificateListQuery query, CancellationToken cancellationToken);

    /// <summary>The caller's own current certificates, newest tax year first.</summary>
    Task<PeopleResult> MineAsync(CancellationToken cancellationToken);

    Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> FileAsync(Guid id, CancellationToken cancellationToken);
}
