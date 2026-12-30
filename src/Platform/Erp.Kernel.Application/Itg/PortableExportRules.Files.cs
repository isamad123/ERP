namespace Erp.Kernel.Application.Itg;

/// <summary>
/// Whose attached files a copy of all data may hold (slice G19, R-3370): the kind of record a file belongs to is on this list or the file stays out, and for a kind that may leave, the record itself is
/// asked file by file whether the person who asked for the copy may read it, as at a download. A new owner type fails a test until somebody decides here.
/// </summary>
public static partial class PortableExportRules
{
    /// <summary>Files the product made from the data of the copy, or read into it.</summary>
    public const string Derived = "derived";

    /// <summary>No record of the product answers for this file any more, so nobody can say who may read it.</summary>
    public const string NoOwner = "no_owner";

    /// <summary>The content is not in the file store any more, or could not be read.</summary>
    public const string Missing = "missing";

    /// <summary>The content no longer has the checksum it was stored with.</summary>
    public const string Damaged = "damaged";

    /// <summary>Not checked for viruses yet, or found infected: no download gives it either.</summary>
    public const string NotClean = "not_clean";

    private static readonly HashSet<string> FilesLeave = new(StringComparer.Ordinal)
    {
        "org.companies", "cfg.branding", "wf.workflow_tasks",
        "hrm.employee_documents", "hrm.employee_letters", "hrm.person_photos", "hrm.policy_publications", "hrm.checklist_items", "hrm.learning_uploads", "hrm.goals",
        "hrm.leave_requests", "hrm.regularization_requests", "hrm.duty_requests", "hrm.attendance_exceptions", "hrm.tasks", "hrm.expense_claims", "hrm.benefit_claims",
        "hrm.pay_results", "hrm.payment_batches", "hrm.parallel_runs", "hrm.statutory_returns", "hrm.compliance_tasks", "hrm.company_contributions",
        "hrm.tax_declarations", "hrm.tax_elections", "hrm.previous_employer_income", "hrm.applications", "hrm.assessments", "hrm.reference_checks",
        "hrm.change_requests", "hrm.service_requests", "hrm.helpdesk_tickets", // G14: the record is asked, as at a download
    };

    private static readonly Dictionary<string, string> FilesStay = new(StringComparer.Ordinal)
    {
        ["hrm.cases"] = Confidential, ["hrm.case_notes"] = Confidential, ["hrm.case_exports"] = Confidential,
        ["hrm.privacy_requests"] = Confidential, // one person's own copy of their data, for that person only
        ["hrm.id_cards"] = Security, // the print carries the check code of the card
        ["itg.export_jobs"] = Derived, ["itg.journal_exports"] = Derived, ["itg.import_batches"] = Derived, ["itg.file_exchange_runs"] = Derived, ["doc.print_jobs"] = Derived,
        ["itg.portable_exports"] = Machinery, ["aud.archives"] = Machinery,
    };

    /// <summary>Kinds of files that are in nobody's copy, with the reason: stated in every copy, whether there are such files or not.</summary>
    public static IReadOnlyDictionary<string, string> FileOwnersOut => FilesStay;

    /// <summary>Kinds of files that may leave with whoever may read them at their record.</summary>
    public static IReadOnlySet<string> FileOwnersIn => FilesLeave;

    /// <summary>The reason files of this kind of record stay out of every copy, or null when their record is asked.</summary>
    public static string? FileOmitted(string ownerType) => FilesLeave.Contains(ownerType) ? null : FilesStay.GetValueOrDefault(ownerType, Unreviewed);

    /// <summary>Files of an approval step of a decision in an employee-relations case follow the case (server text, for the rows <c>f</c> of <c>doc.files</c>).</summary>
    public const string FileRowsKept = "not (f.owner_type = 'wf.workflow_tasks' and f.owner_id in (select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id where i.document_type = 'hrm.case_decision'))";

    /// <summary>Where the copy keeps this file: the record's kind and id as folders, the file's own id first so that two files of one name both fit, and a name every system can write.</summary>
    public static string FilePath(string ownerType, Guid ownerId, Guid fileId, string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        var dot = fileName.LastIndexOf('.');
        var (stem, extension) = dot > 0 && fileName.Length - dot <= 10 ? (fileName[..dot], fileName[(dot + 1)..]) : (fileName, string.Empty);
        static string Safe(string text, int most)
        {
            var kept = new string([.. text.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_')]).Trim('_');
            return kept.Length <= most ? kept : kept[..(char.IsHighSurrogate(kept[most - 1]) ? most - 1 : most)];
        }

        var name = Safe(stem, 60);
        var end = Safe(extension, 9);
        return $"files/{ownerType}/{ownerId:D}/{fileId:N}{(name.Length > 0 ? "-" + name : string.Empty)}{(end.Length > 0 ? "." + end : string.Empty)}";
    }
}
