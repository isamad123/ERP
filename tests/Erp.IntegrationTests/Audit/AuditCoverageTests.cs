using System.Reflection;
using System.Security.Cryptography;
using Erp.BuildingBlocks.Application.Audit;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Entities;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Infrastructure.Generated;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Infrastructure;
using Erp.Kernel.Infrastructure.Audit;
using Erp.Kernel.Infrastructure.Generated;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.IntegrationTests.Audit;

/// <summary>
/// Slice S1.07 Q4 (CR-026): every audited table writes its change-log entries for create, update and delete through the
/// EF change tracker, and every table the data design opts out writes none. One theory row per table of the audit
/// catalogue, run in a transaction that is rolled back, against a migrated database.
/// </summary>
[Collection(MigratedDatabaseGroup.Name)]
public sealed class AuditCoverageTests(MigratedDatabases db)
{
    private static readonly AuditCatalog Catalog = new([.. KernelAuditCatalog.All, .. HrmAuditCatalog.All]);

    private static readonly Dictionary<string, string> NeverDeletedRetire = new(StringComparer.Ordinal)
    {
        ["hrm.pay_period_rates"] = "update hrm.pay_period_rates set superseded_at = now() where id = $1", // S1.75b: one live rate per period and currency
        // S1.74c: one current rate per type, pair and date, so the original is superseded first (the one change of a rate).
        ["ref.exchange_rates"] = "update ref.exchange_rates set superseded_at = now() where id = $1",
        ["hrm.payment_batches"] = "update hrm.payment_batches set status = 'cancelled' where id = $1",
        ["hrm.payment_lines"] = "update hrm.payment_lines set status = 'failed' where id = $1",
        ["hrm.payslips"] = "update hrm.payslips set status = 'superseded', superseded_at = now() where id = $1", // S1.40b: one current payslip per result
        ["hrm.final_settlements"] = "update hrm.final_settlements set status = 'cancelled', cancelled_at = now(), cancel_reason = 'TEST' where id = $1", // S1.43: one live settlement per employment
        ["hrm.early_salary_releases"] = "update hrm.early_salary_releases set status = 'cancelled' where id = $1", // S1.82a: one live release per employment and period
        ["hrm.tax_elections"] = "update hrm.tax_elections set status = 'withdrawn' where id = $1", // S1.54d: one live election per employment, tax year and kind
        ["hrm.parallel_runs"] = "update hrm.parallel_runs set status = 'superseded', superseded_at = now() where id = $1", // S1.62a: a copy is the next version of the pay run's comparison
        // S1.64a: one version in force per site and boundary where not withdrawn, so the original is withdrawn first (the one change its rules allow).
        ["hrm.geo_fences"] = "update hrm.geo_fences set withdrawn_at = now(), withdrawn_by = gen_random_uuid() where id = $1",
        // S1.81b: a version of a trail assignment is withdrawn, so the copy (its next version) does not overlap it.
        ["hrm.trail_assignments"] = "update hrm.trail_assignments set withdrawn_at = now(), withdrawn_by = gen_random_uuid() where id = $1",
        // S1.81a: a version of a field journey assignment that has begun is ended, never withdrawn (R-1996); the copy is its next version and starts after that end.
        ["hrm.field_journeys"] = "update hrm.field_journeys set valid_to = current_date + 2 where id = $1",
        // S1.67a: one active assignee row per task and employment, so the original is ended first (as removing an assignee does).
        ["hrm.task_assignees"] = "update hrm.task_assignees set active = false, ended_at = now() where id = $1",
        // S1.72a: one live membership per case, user and role, so the original is removed first (the one change of a membership its rules allow besides the declaration);
        // one active version of a case type per code, so the original is superseded first.
        ["hrm.case_members"] = "update hrm.case_members set removed_at = now(), removed_by = gen_random_uuid() where id = $1",
        ["hrm.case_types"] = "update hrm.case_types set status = 'superseded' where id = $1",
        // S1.72b: one live proposed action per decision note, so the original is superseded first (as an appeal supersedes it).
        ["hrm.case_actions"] = "update hrm.case_actions set status = 'superseded', resolved_at = now(), resolved_by = gen_random_uuid() where id = $1",
        // S1.74a: one class in force per field, so the original is ended first (the one change its rules allow).
        // The person who ends it is a user (foreign key): the system user is written first, as provisioning would (the migrated test database has no users).
        ["cfg.field_classifications"] = $"""
            with u as (insert into iam.users (id, username, email, display_name, language, time_zone, is_system, status, created_at, created_by, updated_at, updated_by)
                       values ('{Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId}', 'system', 'system@erp.invalid', 'System', 'en', 'Asia/Karachi', true, 'active', now(), '{Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId}', now(), '{Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId}')
                       on conflict do nothing)
            update cfg.field_classifications set ended_at = now(), ended_by = '{Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId}' where id = $1
            """,
        // S1.66a: one application per candidate and posting, so the copy is the application of a copy of the candidate (its id with the first four digits 'cccc', its own e-mail hash).
        // S1.66b: one card per interview and interviewer, so the copy is the card of a copy of the interview (its id with the first four digits 'cccc').
        // S1.73a: one card in force per employment (the original is ended as the card rules allow); one item per batch and employment, so the copy is the item of a copy of the
        // batch (its id with the first four digits 'cccc'); a job version is ended the day after it starts and the copy is the next version from that day.
        // S1.73b: one active buddy per new hire, so the original is ended first (as naming another buddy does).
        ["hrm.onboarding_buddies"] = "update hrm.onboarding_buddies set status = 'ended', ended_on = assigned_on, end_reason = 'TEST', row_version = row_version + 1 where id = $1",
        ["hrm.id_cards"] = "update hrm.id_cards set status = 'revoked', ended_at = now(), ended_by = gen_random_uuid(), end_reason = 'TEST', row_version = row_version + 1 where id = $1",
        ["hrm.bulk_update_items"] = """
            insert into hrm.bulk_updates
            select r.* from hrm.bulk_updates b join hrm.bulk_update_items i on i.bulk_update_id = b.id,
                 lateral jsonb_populate_record(null::hrm.bulk_updates, to_jsonb(b) || jsonb_build_object('id', overlay(b.id::text placing 'cccc' from 1 for 4)::uuid)) r
            where i.id = $1
            """,
        ["hrm.job_versions"] = "update hrm.job_versions set valid_to = valid_from + 1 where id = $1",
        ["hrm.scorecards"] = """
            insert into hrm.interviews
            select r.* from hrm.interviews i join hrm.scorecards s on s.interview_id = i.id,
                 lateral jsonb_populate_record(null::hrm.interviews, to_jsonb(i) || jsonb_build_object('id', overlay(i.id::text placing 'cccc' from 1 for 4)::uuid)) r
            where s.id = $1
            """,
        // S1.66c: an offer is never deleted and a copy is the next version of its application, so the original is first moved aside the way a withdrawal does (draft to superseded).
        ["hrm.offers"] = "update hrm.offers set status = 'superseded' where id = $1",
        ["hrm.applications"] = """
            insert into hrm.candidates
            select r.* from hrm.candidates c join hrm.applications a on a.candidate_id = c.id,
                 lateral jsonb_populate_record(null::hrm.candidates, to_jsonb(c) || jsonb_build_object('id', overlay(c.id::text placing 'cccc' from 1 for 4)::uuid, 'email_hash', '\x' || md5(c.id::text), 'email', 'copy-' || c.email)) r
            where a.id = $1
            """,
    };

