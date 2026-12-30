using System.Text.RegularExpressions;
using Erp.BuildingBlocks.Infrastructure.Migrations;
using Erp.CodeGen;
using Erp.CodeGen.Dictionary;
using Erp.CodeGen.Emit;
using Erp.IntegrationTests.Infrastructure;
using Npgsql;

namespace Erp.IntegrationTests.DataDesign;

/// <summary>
/// Slice S1.02 acceptance: all generated migrations apply to empty databases on PostgreSQL 16, every table holds
/// exactly the keys, constraints, indexes and triggers of the approved data design (D-50), and the guards work.
/// </summary>
[Collection(MigratedDatabaseGroup.Name)]
[Trait("Requirement", "FR-HRM-DAT-05")]
[Trait("Requirement", "FR-HRM-DAT-07")]
[Trait("Requirement", "NFR-08")]
public sealed partial class DataDesignTests(MigratedDatabases db)
{
    public static TheoryData<string> AllTables => [.. MigratedDatabases.Catalog.Tables.Select(t => t.Database + ":" + t.FullName)];

    public static TheoryData<string> AppendOnlyTables => [.. MigratedDatabases.Catalog.Tables.Where(t => t.Traits.Contains("app")).Select(t => t.Database + ":" + t.FullName)];

    public static TheoryData<string> EffectiveDatedTables => [.. MigratedDatabases.Catalog.Tables.Where(t => t.Traits.Contains("eff")).Select(t => t.Database + ":" + t.FullName)];

    private static ExpectedTable Find(string key) => MigratedDatabases.Catalog.Tables.Single(t => t.Database + ":" + t.FullName == key);

