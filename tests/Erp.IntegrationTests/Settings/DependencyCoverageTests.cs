using System.Text.Json;
using System.Text.RegularExpressions;
using Erp.CodeGen;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Hrm.Infrastructure.Trails;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Contracts.Metadata;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Metadata;
using Npgsql;
using NpgsqlTypes;

namespace Erp.IntegrationTests.Settings;

/// <summary>
/// "Where it is used" must not say "nothing" about something in use (slice S1.74d2, review M3; FR-ADM-NAV-06, R-2192). The first test walks through the database: every foreign key to a role, a user group, a custom field,
/// an option list, a template or a policy, and every column that could hold their codes, is asked for by a query of <see cref="KernelDependencies"/>, <see cref="HrmDependencies"/> or <see cref="TrailDependencies"/>, or stands below with the reason why not.
/// <b>You added a column and this test fails:</b> if it can name one of these objects, add a query; if not, add the column to the list below.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed partial class DependencyCoverageTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly IDependencySource[] Sources = [new KernelDependencies(), new HrmDependencies(), new TrailDependencies()];

    private static readonly Dictionary<string, string> Targets = new(StringComparer.Ordinal)
    {
        ["iam.roles"] = DependencyKinds.Role, ["iam.user_groups"] = DependencyKinds.UserGroup, ["cfg.custom_field_defs"] = DependencyKinds.CustomField, ["cfg.option_lists"] = DependencyKinds.OptionList,
        ["doc.templates"] = DependencyKinds.Template, ["hrm.policies"] = DependencyKinds.Policy,
    };

    private static readonly Dictionary<string, string> ForeignKeysNotAsked = new(StringComparer.Ordinal)
    {
        ["iam.role_permissions.role_id"] = "part of the role itself", ["iam.role_data_scopes.role_id"] = "part of the role itself", ["iam.field_policies.role_id"] = "part of the role itself",
        ["iam.user_group_roles.group_id"] = "the roles the group itself gives", ["cfg.option_list_items.list_id"] = "part of the list itself", ["doc.template_versions.template_id"] = "part of the template itself", ["hrm.policy_versions.policy_id"] = "part of the policy itself",
        ["hrm.compliance_obligations.return_template_id"] = "no service writes it; an obligation names a return template by template_code",
        ["hrm.employee_letters.template_id"] = "a letter made or being made for one person; what it is made from is asked as letter_type", ["hrm.service_requests.template_id"] = "one person's request, not set-up",
        ["hrm.payment_batches.template_id"] = "a payment that was made; the template of the next one is asked as bank_account",
    };

    /// <summary>What was done, or one person's record: it keeps what it was made with and breaks nothing when the object is retired.</summary>
    private const string Records = """
        cfg.home_layouts.tiles cfg.home_layouts.cards cfg.home_layouts.links cfg.home_layouts.welcome
        cfg.custom_records.data cfg.setting_value_history.old_value cfg.setting_value_history.new_value doc.generated_documents.signature hrm.application_answers.value hrm.application_stage_history.rule
        hrm.applications.knockout hrm.applications.parsed hrm.applications.score_summary hrm.attendance_adjustments.old_summary hrm.attendance_adjustments.new_summary hrm.attendance_adjustments.status_history
        hrm.attendance_days.explanation hrm.attendance_penalties.explanation hrm.bulk_updates.selection hrm.candidates.profile hrm.case_members.role hrm.case_notes.file_ids hrm.change_requests.proposed
        hrm.change_requests.current_snapshot hrm.check_ins.agenda hrm.company_contributions.calculation hrm.contracts.terms hrm.employee_letters.data hrm.employment_assignments.cost_allocation
        hrm.employment_events.carry_over hrm.employment_events.changes hrm.expense_claim_lines.cost_allocation hrm.expense_claim_lines.policy_flags hrm.final_settlement_items.title hrm.final_settlement_lines.basis
        hrm.final_settlement_lines.steps hrm.final_settlements.open_items hrm.form_responses.answers hrm.goal_updates.actual hrm.goals.target hrm.goals.actual hrm.helpdesk_tickets.kb_suggested
        hrm.learning_records.feedback hrm.leave_year_end_runs.summary hrm.liability_accruals.basis hrm.location_evidence.risk_flags hrm.offers.evidence hrm.offers.terms_template_code
        hrm.parallel_run_differences.hints hrm.parallel_runs.summary hrm.parallel_runs.column_map hrm.pay_result_lines.cost_allocation hrm.pay_run_employees.snapshot hrm.pay_run_employees.validation_flags
        hrm.pay_runs.stage_log hrm.pay_traces.trace hrm.payment_batches.validation hrm.payment_batches.confirmations hrm.person_addresses.address hrm.person_qualifications.details hrm.poll_votes.choices hrm.privacy_requests.categories
        hrm.privacy_requests.plan hrm.privacy_requests.outcome hrm.requisitions.budget_check hrm.restructure_steps.plan hrm.restructures.approved_people hrm.service_requests.details hrm.session_enrollments.feedback
        hrm.statutory_returns.template_code hrm.statutory_returns.figures hrm.survey_responses.answers hrm.survey_responses.segment hrm.task_activity.details hrm.task_submissions.answers hrm.task_submissions.file_ids
        hrm.tasks.location_policy hrm.tasks.evidence_rules hrm.tasks.depends_on hrm.trail_notices.who_sees iam.api_client_usage.latency_histogram iam.devices.risk_signals iam.maker_checker_requests.payload iam.users.mfa_waived_for
        iam.sod_findings.detail itg.accounting_events.lines itg.export_jobs.filter itg.export_jobs.sensitive_classes itg.import_batches.mapping itg.portable_exports.manifest itg.portable_exports.parts
        itg.upload_sessions.chunk_hashes itg.webhook_deliveries.payload job.runs.checkpoint job.runs.parameters ntf.outbound_messages.payload wf.workflow_history.details wf.workflow_instances.context wf.workflow_instances.route_values
        """;

    /// <summary>Set-up whose content names none of the six kinds: amounts, days, people, places, forms, stages, codes of its own or items of an option list.</summary>
    private const string OwnContent = """
        cfg.custom_field_defs.field_key cfg.custom_field_defs.validation cfg.custom_field_defs.default_value cfg.custom_objects.fields cfg.field_classifications.field_key cfg.option_list_items.attributes cfg.settings.default_value cfg.settings.validation
        cfg.settings.allowed_layers cfg.setting_values.value doc.printers.routes hrm.attendance_devices.connection hrm.attendance_sites.owner_user_ids hrm.benefit_plans.coverage hrm.case_types.stages hrm.case_types.outcomes
        hrm.case_types.routing hrm.case_types.forms hrm.compliance_obligations.recurrence hrm.compliance_obligations.lead_days hrm.compliance_obligations.template_code hrm.courses.prerequisite_codes hrm.courses.competencies
        hrm.field_duty_assignments.site_ids hrm.form_versions.schema hrm.grades.defaults hrm.increment_cycles.guidelines hrm.job_postings.template_code hrm.job_versions.competencies hrm.leave_restrictions.leave_types
        hrm.pay_component_versions.statutory_flags hrm.pay_component_versions.pro_rata_params hrm.pipeline_stages.required_actions hrm.pipeline_stages.auto_reject hrm.policy_publications.policy_code hrm.polls.options
        hrm.posting_questions.options hrm.posting_questions.knockout hrm.review_cycles.phases hrm.review_cycles.review_types hrm.review_cycles.phase_reminders hrm.review_cycles.outcome_rules
        hrm.review_cycles.calibration_guideline hrm.review_cycles.grid_rules hrm.scorecard_templates.competencies hrm.shifts.segments hrm.statutory_return_templates.field_sources hrm.statutory_table_rows.attributes
        hrm.surveys.questions hrm.task_recurrences.assignees hrm.task_recurrences.weekdays hrm.task_recurrences.template_code hrm.task_checkpoints.evidence_kinds hrm.task_templates.checkpoints hrm.task_templates.evidence_rules hrm.task_types.location_policy hrm.task_types.evidence_rules hrm.task_types.checkpoints
        iam.api_clients.scopes iam.api_clients.ip_allow iam.data_scopes.definition iam.delegations.scope iam.support_grant_mirrors.scope itg.connectors.config itg.webhook_endpoints.event_codes job.definitions.schedule
        job.definitions.parameters job.definitions.retry_policy meta.local_entitlement.payload ntf.preferences.quiet_hours ntf.subscriptions.channels ntf.subscriptions.condition org.locations.address org.locations.operating_hours
        """;

    /// <summary>Audience rules know place, grade, unit and kind of employee, never a custom field (<c>PublicationRules.AudienceAttributes</c>); structures are offered by grade and kind only.</summary>
    private const string RulesWithoutCustomFields = """
        hrm.announcements.audience_rule hrm.kb_article_versions.audience_rule hrm.policy_publications.audience_rule hrm.polls.audience_rule hrm.surveys.segment_rule hrm.helpdesk_categories.routing
        hrm.salary_structures.assign_rule
        """;

    /// <summary>What the vendor delivered; the objects made from it are asked for where they are.</summary>
    private const string Delivered = "cfg.installed_packs.manifest cfg.pack_items.pack_value cfg.pack_items.conflict_value cfg.pack_items.validation";

    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [GeneratedRegex(@"\b[a-z]+\.[a-z_]+\b", RegexOptions.CultureInvariant)]
    private static partial Regex TableName();

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>The columns of a table that a query names: the table by its full name, the column as a word.</summary>
    private static bool Asks(DependencyQuery q, string table, string column) => TableName().Matches(q.Sql).Any(m => m.Value == table) && Regex.IsMatch(q.Sql, $@"\b{column}\b", RegexOptions.CultureInvariant);

    [Fact]
    public async Task FR_ADM_NAV_06_every_place_in_the_database_that_can_name_such_an_object_is_asked_or_listed_with_a_reason()
    {
        var queries = Sources.SelectMany(s => s.Queries).ToList();
        var missing = new List<string>();
        foreach (var row in await RowsAsync("""
            select f.confrelid::regclass::text, f.conrelid::regclass::text, a.attname from pg_constraint f join pg_attribute a on a.attrelid = f.conrelid and a.attnum = any(f.conkey)
            join pg_class c on c.oid = f.conrelid where f.contype = 'f' and not c.relispartition and a.attname <> 'company_id' and f.confrelid::regclass::text = any($1)
            """, (object)Targets.Keys.ToArray()))
        {
            var kind = Targets[row[0]];
            if (!ForeignKeysNotAsked.ContainsKey($"{row[1]}.{row[2]}") && !queries.Any(q => q.Target == kind && Asks(q, row[1], row[2])))
            {
                missing.Add($"{row[1]}.{row[2]} -> {row[0]}");
            }
        }

        var reviewed = new[] { Records, OwnContent, RulesWithoutCustomFields, Delivered }.SelectMany(l => l.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToList();
        Assert.Empty(reviewed.GroupBy(c => c).Where(g => g.Count() > 1).Select(g => g.Key));
        var columns = (await RowsAsync("""
            select c.oid::regclass::text, a.attname from pg_attribute a join pg_class c on c.oid = a.attrelid join pg_namespace n on n.oid = c.relnamespace
            where c.relkind in ('r', 'p') and not c.relispartition and a.attnum > 0 and not a.attisdropped and n.nspname !~ '^(pg_|information_schema|aud$|public$)' and c.relname <> 'outbox_messages'
              and ((a.atttypid = 'jsonb'::regtype and a.attname !~ '_i18n$' and a.attname <> 'custom') or a.atttypid = 'text[]'::regtype
                or (a.atttypid = 'text'::regtype and a.attname ~ '(^|_)(role|roles|template)$|(template|role|policy|list)_code$|^field_key$'))
            """)).Select(r => (Table: r[0], Column: r[1])).ToList();
        missing.AddRange(columns.Where(c => !reviewed.Contains($"{c.Table}.{c.Column}") && !queries.Any(q => Asks(q, c.Table, c.Column))).Select(c => $"{c.Table}.{c.Column}"));
        Assert.True(missing.Count == 0, "These columns are neither asked for by a query of an IDependencySource nor on a list of this test: " + string.Join(", ", missing.Order(StringComparer.Ordinal)));

        // A list that names what is not there any more hides the next column of that name.
        var there = columns.Select(c => $"{c.Table}.{c.Column}").ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain(reviewed, c => !there.Contains(c));
    }

    [Theory]
    [InlineData("en")]
    [InlineData("ur")]
    public async Task FR_ADM_NAV_06_every_kind_of_use_has_its_words(string language)
    {
        var file = Path.Combine(RepositoryRoot.Find(AppContext.BaseDirectory), "web", "packages", "i18n", "messages", $"configure-changes.{language}.json");
        using var texts = JsonDocument.Parse(await File.ReadAllTextAsync(file, Ct));
        Assert.DoesNotContain(Sources.SelectMany(s => s.Queries).Select(q => q.UsedBy).Append("record"), u => !texts.RootElement.TryGetProperty("uses." + u, out _));
    }

    [Fact]
    public async Task FR_ADM_NAV_06_every_query_runs_and_gives_a_name_and_a_company()
    {
        await using var c = await _h.OwnerAsync(null, Ct);
        foreach (var query in Sources.SelectMany(s => s.Queries))
        {
#pragma warning disable CA2100 // the product's own constants
            await using var command = new NpgsqlCommand($"select u.name::text, u.company::uuid from ({query.Sql}) u(name, company)", c)
            {
                Parameters =
                {
                    new NpgsqlParameter<Guid> { TypedValue = Guid.CreateVersion7() }, new NpgsqlParameter<string> { TypedValue = "nothing" }, new NpgsqlParameter { Value = "hrm.employments", NpgsqlDbType = NpgsqlDbType.Text },
                    new NpgsqlParameter<DateOnly> { TypedValue = _h.Today },
                },
            };
#pragma warning restore CA2100
            await using var reader = await command.ExecuteReaderAsync(Ct);
            Assert.False(await reader.ReadAsync(Ct), $"{query.Target} used by {query.UsedBy}: found without there being any");
        }
    }

    public static TheoryData<string, string, string, string> Rules => new()
    {
        { "training_rule", "hrm.mandatory_training_rules", "applies_rule", """{"status":"active"}""" },
        { "checklist", "hrm.checklist_templates", "applies_rule", """{"is_active":true,"is_deleted":false}""" },
        { "review_cycle", "hrm.review_cycles", "eligibility_rule", """{"status":"draft"}""" },
        { "increment_cycle", "hrm.increment_cycles", "eligibility_rule", """{"status":"open"}""" },
        { "benefit_plan", "hrm.benefit_plans", "eligibility_rule", """{"is_active":true,"is_deleted":false}""" },
        { "leave_restriction", "hrm.leave_restrictions", "applies_rule", """{"is_active":true,"is_deleted":false,"from_date":"2020-01-01","to_date":"2999-01-01"}""" },
        { "site_rule", "hrm.site_applicability", "rule", """{"employment_id":null,"valid_from":"2020-01-01","valid_to":null}""" },
        { "field_journey", "hrm.field_journeys", "rule", """{"target_kind":"rule","org_unit_id":null,"include_sub_units":false,"valid_from":"2020-01-01","valid_to":null}""" },
        { "trail_assignment", "hrm.trail_assignments", "rule", """{"target_kind":"rule","org_unit_id":null,"include_sub_units":false,"valid_from":"2020-01-01","valid_to":"2999-01-01"}""" },
    };

    [Theory]
    [MemberData(nameof(Rules))]
    public async Task FR_ADM_NAV_06_a_custom_field_shows_every_kind_of_rule_that_names_it(string usedBy, string table, string column, string values)
    {
        var field = "f_" + Guid.NewGuid().ToString("N")[..8];
        var row = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(values)!.ToDictionary(p => p.Key, p => p.Value.ValueKind switch
        {
            JsonValueKind.True or JsonValueKind.False => p.Value.GetBoolean(),
            JsonValueKind.Null => null,
            _ => DateOnly.TryParse(p.Value.GetString(), System.Globalization.CultureInfo.InvariantCulture, out var day) ? day : (object?)p.Value.GetString(),
        });
        row[column] = JsonSerializer.Serialize(new { conditions = new object[] { new { attribute = "grade", @operator = "in", values = Array.Empty<string>() }, new { attribute = "custom", field, @operator = "equals", values = Values } } });
        await _h.RowAsync(table, await _h.CompanyAsync(Ct), row, Ct);
        Assert.Equal([usedBy], await UsedByAsync(DependencyKinds.CustomField, field, "hrm.employments"));
        Assert.Empty(await UsedByAsync(DependencyKinds.CustomField, field, "org.org_units")); // the same key on another table is another field
    }

    private static readonly string[] Values = ["north"];

    [Fact]
    public async Task FR_ADM_NAV_06_a_rule_inside_a_policy_and_an_end_that_is_today_are_told_apart()
    {
        var (company, field) = (await _h.CompanyAsync(Ct), "f_" + Guid.NewGuid().ToString("N")[..8]);
        var policy = (Guid)(await _h.RowAsync("hrm.policies", company, new Dictionary<string, object?> { ["is_deleted"] = false }, Ct))["id"]!;
        var parameters = JsonSerializer.Serialize(new { funds = new[] { new { code = "a", appliesTo = new { conditions = new[] { new { attribute = "custom", field, @operator = "equals", values = Values } } } } } });
        var version = (Guid)(await _h.RowAsync("hrm.policy_versions", company, new Dictionary<string, object?> { ["policy_id"] = policy, ["status"] = "active", ["parameters"] = parameters, ["valid_from"] = new DateOnly(2020, 1, 1), ["valid_to"] = _h.Today.AddDays(1) }, Ct))["id"]!;
        Assert.Equal(["policy_rule"], await UsedByAsync(DependencyKinds.CustomField, field, "hrm.employments"));
        Assert.Equal(["policy_rule"], await UsedByAsync(DependencyKinds.CustomField, field, "hrm.employments", _h.Today));
        Assert.Empty(await UsedByAsync(DependencyKinds.CustomField, field, "hrm.employments", _h.Today.AddDays(1))); // a period ends before its valid_to (review L7)
        Assert.NotEqual(Guid.Empty, version);
    }

    [Fact]
    public async Task FR_ADM_NAV_06_a_role_in_an_alert_a_purpose_a_pipeline_and_the_trail_rules_is_found()
    {
        var (company, role) = (await _h.CompanyAsync(Ct), await _h.RoleAsync(Ct, ["org.org_units.read"]));
        var code = await _h.ScalarAsync<string>("select code from iam.roles where id = $1", Ct, role);
        await _h.RowAsync("iam.security_alert_rules", company, new Dictionary<string, object?> { ["recipient_role_codes"] = new[] { code }, ["ended_at"] = null }, Ct);
        await _h.RowAsync("hrm.location_purposes", company, new Dictionary<string, object?> { ["access_roles"] = JsonSerializer.Serialize(new[] { code }), ["status"] = "to_review" }, Ct);
        var pipeline = (Guid)(await _h.RowAsync("hrm.pipelines", company, new Dictionary<string, object?> { ["is_active"] = true, ["is_deleted"] = false }, Ct))["id"]!;
        await _h.RowAsync("hrm.pipeline_stages", company, new Dictionary<string, object?> { ["pipeline_id"] = pipeline, ["owner_role"] = code, ["active"] = true }, Ct);
        await _h.RowAsync("hrm.trail_policies", company, new Dictionary<string, object?> { ["version_no"] = 1, ["viewers"] = JsonSerializer.Serialize(new[] { new { role = code, reach = "team", periods = true } }) }, Ct);
        var expected = new[] { "location_purpose", "pipeline", "security_alert", "trail_rules" };
        Assert.Equal(expected, await UsedByAsync(DependencyKinds.Role, code, null, id: role));
        await _h.RowAsync("hrm.trail_policies", company, new Dictionary<string, object?> { ["version_no"] = 2, ["viewers"] = "[]" }, Ct);
        Assert.Equal(expected[..3], await UsedByAsync(DependencyKinds.Role, code, null, id: role)); // an earlier version of the rules is history
    }

    [Fact]
    public async Task FR_ADM_NAV_06_a_template_in_a_return_a_case_type_a_letter_type_and_the_products_own_documents_is_found()
    {
        var (company, code) = (await _h.CompanyAsync(Ct), "t" + Guid.NewGuid().ToString("N")[..8]);
        await _h.RowAsync("hrm.statutory_return_templates", company, new Dictionary<string, object?> { ["layout"] = JsonSerializer.Serialize(new { documentTemplate = code }), ["kind"] = "return", ["register_kind"] = null, ["is_active"] = true }, Ct);
        await _h.RowAsync("hrm.case_types", company, new Dictionary<string, object?>
        {
            ["templates"] = JsonSerializer.Serialize(new { hearing = new[] { "other", code } }), ["status"] = "active", ["stages"] = """[{"code":"hearing"}]""", ["outcomes"] = "[]", ["routing"] = "{}", ["forms"] = "{}",
        }, Ct);
        Assert.Equal(["return_template"], await UsedByAsync(DependencyKinds.Template, code, "hrm.statutory_returns"));
        Assert.Equal(["case_type"], await UsedByAsync(DependencyKinds.Template, code, "hrm.case_notes"));
        Assert.Equal(["product"], await UsedByAsync(DependencyKinds.Template, "payslip", "hrm.pay_results"));
        await _h.ExecAsync("""
            insert into cfg.option_list_items (id, list_id, code, label_i18n, seq, is_active, attributes, created_at, created_by, updated_at, updated_by)
            select $1, id, $2, '{"en":"A letter"}', 990, true, '{}', now(), $3, now(), $3 from cfg.option_lists where code = 'hrm.letter_types'
            """, Ct, Guid.CreateVersion7(), code, BaselineSeed.SystemUserId);
        Assert.Equal(["letter_type"], await UsedByAsync(DependencyKinds.Template, "letter_" + code, "hrm.employee_letters"));
        await _h.ExecAsync("update cfg.option_list_items set is_active = false where code = $1", Ct, code);
    }

    private async Task<string[]> UsedByAsync(string kind, string code, string? table, DateOnly? today = null, Guid? id = null)
    {
        await using var c = await _h.OwnerAsync(null, Ct);
        var found = new List<string>();
        foreach (var query in Sources.SelectMany(s => s.Queries).Where(q => q.Target == kind))
        {
#pragma warning disable CA2100 // the product's own constants
            await using var command = new NpgsqlCommand($"select count(*) from ({query.Sql}) u", c)
            {
                Parameters =
                {
                    new NpgsqlParameter<Guid> { TypedValue = id ?? Guid.CreateVersion7() }, new NpgsqlParameter<string> { TypedValue = code }, new NpgsqlParameter { Value = (object?)table ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text },
                    new NpgsqlParameter<DateOnly> { TypedValue = today ?? _h.Today },
                },
            };
#pragma warning restore CA2100
            if ((long)(await command.ExecuteScalarAsync(Ct))! > 0)
            {
                found.Add(query.UsedBy);
            }
        }

        return [.. found.Order(StringComparer.Ordinal)];
    }

    private async Task<List<string[]>> RowsAsync(string sql, params object[] values)
    {
        await using var c = await _h.OwnerAsync(null, Ct);
#pragma warning disable CA2100 // test SQL text
        await using var command = new NpgsqlCommand(sql, c);
#pragma warning restore CA2100
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        var rows = new List<string[]>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            rows.Add([.. Enumerable.Range(0, reader.FieldCount).Select(reader.GetString)]);
        }

        return rows;
    }
}