    // A table whose rules accept no single-column change: the one update they allow, made through EF so its change-log entry is written (S1.39b: a hold is only
    // released, with who and when, by somebody other than its holder).
    private static readonly Dictionary<string, (string Column, Func<object?, object?> Value)[]> AllowedUpdate = new(StringComparer.Ordinal)
    {
        // S1.81b: a trail assignment changes only by an earlier last day, its ending or its withdrawal (tg_trail_assignments_rules).
        ["hrm.trail_assignments"] = [("valid_to", _ => new DateOnly(2089, 1, 1))],
        // S1.81a: what a version says never changes; its end may be set (R-1916, R-1996). The row under test starts on 2100-01-01.
        ["hrm.field_journeys"] = [("valid_to", _ => new DateOnly(2100, 6, 1))],
        ["hrm.salary_holds"] = [("status", _ => "released"), ("released_at", _ => new DateTimeOffset(2026, 1, 15, 0, 0, 0, TimeSpan.Zero)), ("released_by", _ => Guid.CreateVersion7())],
        // S1.72a: a membership changes only by its declaration or its removal (tg_case_members_rules); a type version only by its status (tg_case_types_rules).
        ["hrm.case_members"] = [("declared_no_conflict_at", _ => new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero))],
        ["hrm.case_types"] = [("status", _ => "retired")],
        ["ref.exchange_rates"] = [("superseded_at", _ => new DateTimeOffset(2026, 1, 15, 0, 0, 0, TimeSpan.Zero))],
        // S1.75b (R-2064): the approved rate of a pay period is only ever superseded.
        ["hrm.pay_period_rates"] = [("superseded_at", _ => new DateTimeOffset(2026, 1, 15, 0, 0, 0, TimeSpan.Zero))],
        // S1.74a (FR-ADM-SEC-05): an administrator's field class only ever changes by being ended, both columns together (rules.yaml cfg.tg_field_classifications_rules).
        ["cfg.field_classifications"] = [("ended_at", _ => new DateTimeOffset(2026, 1, 15, 0, 0, 0, TimeSpan.Zero)), ("ended_by", _ => Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId)],
    };

    /// <summary>A table that only links two records has no column of its own to change: its update names another record of the same company, made for it (S1.90: who may book on a project).</summary>
    private static readonly Dictionary<string, (string Column, string Target)> LinkUpdate = new(StringComparer.Ordinal)
    {
        ["hrm.timesheet_project_members"] = ("employment_id", "hrm.employments"),
    };

    /// <summary>Tables whose rows accept no change at all, ever: a change is a new row, whose create entry is the record (S1.81b: a version of the trail rules, tg_trail_policies_frozen).</summary>
    private static readonly HashSet<string> FrozenTables = new(StringComparer.Ordinal) { "hrm.trail_policies" };

    public static TheoryData<string> AuditedTables()
    {
        var data = new TheoryData<string>();
        foreach (var t in Catalog.All.Where(t => t.Audited && typeof(IEntity).IsAssignableFrom(t.EntityType)).OrderBy(t => t.Table, StringComparer.Ordinal))
        {
            data.Add(t.Table);
        }

        return data;
    }

    [Fact]
    public void FR_KRN_AUD_01_S107_Q4_every_table_is_audited_or_says_why_not()
    {
        var all = Catalog.All.ToList();
        Assert.True(all.Count > 200, $"only {all.Count} tables in the audit catalogue");
        Assert.All(all.Where(t => !t.Audited), t => Assert.False(string.IsNullOrWhiteSpace(t.Reason), t.Table));
        Assert.All(all.Where(t => t.Audited), t => Assert.NotNull(t.KeyColumn));
        Assert.All(all.Where(t => t.Table.StartsWith("aud.", StringComparison.Ordinal) || t.Table.EndsWith("outbox_messages", StringComparison.Ordinal)), t => Assert.False(t.Audited, t.Table));
        TestContext.Current.SendDiagnosticMessage($"{all.Count(t => t.Audited)} audited tables, {all.Count(t => !t.Audited)} opted out with a reason");
    }

    [Theory]
    [MemberData(nameof(AuditedTables))]
    public async Task FR_KRN_AUD_01_S107_Q4_create_update_and_delete_write_their_entries(string table)
    {
        var ct = TestContext.Current.CancellationToken;
        var audited = Catalog.Find(table)!;
        await using var connection = await db.OpenAsync("tenant", ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var expected = MigratedDatabases.Catalog.Tables.Single(t => t.Database == "tenant" && t.FullName == table);
        var row = await new RowFactory(connection, tx, MigratedDatabases.Catalog, 500_000).InsertAsync(expected, null, ct);
        var id = (Guid)row[audited.KeyColumn!]!;

        using var services = Services();
        await using var context = Context(audited, connection, services);
        await context.Database.UseTransactionAsync(tx, ct);

        // Read the row as EF sees it, remove it with SQL, then create it again through EF. A row that others already point
        // at (a company and its default branch) is copied instead: new id, text values made unique.
        var entity = await Find(context, audited, id, ct);
        context.ChangeTracker.Clear();
        await tx.SaveAsync("audit_create", ct);
        try
        {
            if (audited.NeverDeleted)
            {
                // A table the database never lets anyone delete from (design key never_deleted): the row is copied instead of removed and re-created. The original is first
                // moved to a state the live-row unique keys ignore (a payment batch cancelled, a payment line failed), as the database's own rules allow.
                throw new PostgresException("never deleted", "ERROR", "ERROR", PostgresErrorCodes.ForeignKeyViolation);
            }

            await Exec(connection, tx, $"delete from {table} where {audited.KeyColumn} = $1", ct, id);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            await tx.RollbackAsync("audit_create", ct);
            if (audited.NeverDeleted && NeverDeletedRetire.TryGetValue(table, out var retire))
            {
                await Exec(connection, tx, retire, ct, id);
            }

            id = Copy(context, entity, audited, expected);
        }

        context.Add(entity);
        await context.SaveChangesAsync(ct);
        Assert.Equal(1, await Count(connection, tx, table, id, "create", ct));

        // Update: the first column change the table's rules accept (savepoint per attempt).
        var updated = await TryUpdateAsync(context, connection, tx, audited, id, ct);
        if (FrozenTables.Contains(table))
        {
            Assert.True(updated is null, $"{table}: a row was changed ({updated})"); // every column was tried and refused by the database
            Assert.Equal(0, await Count(connection, tx, table, id, null, ct, actions: ["update", "status"]));
        }
        else
        {
            Assert.True(updated is not null, $"{table}: no column could be changed to exercise an update");
            Assert.Equal(1, await Count(connection, tx, table, id, null, ct, actions: ["update", "status"]));
        }

        if (audited.NeverDeleted)
        {
            // The database refuses every delete of this table (FR-XM-05): nothing is removed and no delete entry exists.
            context.ChangeTracker.Clear();
            var refused = await Assert.ThrowsAnyAsync<Exception>(() => Exec(connection, tx, $"delete from {table} where {audited.KeyColumn} = $1", ct, id));
            Assert.Contains("never deleted", refused.ToString(), StringComparison.OrdinalIgnoreCase);
            await tx.RollbackAsync(ct);
            return;
        }

        // Delete: soft delete for master data, otherwise a real delete.
        context.ChangeTracker.Clear();
        var current = await Find(context, audited, id, ct);
        if (current is ISoftDeletable soft)
        {
            soft.IsDeleted = true;
            soft.DeletedAt = DateTimeOffset.UtcNow;
        }
        else
        {
            context.Remove(current);
        }

        await context.SaveChangesAsync(ct);
        Assert.Equal(1, await Count(connection, tx, table, id, "delete", ct));
        await tx.RollbackAsync(ct);
    }

    [Fact]
    public async Task FR_KRN_AUD_01_S107_Q4_a_table_that_opts_out_writes_no_entry()
    {
        var ct = TestContext.Current.CancellationToken;
        var audited = Catalog.Find("job.runs")!;
        Assert.False(audited.Audited);
        await using var connection = await db.OpenAsync("tenant", ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var expected = MigratedDatabases.Catalog.Tables.Single(t => t.Database == "tenant" && t.FullName == "job.runs");
        var row = await new RowFactory(connection, tx, MigratedDatabases.Catalog, 600_000).InsertAsync(expected, null, ct);
        using var services = Services();
        await using var context = Context(audited, connection, services);
        await context.Database.UseTransactionAsync(tx, ct);
        var entity = await Find(context, audited, (Guid)row["id"]!, ct);
        context.ChangeTracker.Clear();
        await Exec(connection, tx, "delete from job.runs where id = $1", ct, row["id"]);
        context.Add(entity);
        await context.SaveChangesAsync(ct);
        Assert.Equal(0, await Count(connection, tx, "job.runs", (Guid)row["id"]!, null, ct));
        await tx.RollbackAsync(ct);
    }

    private static async Task<string?> TryUpdateAsync(DbContext context, NpgsqlConnection connection, NpgsqlTransaction tx, AuditedTable audited, Guid id, CancellationToken ct)
    {
        string[] skipped = ["id", "created_at", "created_by", "updated_at", "updated_by", "row_version", "deleted_at", "deleted_by", "is_deleted", "company_id"];
        context.ChangeTracker.Clear();
        if (AllowedUpdate.TryGetValue(audited.Table, out var together))
        {
            var held = await Find(context, audited, id, ct);
            foreach (var (columnName, value) in together)
            {
                var property = context.Entry(held).Properties.Single(p => p.Metadata.GetColumnName() == columnName);
                property.CurrentValue = value(property.CurrentValue);
            }

            await context.SaveChangesAsync(ct);
            return together[0].Column;
        }

        if (LinkUpdate.TryGetValue(audited.Table, out var link))
        {
            var linked = await Find(context, audited, id, ct);
            var target = MigratedDatabases.Catalog.Tables.Single(t => t.Database == "tenant" && t.FullName == link.Target);
            var company = context.Entry(linked).Properties.Single(p => p.Metadata.GetColumnName() == "company_id").CurrentValue;
            var other = await new RowFactory(connection, tx, MigratedDatabases.Catalog, 510_000, company).InsertAsync(target, null, ct);
            context.Entry(linked).Properties.Single(p => p.Metadata.GetColumnName() == link.Column).CurrentValue = other["id"];
            await context.SaveChangesAsync(ct);
            return link.Column;
        }

        var probe = await Find(context, audited, id, ct);
        var candidates = context.Entry(probe).Properties
            .Where(p => !skipped.Contains(p.Metadata.GetColumnName()) && !p.Metadata.IsPrimaryKey() && !p.Metadata.IsForeignKey() && p.Metadata.ValueGenerated == Microsoft.EntityFrameworkCore.Metadata.ValueGenerated.Never)
            .Select(p => p.Metadata.Name).ToList();
        // Each other value of an enum is tried in turn (S1.39a: a retroactive adjustment's rules allow only pending to cancelled), then any other column.
        var attempts = new List<(string Name, int Choice)>();
        foreach (var name in candidates)
        {
            var column = ExpectedColumns(audited).FirstOrDefault(c => c.Name == context.Model.FindEntityType(probe.GetType())!.FindProperty(name)!.GetColumnName());
            attempts.AddRange(Enumerable.Range(0, Math.Max(1, column?.EnumValues.Count ?? 0)).Select(i => (name, i)));
        }

        foreach (var (name, choice) in attempts)
        {
            context.ChangeTracker.Clear();
            var entity = await Find(context, audited, id, ct);
            var property = context.Entry(entity).Property(name);
            var column = ExpectedColumns(audited).FirstOrDefault(c => c.Name == property.Metadata.GetColumnName());
            var next = column is { EnumValues.Count: > 0 }
                ? column.EnumValues.Where(v => !Equals(v, property.CurrentValue)).Skip(choice).FirstOrDefault()
                : Changed(property.Metadata.ClrType, property.CurrentValue);
            if (next is null)
            {
                continue;
            }

            await tx.SaveAsync("audit_update", ct);
            property.CurrentValue = next;
            try
            {
                await context.SaveChangesAsync(ct);
                return name;
            }
            catch (DbUpdateException)
            {
                await tx.RollbackAsync("audit_update", ct);
            }
        }

        return null;
    }

    private static IReadOnlyList<Erp.CodeGen.Emit.ExpectedColumn> ExpectedColumns(AuditedTable table) =>
        MigratedDatabases.Catalog.Tables.Single(t => t.Database == "tenant" && t.FullName == table.Table).Columns;

    /// <summary>Turns the loaded entity into a new row: a new key and its non-enum text values made unique.</summary>
    private static Guid Copy(DbContext context, object entity, AuditedTable table, Erp.CodeGen.Emit.ExpectedTable expected)
    {
        var entry = context.Entry(entity);
        var id = Guid.CreateVersion7();
        foreach (var property in entry.Properties)
        {
            var column = expected.Columns.FirstOrDefault(c => c.Name == property.Metadata.GetColumnName());
            if (property.Metadata.GetColumnName() == table.KeyColumn)
            {
                property.CurrentValue = id;
            }
            else if (table.Table == "hrm.payslips" && property.Metadata.Name == "Version" && property.CurrentValue is int version)
            {
                property.CurrentValue = version + 1; // S1.40b: a copy of a payslip is its next version (unique per result)
            }
            else if (table.Table == "hrm.parallel_runs" && property.Metadata.Name == "VersionNo" && property.CurrentValue is int number)
            {
                property.CurrentValue = number + 1; // S1.62a: unique per pay run
            }
            else if (table.Table == "hrm.applications" && property.Metadata.Name == "CandidateId" && property.CurrentValue is Guid candidate)
            {
                // S1.66a: the copy of the candidate NeverDeletedRetire made (unique per candidate and posting).
                property.CurrentValue = Guid.Parse("cccc" + candidate.ToString()[4..]);
            }
            else if (table.Table == "hrm.scorecards" && property.Metadata.Name == "InterviewId" && property.CurrentValue is Guid interview)
            {
                property.CurrentValue = Guid.Parse("cccc" + interview.ToString()[4..]); // S1.66b: the copy of the interview NeverDeletedRetire made (one card per interview and interviewer)
            }
            else if (table.Table == "hrm.offers" && property.Metadata.Name == "Version" && property.CurrentValue is int offerVersion)
            {
                property.CurrentValue = offerVersion + 1; // S1.66c: a copy of an offer is its next version (unique per application)
            }
            else if (table.Table == "hrm.bulk_update_items" && property.Metadata.Name == "BulkUpdateId" && property.CurrentValue is Guid batch)
            {
                property.CurrentValue = Guid.Parse("cccc" + batch.ToString()[4..]); // S1.73a: the copy of the batch NeverDeletedRetire made
            }
            else if (table.Table == "hrm.job_versions" && property.Metadata.Name == "VersionNo" && property.CurrentValue is int jobVersion)
            {
                property.CurrentValue = jobVersion + 1; // S1.73a: unique per job
            }
            else if (table.Table == "hrm.job_versions" && property.Metadata.Name == "ValidFrom" && property.CurrentValue is DateOnly jobFrom)
            {
                property.CurrentValue = jobFrom.AddDays(1); // S1.73a: the next version starts the day the earlier one ends
            }
            else if (table.Table == "hrm.job_versions" && property.Metadata.Name == "ValidTo")
            {
                property.CurrentValue = null;
            }
            else if (table.Table == "hrm.field_journeys" && property.Metadata.Name == "ValidFrom")
            {
                property.CurrentValue = new DateOnly(2100, 1, 1); // S1.81a: the next version starts after the earlier one ends
            }
            else if (table.Table == "hrm.field_journeys" && property.Metadata.Name == "ValidTo")
            {
                property.CurrentValue = null;
            }
            else if (table.Table == "hrm.timesheets" && property.Metadata.Name is ("WeekStart" or "WeekEnd") && property.CurrentValue is DateOnly weekDay)
            {
                property.CurrentValue = weekDay.AddDays(7); // S1.90: a day stands in one week of the person, so the copy is the person's next week
            }
            else if (table.Table == "hrm.attendance_sites" && property.Metadata.Name == "LocationId")
            {
                property.CurrentValue = Guid.CreateVersion7(); // S1.64a: one site per location (plain uuid, no foreign key: D-10)
            }
            else if (table.Table is "hrm.geo_fences" or "hrm.field_journeys" && property.Metadata.Name == "VersionNo" && property.CurrentValue is int fenceVersion)
            {
                property.CurrentValue = fenceVersion + 1; // S1.64a: unique per site, boundary and version
            }
            else if (table.Table is "hrm.trail_assignments" or "hrm.trail_policies" && property.Metadata.Name == "VersionNo" && property.CurrentValue is int trailVersion)
            {
                property.CurrentValue = trailVersion + 1; // S1.81b: unique per assignment and per company
            }
            else if (table.Table == "hrm.task_submissions" && property.Metadata.Name == "RevisionNo" && property.CurrentValue is int revision)
            {
                property.CurrentValue = revision + 1; // S1.67a: a copy of a submission is its next revision (unique per task)
            }
            else if (table.Table == "hrm.requisitions" && property.Metadata.Name == "RequisitionNo")
            {
                // S1.66a: a draft has no number (ck_requisitions_rules); the copy stays a draft without one.
            }
            else if (property.CurrentValue is string text && column is { EnumValues.Count: 0, Kind: "Text" or "Code" } && !property.Metadata.IsForeignKey())
            {
                property.CurrentValue = text.Length >= 30 ? text[..30] + "c" : text + "c";
            }
        }

        entry.State = EntityState.Detached;
        return id;
    }

    private static object? Changed(Type type, object? current)
    {
        var t = Nullable.GetUnderlyingType(type) ?? type;
        return t switch
        {
            _ when t == typeof(System.Text.Json.JsonDocument) => current is System.Text.Json.JsonDocument { RootElement.ValueKind: System.Text.Json.JsonValueKind.Object } doc
                ? System.Text.Json.JsonDocument.Parse(System.Text.Json.Nodes.JsonNode.Parse(doc.RootElement.GetRawText())!.AsObject().Also(o => o["audit_test"] = true).ToJsonString())
                : current is null ? System.Text.Json.JsonDocument.Parse("{}") : null,
            _ when t == typeof(bool) => current is bool b ? !b : true,
            _ when t == typeof(string) => current is string s ? (s.Length > 1 ? s[..^1] + (s[^1] == 'x' ? "y" : "x") : "ax") : "audit test",
            _ when t == typeof(int) => current is int i ? i + 1 : 1,
            _ when t == typeof(long) => current is long l ? l + 1 : 1L,
            _ when t == typeof(decimal) => current is decimal d ? d + 1 : 1m,
            _ when t == typeof(DateOnly) => current is DateOnly day ? day.AddDays(1) : new DateOnly(2026, 2, 1),
            _ when t == typeof(DateTimeOffset) => current is DateTimeOffset at ? at.AddMinutes(1) : new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero),
            _ => null,
        };
    }

    private static ServiceProvider Services()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IClock>(new TestClock());
        services.AddSingleton<IAuditContext>(new SystemAuditContext());
        services.AddSingleton<IFieldEncryptorProvider>(new FixedKey());
        services.AddKernelAudit([.. KernelAuditCatalog.All, .. HrmAuditCatalog.All]);
        return services.BuildServiceProvider();
    }

    private static DbContext Context(AuditedTable table, NpgsqlConnection connection, ServiceProvider services)
    {
        var hrm = table.Table.StartsWith("hrm.", StringComparison.Ordinal);
        DbContextOptionsBuilder Options(DbContextOptionsBuilder b) => b.UseNpgsql(connection).UseApplicationServiceProvider(services).UseErpAudit(services);
        return hrm
            ? new HrmDbContext((DbContextOptions<HrmDbContext>)Options(new DbContextOptionsBuilder<HrmDbContext>()).Options)
            : new KernelDbContext((DbContextOptions<KernelDbContext>)Options(new DbContextOptionsBuilder<KernelDbContext>()).Options);
    }

    private static async Task<object> Find(DbContext context, AuditedTable table, Guid id, CancellationToken ct)
    {
        var entityType = context.Model.FindEntityType(table.EntityType)!;
        var key = entityType.GetProperties().First(p => p.GetColumnName() == table.KeyColumn);
        var method = typeof(AuditCoverageTests).GetMethod(nameof(FindTyped), BindingFlags.NonPublic | BindingFlags.Static)!.MakeGenericMethod(table.EntityType);
        return await (Task<object>)method.Invoke(null, [context, key.Name, id, ct])!;
    }

    private static async Task<object> FindTyped<T>(DbContext context, string keyProperty, Guid id, CancellationToken ct)
        where T : class =>
        await context.Set<T>().FirstAsync(e => EF.Property<Guid>(e, keyProperty) == id, ct);

    private static async Task<long> Count(NpgsqlConnection c, NpgsqlTransaction tx, string table, Guid id, string? action, CancellationToken ct, string[]? actions = null)
    {
        await using var command = new NpgsqlCommand("select count(*) from aud.change_log where entity_type = $1 and entity_id = $2 and action = any($3)", c, tx);
        command.Parameters.Add(new NpgsqlParameter { Value = table });
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        command.Parameters.Add(new NpgsqlParameter { Value = actions ?? (action is null ? ["create", "update", "status", "delete"] : [action]) });
        return (long)(await command.ExecuteScalarAsync(ct))!;
    }

    private static async Task Exec(NpgsqlConnection c, NpgsqlTransaction tx, string sql, CancellationToken ct, params object?[] values)
    {
#pragma warning disable CA2100 // test SQL text built from catalogue table names
        await using var command = new NpgsqlCommand(sql, c, tx);
#pragma warning restore CA2100
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value ?? DBNull.Value });
        }

        await command.ExecuteNonQueryAsync(ct);
    }

    private sealed class FixedKey : IFieldEncryptorProvider
    {
        private readonly AesGcmFieldEncryptor _key = new(RandomNumberGenerator.GetBytes(32), 1);

        public ValueTask<IFieldEncryptor> GetAsync(CancellationToken cancellationToken) => ValueTask.FromResult<IFieldEncryptor>(_key);
    }
}

internal static class JsonObjectExtensions
{
    public static System.Text.Json.Nodes.JsonObject Also(this System.Text.Json.Nodes.JsonObject value, Action<System.Text.Json.Nodes.JsonObject> change)
    {
        change(value);
        return value;
    }
}