    [Fact]
    public void D50_catalogue_covers_all_204_design_tables_plus_outbox_and_inbox_per_schema()
    {
        var design = MigratedDatabases.Catalog.Tables.Where(t => t.Traits.Count > 0 || t.Name is not ("outbox_messages" or "inbox_messages")).ToList();
        // 204 tables approved by D-50 plus the two of CR-010 (slice S1.05), the one of CR-019 (slice S1.06), the
        // control-plane table of CR-027 (slice S1.07), the change counters of CR-036 (slice S1.09a) and the control-plane
        // migration history of CR-054 (slice S1.11f2, CR-006), the remembered browsers of CR-063 (slice S1.12a, data
        // design approved 2026-11-20), the saved list views of CR-063 (slice S1.12c, data design approved 2026-11-22) and the
        // duplicate-person review queue of CR-076 (slice S1.20a detail b), the strength exceptions of CR-078 (slice S1.22a detail d)
        // the form drafts of CR-077 (slice S1.21a), the import batch rows of CR-072 (slice S1.16a, rollback check) the unmapped device punches of CR-088 (slice S1.27b) and the optional holiday choices of CR-085 (slice S1.28b) and the lateness penalties of CR-089 (slice S1.29b detail c) and the attendance adjustments of CR-091 (slice S1.31 detail a). and the API client usage days and rate windows of CR-095 (slice S1.27c).
        // and the customer's exchange rates of CR-098 (slice S1.42 detail a) and the expiry reminders log of CR-122 (slice S1.24a) and the policy publication audience of CR-080 (slice S1.24c) and the payslips, their delivery log and slip passwords of CR-094 (slice S1.40b detail a).
        // S1.17a (CR-073 S1.17a detail): the four platform sign-in tables of the control plane; S1.17b (CR-073 S1.17b detail): the held requests and the saved customer views; S1.46a (CR-102 S1.46a detail): the register and return templates; S1.43 (CR-099 S1.43 detail a): the settlement's open items.
        // S1.54d (CR-126 S1.54d detail a): company fund years with their shares and workers, tax elections with their earlier years, taxpayer class records.
        // S1.19c (CR-127): the customer's own wording of texts (cfg.text_overrides).
        // S1.53a (CR-108, CR-129 detail a): the privacy requests.
        // S1.52b (CR-130 a): the monthly attendance totals (derived, kept by the day trigger).
        // S1.62a (CR-134): the differences and the mappings of the parallel-run tool; S1.61a (CR-133): the device registry of the mobile app (iam.devices).
        // S1.63a (CR-135, R-670): the fleet runs and their per-customer checkpoints in the control plane.
        // S1.66a (CR-136, R-692): recruitment part a, eleven tables (requisitions, postings, questions, candidates, accounts, consents, verifications, applications, answers, files, rate windows).
        // S1.63b (CR-139): the masking profiles and support grants of the control plane, and the customer's copy of a grant (iam.support_grant_mirrors).
        // S1.61b (CR-137): receipts of phone actions, chunked uploads and push tokens.
        // S1.64a (CR-141): attendance sites, their geo-fence versions and who each site applies to.
        // S1.63c (CR-143, R-830): the segregation-of-duties rules and their append-only findings.
        // S1.64b (CR-145): location evidence of phone punches, the location notices and their acknowledgements.
        // S1.64c (CR-150): the purpose register of location data and the viewers' acceptable-use acknowledgements.
        // S1.67a (CR-151): field tasks part a, eight tables (types, templates, tasks, assignees, checkpoints, activity, submissions, field duty assignments).
        // S1.77a (CR-140, R-784): the push relay's six control-plane tables (licences, installations, nonces, usage, deliveries, registration windows).
        // S1.67b (CR-154): the reminders already raised for a task and an assignee (hrm.task_reminders).
        // S1.73a instalment 2 (CR-149): the job catalogue (hrm.jobs, hrm.job_versions) ID cards (hrm.id_cards) and bulk updates (hrm.bulk_updates, hrm.bulk_update_items) and restructures (hrm.restructures, hrm.restructure_steps).
        // S1.66b (CR-148): recruitment part b, ten tables (pipelines, stages, stage history, interviews, panels, scorecard templates, scorecards, ratings, assessments, reference checks).
        // S1.66c (CR-160): recruitment part c, five tables (offers, offer lines, requisition hires, talent pools, pool members); S1.73a: the job catalogue and bulk updates; S1.72a: five case tables.
        // S1.73b (CR-165): leave restrictions (hrm.leave_restrictions) and the buddies of new hires (hrm.onboarding_buddies).
        // S1.74a (CR-164): cp.tenant_moves, cp.licence_revocations (used from S1.74a2), aud.archives, iam.security_alert_rules, cfg.field_classifications.
        // S1.66d (CR-167): one more table, the recorded cost of a hire (hrm.requisition_costs).
        // S1.72b (CR-166): the anonymous reporters' codes, the actions an outcome proposes and the held case exports.
        // S1.74a2 review M4 (R-1389): the field-key versions each process holds (iam.field_key_hosts).
        // S1.75c (CR-179): loan change requests (hrm.loan_change_requests) and HR's loan installment adjustments (hrm.loan_adjustments).
        // S1.72c (CR-174): eleven helpdesk and knowledge-base tables.
        // S1.73c, S1.73d (CR-175): ten tables (calibration adjustments, talent placements, feedback, check-ins, improvement plans and items, headcount plans and lines, critical roles, successors).
        // S1.72c instalment 2 (CR-180): eight announcement, poll and survey tables and two holding tables.
        // S1.74b (CR-178): the pack versions each customer database runs (cp.tenant_pack_versions).
        // S1.74b2 (CR-182): webhooks, three tables (itg.webhook_endpoints, itg.webhook_deliveries, itg.webhook_attempts).
        // S1.74c (CR-187): ownership links, fiscal calendars and periods (org.company_relationships, org.fiscal_calendars, org.fiscal_periods).
        // S1.74c-r2: exchange rate types and rates.
        // S1.74c (387, and 389 with doc.printers and doc.print_jobs) and S1.74b2 (CR-182): itg.portable_exports.
        // S1.81a (CR-199 Part A): field journey assignments, the employees they name, and who was covered on each day (review M1).
        // S1.82a (CR-201): the early salary releases and their append-only ledger.
        Assert.Contains(design, t => t.Schema == "hrm" && t.Name == "early_salary_releases");
        Assert.Contains(design, t => t.Schema == "hrm" && t.Name == "early_salary_transactions");
        // S1.74d (CR-200): itg.file_exchanges, itg.file_exchange_runs and itg.connector_events.
        Assert.Contains(design, t => t.Schema == "hrm" && t.Name == "field_journeys");
        Assert.Contains(design, t => t.Schema == "hrm" && t.Name == "field_journey_members");
        Assert.Contains(design, t => t.Schema == "hrm" && t.Name == "field_journey_days");
        Assert.Contains(design, t => t.Schema == "hrm" && t.Name == "field_journey_day_people");
        // S1.75d: card statements and their lines, travel requests, their legs and the advance ledger.
        // S1.75b: the approved rate of a pay period.
        // S1.91: the home page set-up of a role.
        // S1.90 (CR-216): six tables of project timesheets.
        // G11 (CR-234): the rules of repeating tasks and their runs.
        // G21 (CR-241): the PINs of the shared check-in screen.
        Assert.Equal(426, design.Count);
        Assert.Contains(design, t => t.Schema == "hrm" && t.Name == "kiosk_pins");
        // G19 (CR-238): cp.tenant_offboardings, a customer who leaves.
        Assert.Contains(design, t => t.Schema == "cp" && t.Name == "tenant_offboardings");
        Assert.Equal(2, design.Count(t => t.Schema == "hrm" && t.Name.StartsWith("task_recurrence", StringComparison.Ordinal)));
        Assert.Equal(6, design.Count(t => t.Schema == "hrm" && t.Name.StartsWith("timesheet", StringComparison.Ordinal)));
        // S1.81b (CR-199 Part B): the ten tables of work-time trails (hrm-trails.yaml).
        Assert.Equal(10, design.Count(t => t.Schema == "hrm" && t.Name.StartsWith("trail_", StringComparison.Ordinal)));
        Assert.Contains(design, t => t.Schema == "iam" && t.Name == "field_key_hosts");
        Assert.Contains(design, t => t.Schema == "hrm" && t.Name == "case_notes");
        Assert.Contains(design, t => t.Schema == "cp" && t.Name == "push_relay_licences");
        Assert.Contains(design, t => t.Schema == "cp" && t.Name == "push_relay_windows");
        Assert.Contains(design, t => t.Schema == "hrm" && t.Name == "location_purposes");
        Assert.Contains(design, t => t.Schema == "hrm" && t.Name == "location_use_acknowledgements");
        Assert.Contains(design, t => t.Schema == "iam" && t.Name == "sod_rules");
        Assert.Contains(design, t => t.Schema == "iam" && t.Name == "sod_findings");
        Assert.Contains(design, t => t.Schema == "hrm" && t.Name == "location_evidence");
        Assert.Contains(design, t => t.Schema == "hrm" && t.Name == "tasks");
        Assert.Contains(design, t => t.Schema == "hrm" && t.Name == "field_duty_assignments");
        Assert.Contains(design, t => t.Schema == "hrm" && t.Name == "geo_fences");
        Assert.Contains(design, t => t.Schema == "itg" && t.Name == "client_actions");
        Assert.Contains(design, t => t.Schema == "ntf" && t.Name == "push_tokens");
        Assert.Contains(design, t => t.Schema == "iam" && t.Name == "devices");
        Assert.Contains(design, t => t.Schema == "cp" && t.Name == "fleet_runs");
        Assert.Contains(design, t => t.Schema == "cp" && t.Name == "support_grants");
        Assert.Contains(design, t => t.Schema == "iam" && t.Name == "support_grant_mirrors");
        Assert.Contains(design, t => t.Schema == "cp" && t.Name == "fleet_run_tenants");
        Assert.Contains(design, t => t.Schema == "hrm" && t.Name == "candidates");
        Assert.Contains(design, t => t.Schema == "hrm" && t.Name == "public_rate_windows");
        Assert.Contains(design, t => t.Schema == "hrm" && t.Name == "attendance_month_totals");
        Assert.Contains(design, t => t.Schema == "hrm" && t.Name == "privacy_requests");
        Assert.Contains(design, t => t.Schema == "hrm" && t.Name == "company_contributions");
        Assert.Contains(design, t => t.Schema == "hrm" && t.Name == "taxpayer_class_records");
        Assert.Contains(design, t => t.Schema == "cp" && t.Name == "platform_credentials");
        Assert.Contains(design, t => t.Schema == "cp" && t.Name == "platform_mfa_devices");
        Assert.Contains(design, t => t.Schema == "cp" && t.Name == "platform_sessions");
        Assert.Contains(design, t => t.Schema == "cp" && t.Name == "platform_tokens");
        Assert.Contains(design, t => t.Schema == "iam" && t.Name == "api_client_usage");
        Assert.Contains(design, t => t.Schema == "iam" && t.Name == "api_client_windows");
        Assert.Contains(design, t => t.Schema == "hrm" && t.Name == "strength_exceptions");
        Assert.Contains(design, t => t.Schema == "itg" && t.Name == "import_batch_rows");
        Assert.Contains(design, t => t.Schema == "cfg" && t.Name == "form_drafts");
        Assert.Contains(design, t => t.Schema == "hrm" && t.Name == "attendance_penalties");
        Assert.Contains(design, t => t.Schema == "itg" && t.Name == "import_batch_rows");
        Assert.Contains(design, t => t.Schema == "hrm" && t.Name == "person_duplicate_cases");
        Assert.Contains(design, t => t.Schema == "cfg" && t.Name == "saved_views");
        Assert.Contains(design, t => t.Schema == "iam" && t.Name == "trusted_devices");
        Assert.Contains(design, t => t.Schema == "cp" && t.Name == "schema_history");
        Assert.Contains(design, t => t.Schema == "cfg" && t.Name == "config_versions");
        Assert.Contains(design, t => t.Schema == "cp" && t.Name == "audit_anchors");
        Assert.Contains(design, t => t.Schema == "iam" && t.Name == "one_time_tokens");
        Assert.Contains(design, t => t.Schema == "iam" && t.Name == "mfa_recovery_codes");
        Assert.Contains(design, t => t.Schema == "iam" && t.Name == "user_group_roles");
        Assert.Equal(35, design.Count(t => t.Database == "control_plane")); // G19 added cp.tenant_offboardings; S1.74b added cp.tenant_pack_versions; S1.74a added cp.tenant_moves and cp.licence_revocations; 15 before S1.17a, which added the four platform sign-in tables, S1.17b two more, S1.63a the two fleet tables, S1.63b the masking profiles and support grants, and S1.77a the six push relay tables
        Assert.Equal(24, MigratedDatabases.Catalog.Tables.Count(t => t.Name is "outbox_messages" or "inbox_messages"));
    }

