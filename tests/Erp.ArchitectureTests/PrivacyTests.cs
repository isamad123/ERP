using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Erp.ArchitectureTests.Rules;
using Erp.CodeGen.Design;
using Erp.Kernel.Application.Itg;
using Erp.Kernel.Contracts.Privacy;

namespace Erp.ArchitectureTests;

/// <summary>
/// Slice S1.53a Build items 1 and 5 (rulings Q1 and Q2; GHR-05, GHR-02, GHR-14): every module that keeps data about people registers one personal data source that covers every
/// table locating a person; every encrypted, personal, restricted and salary column is listed with how it is protected (the inventory <c>docs/security/data-classification.md</c>
/// is written from the data design and must match it); a column whose name says it holds personal data must carry a field class or a reviewed reason; no table holds a person's
/// location in release 1.0.
/// </summary>
public sealed partial class PrivacyTests
{
    private const string InventoryFile = "docs/security/data-classification.md";

    private static readonly Lazy<DesignModel> Design = new(() => LoadDesign(Path.Combine(RepositoryLayout.Root, "docs", "data-design")));

    /// <summary>The privacy pages and the summary of a copy name each kind of data and each reason it stays (S1.89b): a new one without its text would show its code to a person.</summary>
    [Theory]
    [InlineData("en")]
    [InlineData("ur")]
    public void FR_ADM_SEC_06_S189b_every_category_and_every_reason_it_is_kept_has_its_text(string language)
    {
        var file = Path.Combine(RepositoryLayout.Root, "src", "Modules", "Hrm", "Erp.Hrm.Contracts", "Privacy", "Localization", $"privacy.{language}.json");
        var texts = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(file))!;
        var categories = Sources().Values.SelectMany(c => c);
        var missing = categories.SelectMany(c => new[] { "privacy.category." + c.Code, c.KeepReason }).Where(k => k is not null && !texts.ContainsKey(k)).Distinct().ToList();
        Assert.True(missing.Count == 0, $"privacy.{language}.json has no text for: {string.Join(", ", missing)}");
    }

    /// <summary>
    /// Columns whose name looks personal but that carry no field class, each with the reviewed reason (GHR-02). A new column of this kind fails the test until it gets a
    /// class in the data design or a reason here.
    /// </summary>
    private static readonly Dictionary<string, string> ReviewedUnclassified = new(StringComparer.Ordinal)
    {
        ["hrm.persons.marital_status"] = "general personal data (GHR-02 class general): an option-list code shown on the profile",
        ["hrm.persons.photo_file_id"] = "a reference only; the photo is a file of the document store (encrypted with the customer's file key, sensitive downloads logged)",
        ["hrm.employee_letters.contains_salary"] = "a flag that the letter holds salary, not a value; salary letters need the salary class (FR-HRM-DOC-08)",
        ["hrm.attendance_events.ip_address"] = "network address of a punch request, kept as security evidence of the capture (GHR-13); not a device identifier (R-534)",
        ["hrm.leave_types.color_token"] = "a design token, not personal",
        ["iam.users.email"] = "general personal data: the sign-in address (unique, needed in plain text to sign in and to send links); anonymised by an erasure of the account",
        ["iam.user_credentials.password_hash"] = "a secret's one-way hash, never shown or exported",
        ["iam.user_credentials.password_changed_at"] = "a security date, not personal",
        ["iam.password_history.password_hash"] = "a secret's one-way hash, never shown or exported",
        ["iam.sessions.ip_address"] = "security log (sign-in evidence), kept append-only (R-534)",
        ["iam.sessions.user_agent"] = "security log (sign-in evidence), kept append-only (R-534)",
        ["iam.sessions.refresh_token_hash"] = "a secret's one-way hash, never shown or exported",
        ["iam.login_attempts.ip_address"] = "security log (sign-in evidence), kept append-only (R-534)",
        ["iam.one_time_tokens.token_hash"] = "a secret's one-way hash, never shown or exported",
        ["iam.trusted_devices.token_hash"] = "a secret's one-way hash, never shown or exported",
        ["ntf.push_tokens.token_hash"] = "a push token's one-way hash (S1.61b), never shown or exported; finds the same token on another phone",
        ["itg.webhook_endpoints.secret_ref"] = "a secret-store reference of a webhook's signing secret (S1.74b); the value is never in the database",
        ["itg.webhook_endpoints.secret_version"] = "the version number of a webhook's signing secret, not a value",
        ["iam.api_clients.secret_hash"] = "an integration's secret hash, not a person's",
        ["iam.api_clients.previous_secret_hash"] = "an integration's secret hash, not a person's",
        ["org.company_bank_accounts.salary_file_format"] = "a template code, not personal",
        ["org.locations.address"] = "a site's address, not a person's",
        ["org.locations.latitude"] = "a site's position, not a person's (GHR-14: no person's location is stored in 1.0)",
        ["org.locations.longitude"] = "a site's position, not a person's (GHR-14: no person's location is stored in 1.0)",
        ["ref.banks.iban_prefix"] = "a bank's code, not personal",
        ["aud.change_log.ip_address"] = "audit evidence of who changed what, append-only (spec 03 section 14.3)",
        ["doc.generated_documents.is_password_protected"] = "a flag, not a password",
        ["itg.connectors.last_health_at"] = "a connector's check time, not health data",
        ["hrm.payment_lines.account_title"] = "a payment record's snapshot of the account title paid, usually the employee's name (S1.40a); kept with the payment (FR-XM-05); the table has no person locator, so the change log cannot keep it under the person's key: risk for counsel R-606 (R-533 review M1)",
        ["iam.users.display_name"] = "the user's display name, usually the person's name; iam.users has no person locator, so the change log cannot keep it under the person's key: open question R-602 (R-533 review M1, L2)",
        ["org.company_bank_accounts.account_title"] = "a company's account title, not a person's",
        ["hrm.candidate_accounts.email_verified_at"] = "the time a candidate's address was proved by a code (S1.66a), not personal",
        ["hrm.tasks.custom"] = "a customer's own fields, by the custom-field rules",
        ["hrm.task_submissions.answers"] = "a task's checklist answers about the work done (S1.67a, R-998), not about the person; read only with the task's evidence permission (hrm.tasks.view_evidence) or by its assignee and reviewer",
        ["hrm.survey_responses.answers"] = "the answers of one anonymous survey sheet (S1.72c instalment 2, R-1550): the sheet holds no person, user, token or time of day, so the answers belong to nobody; shown only as results of at least the minimum group, free text only in the overall result and in alphabetical order",
    };

    /// <summary>
    /// Keyed hashes (blind indexes) that have no encrypted value beside them, each with the reviewed reason (S1.66a): a hash of a plain value that is stored classed in the
    /// same row (duplicate detection), or of a secret or an address that is never stored at all.
    /// </summary>
    private static readonly Dictionary<string, string> ReviewedLookupCodes = new(StringComparer.Ordinal)
    {
        ["hrm.candidates.email_hash"] = "keyed hash of the candidate's e-mail, which is stored in the same row classed personal (one candidate per address, R-691)",
        ["hrm.candidates.phone_hash"] = "keyed hash of the phone digits, the phone stored in the same row classed personal (duplicate flag, S1.66b)",
        ["hrm.candidate_verifications.email_hash"] = "keyed hash of the address a one-time code was sent to; the address itself is not stored with the code (S1.66a)",
        ["hrm.candidate_verifications.code_hash"] = "keyed hash of a one-time code, a secret never stored (S1.66a)",
        ["hrm.offers.token_hash"] = "keyed hash of a single-use offer link's random token, a secret never stored (S1.66c, R-1171)",
        ["hrm.kiosk_pins.start_code_hash"] = "keyed hash of a one-time start code HR hands out for the PIN of the shared check-in screen, a secret never stored (G21, R-3403)",
        ["hrm.public_rate_windows.key_hash"] = "keyed hash of a client address for the careers call limit; the address is never stored (S1.66a, R-692)",
        ["hrm.case_anonymous_reporters.code_hash"] = "keyed hash of an anonymous reporter's random follow-up code, a secret shown once and never stored (S1.72b, R-1292)",
    };

    /// <summary>Encrypted columns without a field class, each with the reviewed reason (they are secrets or a company's own values, or never shown by the generated API).</summary>
    private static readonly Dictionary<string, string> ReviewedUnclassedEncrypted = new(StringComparer.Ordinal)
    {
        ["hrm.survey_holds.answers"] = "the answers of one anonymous sheet waiting for its survey to close (S1.72c, R-1566, R-1570): sealed so a deleted or backed-up hold shows no answer without the key; no person, user, token or time of day",
        ["hrm.survey_holds.segment"] = "the one segment code of a held anonymous sheet (R-1570): sealed with the sheet",
        ["hrm.poll_holds.choices"] = "the choices of one anonymous vote waiting for its poll to close (R-1570): sealed; no voter",
        ["hrm.payment_lines.iban"] = "a payment record's snapshot of the account paid (S1.40a): never in a generated read, shown in full only through the access-logged reveal endpoint; kept with the payment (FR-XM-05)",
        ["hrm.payment_lines.account_number"] = "as hrm.payment_lines.iban",
        ["iam.mfa_devices.secret"] = "an authenticator secret, never shown or exported",
        ["org.company_registrations.value"] = "a company's registration number, not a person's",
        ["org.company_bank_accounts.account_number"] = "a company's account, not a person's",
        ["org.company_bank_accounts.iban"] = "a company's account, not a person's",
        ["cfg.form_drafts.data"] = "an unsaved form of the user, encrypted; deleted with the account by an erasure",
        ["ntf.outbound_messages.secret"] = "a one-time secret of an e-mail (sign-in link or code), never shown",
        ["ntf.push_tokens.token"] = "a push provider's token (S1.61b), sealed and read only by the push sender; never answered, logged, audited or exported",
        ["hrm.geo_fences.geometry"] = "a workplace boundary (S1.64a, R-791), not a person's position: sealed at rest, answered only to fence readers, never logged; the change log keeps the sealed value",
        ["hrm.tasks.assigned_point"] = "a task's workplace (S1.67a, R-791 pattern): where the work is to be done, not a person's position; sealed at rest, answered only to people who see the task, never logged",
        ["hrm.cases.summary"] = "what an employee-relations case is about (S1.72a, R-1202): sealed at rest under the customer's key and answered only to the case's declared members and designated auditors, every read access-logged (BR-14); no role reads a case, so a field class (which field security applies to role reads) would decide nothing; kept with the case (category cases, R-1200)",
        ["hrm.case_notes.body"] = "as hrm.cases.summary: a case note's text, also covered by the note's hash chain (S1.72a, R-1194, R-1202)",
        ["hrm.helpdesk_messages.body"] = "what an employee and HR wrote to each other on a helpdesk ticket (S1.72c, R-1451): sealed at rest under the customer's key and answered only to the requester and the agents of the ticket's queue (an internal note never to the requester), so no field class applies; kept with the ticket (category helpdesk)",
        ["hrm.helpdesk_ratings.comment"] = "the requester's own words on a satisfaction answer (S1.72c, R-1451): sealed under the customer's key and answered to the agents' managers in the helpdesk report only as a count, never as text",
        ["hrm.assets.serial"] = "the manufacturer's serial number of a company asset (S1.72d, R-1561): sealed at rest under the customer's key, read only with hrm.assets.read_value and every read logged; it identifies a thing, not a person",
        ["hrm.field_duty_assignments.area_point"] = "the centre of an area where field duty is allowed (S1.67a), a workplace, not a person's position; sealed at rest, never answered or logged",
    };

    [GeneratedRegex(@"(^|_)(cnic|nicop|passport|national_id|ntn|tax_no|iban|account_number|account_no|date_of_birth|birth|religion|blood|medical|disab|phone|mobile|email|address|marital|biometric|fingerprint|latitude|longitude|gps|geo|photo|ip_address|user_agent|union|caste|ethnic|sexual|health|identifier|registration_no|salary|password|secret|token|answers|rehire|first_name|middle_name|last_name|full_name|name_local|father_or_spouse_name|account_title|display_name|holder_name|payee_name)(_|$)")]
    private static partial Regex PersonalName();

    /// <summary>A person's position, or evidence of where they were (GHR-14).</summary>
    [GeneratedRegex(@"(^|_)(latitude|longitude|lat|lng|gps|geo|accuracy|geofence|location_evidence)(_|$)")]
    private static partial Regex LocationName();

    private static DesignModel LoadDesign(string folder) => DesignLoader.Load(folder, Path.Combine(RepositoryLayout.Root, "tools", "Erp.CodeGen"));

    private static IEnumerable<Table> TenantTables(DesignModel model) => model.DesignTables.Where(t => t.Database == DatabaseKind.Tenant);

    private static bool LocatesPerson(Table t) => t.ScopeLocators.ContainsKey("person") || t.ScopeLocators.ContainsKey("employment") || t.ScopeLocators.ContainsKey("user");

    /// <summary>The sources' categories by module (read from their static lists, so no database is needed).</summary>
    private static Dictionary<string, IReadOnlyList<PersonalDataCategory>> Sources()
    {
        var found = new Dictionary<string, IReadOnlyList<PersonalDataCategory>>(StringComparer.Ordinal);
        foreach (var assembly in new[] { typeof(Kernel.Infrastructure.Audit.KernelPersonalData).Assembly, typeof(Hrm.Infrastructure.Generated.HrmAuditCatalog).Assembly })
        {
            foreach (var type in assembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IPersonalDataSource).IsAssignableFrom(t)))
            {
                var module = assembly == typeof(Kernel.Infrastructure.Audit.KernelPersonalData).Assembly ? "kernel" : "hrm";
                Assert.False(found.ContainsKey(module), $"Module {module} registers more than one personal data source ({type.FullName}); ruling Q1 wants exactly one.");
                var list = type.GetProperty("CategoryList", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) as IReadOnlyList<PersonalDataCategory>;
                Assert.True(list is not null, $"{type.FullName} must expose its categories as a static CategoryList.");
                found[module] = list!;
            }
        }

        return found;
    }

    [Fact]
    public void Q1_GHR_05_every_module_that_keeps_data_about_people_registers_exactly_one_personal_data_source()
    {
        var sources = Sources();
        var modules = TenantTables(Design.Value).Where(LocatesPerson).Select(t => t.Module).Distinct(StringComparer.Ordinal).ToList();
        Assert.NotEmpty(modules);
        Assert.All(modules, m => Assert.True(sources.ContainsKey(m), $"Module {m} keeps data located by person, employment or user but registers no IPersonalDataSource (ruling Q1)."));
    }

    [Fact]
    public void Q1_Q2_GHR_05_every_table_locating_a_person_is_in_exactly_one_category_of_its_module_and_every_category_table_exists()
    {
        var sources = Sources();
        var tables = TenantTables(Design.Value).ToDictionary(t => t.FullName, StringComparer.Ordinal);
        var problems = new List<string>();
        foreach (var table in tables.Values.Where(LocatesPerson))
        {
            var homes = sources.GetValueOrDefault(table.Module)?.Where(c => c.Tables.Contains(table.FullName)).Select(c => c.Code).ToList() ?? [];
            if (homes.Count != 1)
            {
                problems.Add($"{table.FullName} (module {table.Module}) is in {homes.Count} categories ({string.Join(", ", homes)}); it must be in exactly one.");
            }
        }

        foreach (var (module, categories) in sources)
        {
            foreach (var category in categories)
            {
                problems.AddRange(category.Tables.Where(t => !tables.ContainsKey(t)).Select(t => $"{module} category {category.Code} names {t}, which is not in the data design."));
                if (category.Action == PersonalDataActions.Keep && category.KeepReason is null)
                {
                    problems.Add($"{module} category {category.Code} is kept without a reason (ruling Q2).");
                }
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void GHR_02_every_column_whose_name_says_personal_has_a_field_class_or_a_reviewed_reason()
    {
        var found = Unclassified(Design.Value);
        Assert.True(found.Count == 0, "Personal-looking columns without a field class (add field_class to the data design, or a reviewed reason in PrivacyTests): " + string.Join(", ", found));
        var stale = ReviewedUnclassified.Keys.Where(k => !Exists(Design.Value, k)).ToList();
        Assert.True(stale.Count == 0, "Reviewed columns no longer in the design: " + string.Join(", ", stale));
    }

    [Fact]
    public void GHR_02_the_classification_check_fails_when_a_new_personal_column_lacks_a_class()
    {
        var folder = Path.Combine(Path.GetTempPath(), "s153a-design-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            foreach (var file in Directory.GetFiles(Path.Combine(RepositoryLayout.Root, "docs", "data-design"), "*.yaml"))
            {
                File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
            }

            File.AppendAllText(Path.Combine(folder, "hrm-people.yaml"), """

                - table: hrm.s153a_probe
                  traits: [std]
                  columns:
                    - [person_id, uuid, req, fk hrm.persons]
                    - [passport_no, text, req]
                    - [mother_date_of_birth, date, opt]
                  scope: {person: person_id}
                  reqs: [GHR-02]

                """);
            var found = Unclassified(LoadDesign(folder));
            Assert.Contains("hrm.s153a_probe.passport_no", found);
            Assert.Contains("hrm.s153a_probe.mother_date_of_birth", found);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void GHR_02_every_encrypted_column_has_a_class_or_a_reviewed_reason_and_every_lookup_code_pairs_with_its_value()
    {
        var problems = new List<string>();
        foreach (var t in TenantTables(Design.Value))
        {
            foreach (var c in t.Columns.Where(c => c.Kind == ColumnKind.Encrypted && c.FieldClass is null && !ReviewedUnclassedEncrypted.ContainsKey(t.FullName + "." + c.Name)))
            {
                problems.Add($"{t.FullName}.{c.Name}: encrypted without a field class or a reviewed reason");
            }

            foreach (var c in t.Columns.Where(c => c.Kind == ColumnKind.Hmac))
            {
                var value = c.Name.EndsWith("_hmac", StringComparison.Ordinal) ? c.Name[..^5] : c.Name;
                if (!t.Columns.Exists(v => v.Name == value && v.Kind == ColumnKind.Encrypted) && !ReviewedLookupCodes.ContainsKey(t.FullName + "." + c.Name))
                {
                    problems.Add($"{t.FullName}.{c.Name}: a lookup code without its encrypted value {value}");
                }
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    /// <summary>
    /// Copies of a person's details on tables that name no person, each with why (S1.84a, R-2281; design key <c>field_class_no_subject</c>). The change log keeps no value of them.
    /// </summary>
    private static readonly HashSet<string> CopiesWithoutPerson = new(StringComparer.Ordinal)
    {
        "hrm.payment_lines.account_title", "hrm.payment_lines.account_number", "hrm.payment_lines.iban", // the account paid: the original is in hrm.employee_bank_accounts, kept under the person's key
        "wf.workflow_instances.context", // the values of a request, of any kind and about any number of people; frozen in the row itself
        "hrm.benefit_claims.file_ids", "hrm.parallel_runs.file_id", // which files a record has: the claim is located through its enrolment, a comparison is about many people (review S1.84 M2)
        "hrm.benefit_claims.payment_moved_reason", // why payroll moved the payment of a claim: free text beside a medical claim (R-3539)
        "hrm.benefit_claims.decision_reason", // health data that stands in the claim only (G8, R-3315): the change log says that it was written, never what
        "iam.maker_checker_requests.payload", // what a held change would write, of any kind; kept in the row itself
    };

    /// <summary>
    /// Json columns that hold what people typed or a record repeats, are served by a generated read and have no class, each with why (S1.84a; R-2001 (5)). The masking profiles say which columns copy people's
    /// values (strategy <c>json_text</c>), so a new one is decided here or gets a class in the data design.
    /// </summary>
    private static readonly Dictionary<string, string> UnclassedJson = new(StringComparer.Ordinal)
    {
        ["hrm.persons.custom"] = CustomFields, ["hrm.leave_requests.custom"] = CustomFields, ["hrm.employments.custom"] = CustomFields, ["hrm.positions.custom"] = CustomFields,
        ["hrm.job_postings.custom"] = CustomFields, ["org.org_units.custom"] = CustomFields,
        ["hrm.privacy_requests.plan"] = "categories, counts and reasons of an erasure; no value of the person", ["hrm.privacy_requests.outcome"] = "categories, counts and reasons of an erasure; no value of the person",
        ["hrm.pay_runs.stage_log"] = "who moved the run on, when and with which reason, and counts; never an amount (S1.38a)",
        ["hrm.final_settlement_items.title"] = "the label of an open item (a loan, an asset, a task)",
        ["hrm.payment_batches.confirmations"] = "who confirmed payments as made, when, with which reference and why (G23); no amount, no account and nobody paid",
        ["hrm.service_requests.details"] = "what the person asks HR for; no copy of a classed field",
        ["hrm.person_qualifications.details"] = "degree, institute and year; qualifications have no class (GHR-02)",
        ["hrm.learning_records.feedback"] = "the person's opinion of a course", ["hrm.session_enrollments.feedback"] = "the person's opinion of a course",
        ["hrm.restructure_steps.plan"] = "ids of units, positions and employments", ["hrm.bulk_updates.selection"] = "ids and employee numbers of the people chosen",
        ["itg.export_jobs.filter"] = "the filter and the search of a list somebody exported, for the readers of the export log (GHR-06)",
        ["itg.report_schedules.definition"] = "the list, columns and filters of a planned report",
        ["job.runs.parameters"] = "ids, dates and settings of a job",
        ["cfg.custom_field_defs.help_i18n"] = OwnWords, ["hrm.courses.description_i18n"] = OwnWords, ["hrm.pipeline_stages.message_i18n"] = OwnWords, ["hrm.posting_questions.text_i18n"] = OwnWords,
        ["hrm.statutory_tables.description_i18n"] = OwnWords, ["iam.roles.description_i18n"] = OwnWords,
        ["cfg.pack_items.validation"] = "who checked a pack's content professionally, with qualification, date and source: it is there to be read (S1.54d)",
        ["cfg.setting_value_history.new_value"] = SettingValue, ["cfg.setting_value_history.old_value"] = SettingValue,
        ["wf.workflow_instances.route_values"] = "totals the route tests; withheld from every generated read (api_withheld), so there is no field to hide (R-2690)",
    };

    private const string OwnWords = "the customer's own wording about a thing, for everybody who works with it; replaced in a test copy because somebody can be named in it (review G31 M1)";
    private const string SettingValue = "a setting is no value of a person; its few written texts are replaced in a test copy (review G31 M1)";
    private const string CustomFields = "a customer's own fields: each may have a rule or a class of its own (custom.<key>, FR-ADM-SEC-05)";

    /// <summary>What stands on the list and not in the profiles, or in the profiles and not on the list.</summary>
    private static string Difference(IEnumerable<string> listed, IEnumerable<string> found)
    {
        var difference = listed.ToHashSet(StringComparer.Ordinal);
        difference.SymmetricExceptWith(found);
        return string.Join("\n", difference.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void GHR_02_R2001_every_json_column_that_repeats_what_people_typed_has_a_class_or_a_reviewed_reason()
    {
        var classed = TenantTables(Design.Value).SelectMany(t => t.Columns.Where(c => c.FieldClass is not null).Select(c => $"{t.FullName}.{c.Name}")).ToHashSet(StringComparer.Ordinal);
        var served = Design.Value.DesignTables.Where(t => CodeGen.Emit.CSharpEmitter.HasApi(Design.Value, t)).Select(t => t.FullName).ToHashSet(StringComparer.Ordinal);
        var copies = new List<string>();
        foreach (var profile in Directory.GetFiles(RepositoryLayout.Src, "masking-profile.json", SearchOption.AllDirectories).Where(f => !f.Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj")))
        {
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(profile));
            foreach (var table in document.RootElement.GetProperty("tables").EnumerateObject().Where(t => served.Contains(t.Name) && t.Value.TryGetProperty("columns", out _)))
            {
                copies.AddRange(table.Value.GetProperty("columns").EnumerateObject().Where(c => c.Value.GetProperty("strategy").GetString() is "json_text" or "json_keys").Select(c => $"{table.Name}.{c.Name}"));
            }
        }

        Assert.True(copies.Count >= 15, $"{copies.Count} json columns read from the masking profiles");
        var difference = Difference(UnclassedJson.Keys, copies.Where(c => !classed.Contains(c)));
        Assert.True(difference.Length == 0, difference);
    }

    /// <summary>
    /// What the copy of all data keeps in, a second person's approval included, stands in no generated list in plain sight either (R-2625): the column is withheld (<c>api_withheld</c>), or it has a class, so only a
    /// role that shows it does. The rest is listed with why it may be seen.
    /// </summary>
    private static readonly Dictionary<string, string> KeptInAndShown = new(StringComparer.Ordinal)
    {
        ["cfg.pack_items.applied_hash"] = "a check sum of a pack's own setting, no value",
        ["doc.generated_documents.signature"] = "who signed the document, when and with which provider; the signed file itself is read with the document",
        ["hrm.attendance_devices.credentials_ref"] = "the name of an entry of the secret store, never its value",
        ["hrm.attendance_events.distance_band"] = "none, low, medium or high: whoever reads the punch sees the band, the metres need the location evidence (R-2284)",
        ["hrm.expense_claim_lines.receipt_hash"] = "a check sum that finds the same receipt twice (EXP-03)",
        ["hrm.pay_run_employees.snapshot_hash"] = "a check sum of the pay snapshot, no amount",
        ["hrm.privacy_requests.plan"] = "read without what an older plan says about a confidential category (S1.93, R-2844: PrivacyPlanText); the copy reads the row itself",
        ["hrm.privacy_requests.outcome"] = "as hrm.privacy_requests.plan",
        ["itg.connectors.credentials_ref"] = "the name of an entry of the secret store, never its value",
        ["itg.webhook_endpoints.secret_ref"] = "the name of an entry of the secret store, never its value",
        ["itg.webhook_endpoints.secret_version"] = "a number",
    };

    [Fact]
    public void GHR_06_R2625_a_column_the_copy_of_all_data_keeps_in_is_withheld_or_classed_in_every_generated_list()
    {
        var shown = Design.Value.DesignTables.Where(t => CodeGen.Emit.CSharpEmitter.HasApi(Design.Value, t) && PortableExportRules.Schemas.Contains(t.Schema))
            .SelectMany(t => CodeGen.Emit.CSharpEmitter.ResponseColumns(t).Where(c => c.FieldClass is null && PortableExportRules.ColumnOmitted(t.FullName, c.Name) is not null).Select(c => $"{t.FullName}.{c.Name}"));
        var difference = shown.ToHashSet(StringComparer.Ordinal);
        difference.SymmetricExceptWith(KeptInAndShown.Keys);
        Assert.True(difference.Count == 0, "Withhold it, give it a class, or list it here with the reason (or take it off the list): " + string.Join(", ", difference.Order(StringComparer.Ordinal)));
    }

    /// <summary>
    /// The same for tables only hand-written code serves (review S1.84 M3: the metres of a task's punch stood in its history): json columns a test copy masks or clears, because they
    /// hold what people did or said, without a class, each with who sees them.
    /// </summary>
    private static readonly Dictionary<string, string> HandServedJson = new(StringComparer.Ordinal)
    {
        ["aud.archives.verification"] = "counts and problem codes", ["aud.change_log.changes"] = "each value is protected by its own field's class (FR-KRN-AUD-05)",
        ["aud.security_events.details"] = "security administration only; codes and ids",
        ["cfg.saved_views.definition"] = "the columns, filters and sort of a list: the person's own view, or one they share (cleared in a test copy, G31)",
        ["cfg.custom_records.data"] = "a customer's own object: the role lists of the object decide (R-1700)",
        ["hrm.case_notes.file_ids"] = "the members of the case only", ["hrm.helpdesk_tickets.kb_suggested"] = "article codes",
        ["hrm.location_evidence.risk_flags"] = "yes or no only; read with the location evidence",
        ["hrm.polls.options"] = "the answers a poll offers, for everybody asked",
        ["hrm.poll_votes.choices"] = "never shown with a name; results as the anonymity rules allow",
        ["hrm.survey_responses.answers"] = "never shown with a name; results as the anonymity rules allow", ["hrm.survey_responses.segment"] = "as the answers",
        ["hrm.task_activity.details"] = "TaskService.HistoryAsync leaves distance_m out for whoever does not read that person's location evidence (R-2284); the rest is codes, counts and ids",
        ["hrm.tasks.custom"] = "a customer's own fields, by the custom-field rules",
        ["hrm.task_recurrences.custom_values"] = "a customer's own fields, as hrm.tasks.custom; read by the person the rule runs as and who manages task templates",
        ["hrm.task_submissions.answers"] = "who may see the evidence of the task", ["hrm.trail_assignments.rule"] = "a rule, no value of a person",
        ["cfg.home_layouts.welcome"] = OwnWords, ["cfg.setting_values.value"] = SettingValue, ["hrm.checklist_items.title_i18n"] = OwnWords, ["hrm.checklist_template_items.title_i18n"] = OwnWords,
        ["hrm.helpdesk_canned.body_i18n"] = OwnWords, ["hrm.surveys.questions"] = OwnWords, ["hrm.task_templates.checkpoints"] = OwnWords, ["hrm.task_types.checkpoints"] = OwnWords,
        ["iam.sod_rules.description_i18n"] = OwnWords,
        ["iam.support_grant_mirrors.scope"] = "module codes", ["itg.file_exchanges.definition"] = "the list, columns and filters of an exchange",
        ["itg.portable_exports.manifest"] = "tables and counts", ["itg.portable_exports.parts"] = "file ids, sizes and check sums", ["itg.upload_sessions.chunk_hashes"] = "check sums",
    };

    [Fact]
    public void GHR_02_R2001_every_json_column_hand_written_code_serves_and_a_test_copy_masks_is_decided_too()
    {
        var hand = TenantTables(Design.Value).Where(t => !CodeGen.Emit.CSharpEmitter.HasApi(Design.Value, t)).ToDictionary(t => t.FullName, StringComparer.Ordinal);
        var copies = new List<string>();
        foreach (var profile in Directory.GetFiles(RepositoryLayout.Src, "masking-profile.json", SearchOption.AllDirectories).Where(f => !f.Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj")))
        {
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(profile));
            foreach (var rule in document.RootElement.GetProperty("tables").EnumerateObject().Where(t => hand.ContainsKey(t.Name)))
            {
                var cleared = rule.Value.TryGetProperty("action", out var action) && action.GetString() == "clear";
                var masked = rule.Value.TryGetProperty("columns", out var columns)
                    ? columns.EnumerateObject().Where(c => c.Value.GetProperty("strategy").GetString() is "json" or "json_text" or "json_keys").Select(c => c.Name).ToHashSet(StringComparer.Ordinal) : [];
                copies.AddRange(hand[rule.Name].Columns.Where(c => c.SqlType == "jsonb" && c.FieldClass is null && (cleared || masked.Contains(c.Name))).Select(c => $"{rule.Name}.{c.Name}"));
            }
        }

        var difference = Difference(HandServedJson.Keys, copies);
        Assert.True(difference.Length == 0, difference);
    }

    [Fact]
    public void GHR_02_R2281_a_classed_copy_without_a_person_is_on_the_reviewed_list_and_nothing_else_is() =>
        Assert.Equal(CopiesWithoutPerson.Order(StringComparer.Ordinal),
            TenantTables(Design.Value).SelectMany(t => t.Columns.Where(c => c.HasNoSubject).Select(c => $"{t.FullName}.{c.Name}")).Order(StringComparer.Ordinal));

    [Fact]
    public void GHR_02_R21_every_personal_or_restricted_column_is_encrypted_per_person_in_the_change_log_and_known_to_field_security_and_the_access_log()
    {
        var audit = Kernel.Infrastructure.Generated.KernelAuditCatalog.All.Concat(Hrm.Infrastructure.Generated.HrmAuditCatalog.All).ToDictionary(a => a.Table, StringComparer.Ordinal);
        var fields = Kernel.Infrastructure.Generated.KernelResourceCatalog.All.Concat(Hrm.Infrastructure.Generated.HrmResourceCatalog.All).ToDictionary(r => r.Resource, StringComparer.Ordinal);
        var problems = new List<string>();
        foreach (var t in TenantTables(Design.Value))
        {
            foreach (var c in t.Columns.Where(c => c.FieldClass is not null))
            {
                var key = $"{t.FullName}.{c.Name}";
                if (!audit.TryGetValue(t.FullName, out var a))
                {
                    problems.Add($"{key}: the table is not in its module's audit catalogue");
                    continue;
                }

                if (a.Audited && a.ClassOf(c.Name) != c.FieldClass)
                {
                    problems.Add($"{key}: the change log does not know its class {c.FieldClass}");
                }

                // R-21: a personal or restricted value is encrypted with the person's key, so the person must be found from the row.
                // A reviewed copy on a table that names no person (S1.84a, R-2281) is the exception: AuditValueProtector keeps that it changed, never its value, so nothing is left to erase.
                if (a.Audited && c.FieldClass is "personal" or "restricted" && a.PersonColumn is null && a.EmploymentColumn is null && !CopiesWithoutPerson.Contains(key))
                {
                    problems.Add($"{key}: {c.FieldClass} but the table locates no person or employment, so the change log cannot encrypt it per person");
                }

                // Field security and the access log of generated reads work from the generated field catalogue. An encrypted value is never in a generated read: it is shown
                // only by its module's reveal endpoint, which writes the access log itself (S1.20a, S1.20d, S1.40a).
                if (c.Kind != ColumnKind.Encrypted && fields.TryGetValue(t.FullName, out var resource) && resource.Fields.Find(c.Name)?.FieldClass != c.FieldClass)
                {
                    problems.Add($"{key}: the generated field catalogue does not carry its class {c.FieldClass}");
                }
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void GHR_02_the_classification_inventory_lists_every_classed_and_encrypted_column_as_the_design_says()
    {
        var expected = Inventory(Design.Value);
        var path = Path.Combine(RepositoryLayout.Root, InventoryFile);
        if (Environment.GetEnvironmentVariable("ERP_WRITE_CLASSIFICATION") == "1")
        {
            File.WriteAllText(path, expected);
        }

        Assert.True(File.Exists(path) && File.ReadAllText(path).ReplaceLineEndings("\n") == expected,
            $"{InventoryFile} is not the inventory of the current data design; run the architecture tests with ERP_WRITE_CLASSIFICATION=1 and commit the file.");
    }

    [Fact]
    public void GHR_14_no_table_of_release_1_0_holds_a_person_s_location_or_location_evidence()
    {
        // Release 1.1 (from slice S1.60, codegen setting migration_date_1_1_from_slice) brings geo-attendance (D-48); this rule is about the tables of 1.0.
        var release10 = TenantTables(Design.Value).Where(t => !Release11(t.AddedIn)).ToList();
        var found = release10
            .SelectMany(t => t.Columns.Where(c => LocationName().IsMatch(c.Name)).Select(c => $"{t.FullName}.{c.Name}"))
            .Where(k => !k.StartsWith("org.locations.", StringComparison.Ordinal)) // a site's position, reviewed above
            .ToList();
        Assert.True(found.Count == 0, "Location data of a person is Release 1.1 (GHR-14, D-48): " + string.Join(", ", found));
        Assert.DoesNotContain(release10, t => t.Schema == "hrm" && (t.Name.Contains("geo", StringComparison.Ordinal) || t.Name.Contains("location_evidence", StringComparison.Ordinal) || t.Name.Contains("gps", StringComparison.Ordinal)));
    }

    [Fact]
    public void GHR_14_S164a_a_fence_is_a_workplace_boundary_with_no_person_in_it()
    {
        var geo = TenantTables(Design.Value).Where(t => t.Schema == "hrm" && (t.Name.Contains("geo", StringComparison.Ordinal) || t.Name.Contains("site", StringComparison.Ordinal))
            && Release11(t.AddedIn)).ToList();
        Assert.Contains(geo, t => t.Name == "geo_fences");
        var fences = geo.Single(t => t.Name == "geo_fences");
        Assert.DoesNotContain(fences.Columns, c => c.Name is "employment_id" or "person_id" or "user_id" || c.Name.EndsWith("_employment_id", StringComparison.Ordinal));
        Assert.Equal(ColumnKind.Encrypted, fences.Columns.Single(c => c.Name == "geometry").Kind); // sealed at rest (slice S1.64 finding 5)
    }

    [Fact]
    public void GHR_14_S164b_a_person_s_position_is_kept_only_as_sealed_restricted_evidence_with_a_retention_date()
    {
        // Release 1.1 tables that point at a person and name a location column: only the evidence (slice S1.64b, R-871, R-880).
        var withPerson = TenantTables(Design.Value).Where(t => Release11(t.AddedIn) && t.Columns.Any(c => c.Name is "employment_id" or "person_id" or "user_id")).ToList();
        var located = withPerson.Where(t => t.Columns.Any(c => LocationName().IsMatch(c.Name))).Select(t => t.FullName).ToList();
        Assert.Equal(["hrm.location_evidence", "hrm.trail_points"], located); // S1.81b (CR-199 Part B): the points of work-time trails, under the same rule and nothing beside them

        foreach (var kept in located)
        {
            var table = withPerson.Single(t => t.FullName == kept);
            var sealedPosition = table.Columns.Single(c => c.Name == "position");
            Assert.Equal((ColumnKind.Encrypted, "restricted"), (sealedPosition.Kind, sealedPosition.FieldClass));
            Assert.Contains(table.Columns, c => c.Name == "retention_until");
            Assert.DoesNotContain(table.Columns, c => c.Name is "latitude" or "longitude" or "lat" or "lon" || (c.Name == "grid_cell" && kept == "hrm.trail_points"));
        }

        var evidence = withPerson.Single(t => t.FullName == "hrm.location_evidence");
        var position = evidence.Columns.Single(c => c.Name == "position");
        Assert.Equal((ColumnKind.Encrypted, "restricted"), (position.Kind, position.FieldClass)); // sealed with the customer's key, the most guarded class
        Assert.Equal("personal", evidence.Columns.Single(c => c.Name == "grid_cell").FieldClass);
        Assert.Contains(evidence.Columns, c => c.Name == "retention_until");
        Assert.DoesNotContain(evidence.Columns, c => c.Name is "latitude" or "longitude" or "lat" or "lon"); // never a plain coordinate column
    }

    /// <summary>True for a slice of release 1.1 (S1.60 onwards, the generator's <c>migration_date_1_1_from_slice</c>).</summary>
    private static bool Release11(string? slice) =>
        slice is not null && slice.StartsWith("S1.", StringComparison.Ordinal) && int.TryParse(new string([.. slice[3..].TakeWhile(char.IsDigit)]), out var n) && n >= 60;

    private static bool Exists(DesignModel model, string key)
    {
        var dot = key.LastIndexOf('.');
        return model.TryGetTable(key[..dot], out var t) && t.HasColumn(key[(dot + 1)..]);
    }

    private static List<string> Unclassified(DesignModel model) =>
    [
        .. TenantTables(model)
            .SelectMany(t => t.Columns.Where(c => PersonalName().IsMatch(c.Name) && c.FieldClass is null && c.Kind is not (ColumnKind.Encrypted or ColumnKind.Hmac))
            .Select(c => $"{t.FullName}.{c.Name}"))
            .Where(k => !ReviewedUnclassified.ContainsKey(k)),
    ];

    /// <summary>The inventory text (deterministic): every classed or encrypted column with its storage, change-log treatment, default access and access logging.</summary>
    private static string Inventory(DesignModel model)
    {
        var fields = Kernel.Infrastructure.Generated.KernelResourceCatalog.All.Concat(Hrm.Infrastructure.Generated.HrmResourceCatalog.All).Select(r => r.Resource).ToHashSet(StringComparer.Ordinal);
        var audit = Kernel.Infrastructure.Generated.KernelAuditCatalog.All.Concat(Hrm.Infrastructure.Generated.HrmAuditCatalog.All).ToDictionary(a => a.Table, StringComparer.Ordinal);
        var b = new StringBuilder();
        b.Append("# Data classification inventory (GHR-02)\n\n");
        b.Append("Written from the data design by the architecture test `PrivacyTests` (slice S1.53a, Build item 5); do not edit by hand: run the architecture tests with\n");
        b.Append("`ERP_WRITE_CLASSIFICATION=1` after a design change and commit the result. The test fails when this file and the design differ, when a column whose name\n");
        b.Append("says it is personal has no class and no reviewed reason, or when a classed column is not known to the change log or the generated field catalogue.\n\n");
        b.Append("Columns: **stored** says how the value sits in its table (`encrypted`: field-level envelope encryption with the customer's key; `plain`: protected by the\n");
        b.Append("database's own storage and backup encryption, PRV-07); **change log** says how the audit log keeps it (`per person`: encrypted with the person's key, made\n");
        b.Append("unreadable by an erasure, spec 03 R-21; `customer key`: salary values encrypted with the customer's key; `changed only`: encrypted columns, and copies on a\n");
        b.Append("table that names no person (R-2281), are recorded as changed without a value; `not audited`: the table's reason is in the design); **default** is what a role without a rule for the field sees (salary is\n");
        b.Append("hidden, GHR-06; personal and restricted values follow each role's field rules, see R-534); **access log** says who masks the value and logs showing it:\n");
        b.Append("`generated` (the generated field catalogue carries the class, so field rules apply and generated reads write `aud.access_log`; `generated, names rule`: a\n");
        b.Append("column that names the person, design key `names`, R-533: a list that shows only names is logged once per user, table and day) or `service` (the value\n");
        b.Append("never leaves through a generated read; its module's purpose-built endpoint masks it and logs a reveal).\n\n");
        b.Append("| Column | Class | Stored | Change log | Default | Access log |\n| --- | --- | --- | --- | --- | --- |\n");
        foreach (var t in TenantTables(model).OrderBy(t => t.FullName, StringComparer.Ordinal))
        {
            var a = audit.GetValueOrDefault(t.FullName);
            foreach (var c in t.Columns.Where(c => c.FieldClass is not null || c.Kind is ColumnKind.Encrypted).OrderBy(c => c.Name, StringComparer.Ordinal))
            {
                var stored = c.Kind == ColumnKind.Encrypted ? "encrypted" : "plain";
                var log = a is null || !a.Audited ? "not audited"
                    : c.Kind == ColumnKind.Encrypted || c.HasNoSubject ? "changed only"
                    : c.FieldClass is "personal" or "restricted" ? "per person"
                    : c.FieldClass == "salary" ? "customer key" : "plain";
                var access = c.FieldClass switch
                {
                    "salary" => "hidden",
                    "personal" or "restricted" => "role rules",
                    _ => "not in API",
                };
                // R-533 (R-600): a name is logged under the access log's name rule (a name-only list once per user, table and day).
                var logged = fields.Contains(t.FullName) && c.FieldClass is not null && c.Kind != ColumnKind.Encrypted ? c.IsName ? "generated, names rule" : "generated" : "service";
                var cls = c.FieldClass ?? ("unclassed: " + ReviewedUnclassedEncrypted.GetValueOrDefault(t.FullName + "." + c.Name, "?"));
                b.Append(System.Globalization.CultureInfo.InvariantCulture, $"| `{t.FullName}.{c.Name}` | {cls} | {stored} | {log} | {access} | {logged} |\n");
            }
        }

        return b.ToString();
    }
}
