namespace Erp.Hrm.Contracts.Compliance;

/// <summary>
/// Permissions of returns and tax certificates (slice S1.46b; FR-HRM-CPL-02, CPL-05). Reading the list of generated returns and certificates is the generated <c>hrm.statutory_returns.read</c>
/// (the rows are in the caller's data scope, a certificate's figures need the salary field class); the writes of the table are closed, so the generating actions are declared here. An employee reads
/// their own certificates with <c>hrm.pay_results.read</c>, as for payslips.
/// </summary>
public static class ReturnPermissions
{
    /// <summary>Make a return (one file over locked pay runs) from a return template.</summary>
    public const string Generate = "hrm.statutory_returns.generate";

    /// <summary>Make the annual tax certificates of a tax year, for everyone or one employee.</summary>
    public const string CertificateGenerate = "hrm.pay.tax_certificate.generate";

    /// <summary>Read other people's tax certificates (within the data scope and the salary class).</summary>
    public const string CertificateReadAll = "hrm.pay.tax_certificate.read_all";

    /// <summary>An employee's own certificates (the same right as one's own payslips).</summary>
    public const string OwnRead = "hrm.pay_results.read";

    public const string Read = "hrm.statutory_returns.read";

    /// <summary>Every code declared in permissions.json for returns (kept in step by a unit test).</summary>
    public static IReadOnlyList<string> HandWritten { get; } = [Generate, CertificateGenerate, CertificateReadAll];
}

/// <summary>Owner type, job and template kinds of returns and certificates (slice S1.46b).</summary>
public static class ReturnEvents
{
    /// <summary>The owner type of a return's or certificate's files and generated documents (the table name).</summary>
    public const string OwnerType = "hrm.statutory_returns";

    public const string CertificateJob = "hrm.tax_certificates_generate";

    /// <summary>The kernel template kind of a return's document template (CR-102 named a new kind; the existing <c>report</c> kind serves, no kernel enum changes).</summary>
    public const string ReturnTemplateKind = "report";

    /// <summary>The kernel template kind of a certificate's document template.</summary>
    public const string CertificateTemplateKind = "certificate";

    public const string Return = "return";
    public const string Certificate = "certificate";
}