    [Fact]
    public async Task D50_migrations_create_every_table_on_an_empty_database()
    {
        var ct = TestContext.Current.CancellationToken;
        foreach (var database in new[] { "tenant", "control_plane" })
        {
            var live = (await db.SnapshotAsync(database, ct)).Tables.Select(t => t.FullName).Order(StringComparer.Ordinal);
            var expected = MigratedDatabases.Catalog.Tables.Where(t => t.Database == database).Select(t => t.FullName).Order(StringComparer.Ordinal);
            Assert.Equal(expected, live);
        }
    }

    [Fact]
    public async Task D50_applying_the_migrations_again_changes_nothing()
    {
        // No earlier release exists yet, so the "previous release" case is a database already at release 1.0.
        var ct = TestContext.Current.CancellationToken;
        var before = await db.SnapshotAsync("tenant", ct);
        await SqlScriptRunner.ApplyAsync(db.TenantConnectionString, MigratedDatabases.TenantScripts, ct);
        var after = await db.SnapshotAsync("tenant", ct);
        Assert.Equal(DictionaryWriterText(before), DictionaryWriterText(after));

        var cpBefore = await db.SnapshotAsync("control_plane", ct);
        await SqlScriptRunner.ApplyAsync(db.ControlPlaneConnectionString, MigratedDatabases.ControlPlaneScripts, ct);
        Assert.Equal(DictionaryWriterText(cpBefore), DictionaryWriterText(await db.SnapshotAsync("control_plane", ct)));
    }

    private static string DictionaryWriterText(CatalogSnapshot snapshot) =>
        DictionaryWriter.Render(Generator.LoadModel(MigratedDatabases.Root), snapshot, snapshot);

    [Theory]
    [MemberData(nameof(AllTables))]
    public async Task D50_table_matches_the_data_design(string key)
    {
        var expected = Find(key);
        var snapshot = await db.SnapshotAsync(expected.Database, TestContext.Current.CancellationToken);
        var live = snapshot.Tables.SingleOrDefault(t => t.FullName == expected.FullName);
        Assert.NotNull(live);

        Assert.Equal(expected.Columns.Select(c => (c.Name, c.Type, c.NotNull)), live.Columns.Select(c => (c.Name, c.Type, c.NotNull)));
        Assert.Equal(expected.PartitionColumn is not null, live.IsPartitioned);

        var expectedNames = new[] { "pk_" + expected.Name }
            .Concat(expected.Uniques).Concat(expected.Checks).Concat(expected.Exclusions)
            .Concat(expected.ForeignKeys.Select(f => f.Name)).Concat(expected.Indexes)
            .Order(StringComparer.Ordinal);
        var liveNames = live.Constraints.Select(c => c.Name).Concat(live.Indexes.Select(i => i.Name)).Order(StringComparer.Ordinal);
        Assert.Equal(expectedNames, liveNames);

        var pk = Assert.Single(live.Constraints, c => c.Kind == 'p');
        Assert.Equal($"PRIMARY KEY ({string.Join(", ", expected.PrimaryKey)})", pk.Definition);
        foreach (var fk in expected.ForeignKeys)
        {
            var definition = Assert.Single(live.Constraints, c => c.Name == fk.Name).Definition;
            Assert.Equal($"FOREIGN KEY ({string.Join(", ", fk.Columns)}) REFERENCES {fk.Target}({string.Join(", ", fk.TargetColumns)})", definition);
        }

        Assert.Equal(expected.Triggers.Order(StringComparer.Ordinal), live.Triggers.Select(t => t.Name).Order(StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(AllTables))]
    public async Task D50_table_accepts_a_minimal_valid_row(string key)
    {
        var table = Find(key);
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await db.OpenAsync(table.Database, ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var rows = new RowFactory(connection, transaction, MigratedDatabases.Catalog);

        var values = await rows.InsertAsync(table, null, ct);

        Assert.NotEmpty(values);
        await transaction.RollbackAsync(ct);
    }

    [Theory]
    [MemberData(nameof(AppendOnlyTables))]
    [Trait("Invariant", "3")]
    public async Task README_rule7_append_only_table_refuses_update_and_delete(string key)
    {
        var table = Find(key);
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await db.OpenAsync(table.Database, ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var values = await new RowFactory(connection, transaction, MigratedDatabases.Catalog).InsertAsync(table, null, ct);
        var id = values["id"];

        await AssertRefusedAsync(connection, transaction, $"update {table.FullName} set created_by = gen_random_uuid() where id = @id", id, ct);
        await AssertRefusedAsync(connection, transaction, $"delete from {table.FullName} where id = @id", id, ct);
        await AssertRefusedAsync(connection, transaction, $"truncate {table.FullName} cascade", null, ct);

        foreach (var column in table.AppendOnlyUpdatable)
        {
            // The documented exception (iam.sessions): the session service may still update these columns.
            await ExecuteAsync(connection, transaction, $"update {table.FullName} set {column} = {column} where id = @id", id, ct);
        }

        await transaction.RollbackAsync(ct);
    }

    [Theory]
    [MemberData(nameof(EffectiveDatedTables))]
    [Trait("Invariant", "5")]
    public async Task R06_effective_dated_table_refuses_overlapping_periods(string key)
    {
        var table = Find(key);
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await db.OpenAsync(table.Database, ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var factory = new RowFactory(connection, transaction, MigratedDatabases.Catalog);
        var overrides = ExclusionStatus.TryGetValue(table.FullName, out var status) ? new Dictionary<string, object?> { ["status"] = status } : null;
        var first = await factory.InsertAsync(table, overrides, ct);

        // Same business key and same open-ended period; everything else (id, codes, other references) fresh.
        var exclusionName = table.Exclusions.Single(e => e.StartsWith("ex_" + table.Name, StringComparison.Ordinal) && !ListedExclusions.Contains(e));
        var keyColumns = await ExclusionColumnsAsync(connection, table, exclusionName, ct);
        var copy = keyColumns.Append("valid_from").Append("valid_to").Append("company_id")
            .Distinct().Where(first.ContainsKey).ToDictionary(c => c, c => first[c], StringComparer.Ordinal);
        if (status is not null)
        {
            copy["status"] = status;
        }

        await using (var savepoint = connection.CreateCommand())
        {
            savepoint.Transaction = transaction;
            savepoint.CommandText = "savepoint overlap";
            await savepoint.ExecuteNonQueryAsync(ct);
        }

        var error = await Assert.ThrowsAsync<PostgresException>(() => factory.InsertAsync(table, copy, ct));
        Assert.Equal(PostgresErrorCodes.ExclusionViolation, error.SqlState);
        Assert.Equal(exclusionName, error.ConstraintName);
        await transaction.RollbackAsync(ct);
    }

    /// <summary>Exclusions listed in table checks (not from effective dating), excluded from the overlap test above.</summary>
    private static readonly HashSet<string> ListedExclusions = ["ex_pay_periods_pay_group_id_dates", "ex_statutory_table_rows_table_id_key_bounds", "ex_pay_run_employees_employment_id_period", "ex_attendance_periods_pay_group_id_period"];

    /// <summary>hrm.policy_versions: the exclusion applies only where status &lt;&gt; 'draft' (rules.yaml), so use an active version.</summary>
    private static readonly Dictionary<string, string> ExclusionStatus = new(StringComparer.Ordinal) { ["hrm.policy_versions"] = "active" };

    /// <summary>Plain columns named in the exclusion constraint, plus the columns a generated key column is computed from.</summary>
    private static async Task<IReadOnlyList<string>> ExclusionColumnsAsync(NpgsqlConnection connection, ExpectedTable table, string exclusion, CancellationToken ct)
    {
        var snapshot = await CatalogReader.ReadAsync(connection, ct);
        var live = snapshot.Tables.Single(t => t.FullName == table.FullName);
        var definition = live.Constraints.Single(c => c.Name == exclusion).Definition;
        var names = new List<string>();
        foreach (var column in live.Columns)
        {
            if (!Regex.IsMatch(definition, $@"\b{column.Name}\b") || column.Name is "valid_from" or "valid_to")
            {
                continue;
            }

            if (column.Generated is { } expression)
            {
                names.AddRange(live.Columns.Where(c => c.Generated is null && Regex.IsMatch(expression, $@"\b{c.Name}\b")).Select(c => c.Name));
            }
            else
            {
                names.Add(column.Name);
            }
        }

        return names;
    }

    [Fact]
    [Trait("Invariant", "9")]
    public async Task Invariant9_every_table_has_a_primary_key_and_every_foreign_key_an_index()
    {
        var ct = TestContext.Current.CancellationToken;
        var problems = new List<string>();
        foreach (var database in new[] { "tenant", "control_plane" })
        {
            await using var connection = await db.OpenAsync(database, ct);
            problems.AddRange(await QueryAsync(connection, """
                select n.nspname || '.' || c.relname from pg_class c join pg_namespace n on n.oid = c.relnamespace
                where c.relkind in ('r','p') and not c.relispartition and n.nspname not in ('pg_catalog','information_schema','public')
                  and not exists (select 1 from pg_constraint k where k.conrelid = c.oid and k.contype = 'p')
                """, ct));
            problems.AddRange(await QueryAsync(connection, """
                select k.conrelid::regclass::text || ' ' || k.conname from pg_constraint k join pg_class c on c.oid = k.conrelid
                where k.contype = 'f' and not c.relispartition
                  and not exists (
                    select 1 from pg_index i
                    where i.indrelid = k.conrelid and i.indpred is null
                      and (i.indkey::int2[])[0:array_length(k.conkey, 1) - 1] = k.conkey)
                """, ct));
        }

        Assert.True(problems.Count == 0, "Missing primary key or foreign-key index: " + string.Join(", ", problems));
    }

    [Fact]
    [Trait("Invariant", "8")]
    public async Task Invariant8_no_foreign_key_from_the_kernel_into_a_business_module()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await db.OpenAsync("tenant", ct);
        var crossing = await QueryAsync(connection, """
            select k.conrelid::regclass::text || ' -> ' || k.confrelid::regclass::text
            from pg_constraint k join pg_class c on c.oid = k.conrelid join pg_namespace n on n.oid = c.relnamespace
            join pg_class t on t.oid = k.confrelid join pg_namespace tn on tn.oid = t.relnamespace
            where k.contype = 'f' and n.nspname <> 'hrm' and tn.nspname = 'hrm'
            """, ct);
        Assert.Empty(crossing);
    }

    [Fact]
    public async Task D47_no_customer_database_table_has_a_tenant_id_column()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await db.OpenAsync("tenant", ct);
        Assert.Empty(await QueryAsync(connection, "select table_schema || '.' || table_name from information_schema.columns where column_name = 'tenant_id'", ct));
    }

    [Fact]
    public async Task S102_placeholders_in_the_database_match_the_register()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await db.OpenAsync("tenant", ct);
        var live = await QueryAsync(connection, "select n.nspname || '.' || p.proname from pg_proc p join pg_namespace n on n.oid = p.pronamespace where p.proname like 'todo\\_%' order by 1", ct);
        var expected = MigratedDatabases.Catalog.Stubs.Select(s => s.Schema + "." + s.Function).Order(StringComparer.Ordinal);
        Assert.Equal(expected, live);

        // A placeholder enforces nothing: calling it must fail loudly rather than pretend.
        var stub = MigratedDatabases.Catalog.Stubs[0];
        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, null, $"select {stub.Schema}.{stub.Function}()", null, ct));
        Assert.Equal(SqlEmitter.StubSqlState, error.SqlState);
    }

    [Fact]
    public async Task S102_committed_data_dictionary_matches_the_live_database()
    {
        var ct = TestContext.Current.CancellationToken;
        var text = DictionaryWriter.Render(Generator.LoadModel(MigratedDatabases.Root), await db.SnapshotAsync("tenant", ct), await db.SnapshotAsync("control_plane", ct));
        var committed = await File.ReadAllTextAsync(Path.Combine(MigratedDatabases.Root, DictionaryWriter.RelativePath), ct);
        Assert.True(text == committed, "docs/data-design/generated/data-dictionary.md is out of date: run `dotnet run --project tools/Erp.CodeGen -- dictionary --connection \"$ERP_TEST_PG\"`.");
    }

    private static async Task AssertRefusedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, object? id, CancellationToken ct)
    {
        await ExecuteAsync(connection, transaction, "savepoint guard", null, ct);
        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, transaction, sql, id, ct));
        Assert.Equal(SqlEmitter.AppendOnlySqlState, error.SqlState);
        await ExecuteAsync(connection, transaction, "rollback to savepoint guard", null, ct);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, object? id, CancellationToken ct)
    {
#pragma warning disable CA2100 // Statements built from generated catalogue names only.
        await using var command = new NpgsqlCommand(sql, connection, transaction);
#pragma warning restore CA2100
        if (id is not null)
        {
            command.Parameters.AddWithValue("id", id);
        }

        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<List<string>> QueryAsync(NpgsqlConnection connection, string sql, CancellationToken ct)
    {
#pragma warning disable CA2100 // Fixed catalogue queries.
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        await using var reader = await command.ExecuteReaderAsync(ct);
        var list = new List<string>();
        while (await reader.ReadAsync(ct))
        {
            list.Add(reader.GetString(0));
        }

        return list;
    }
}
