namespace Erp.CodeGen.Design;

/// <summary>Cross-table checks run after loading. Every problem is reported together; nothing is generated if any exist.</summary>
public static class Validator
{
    public static void Validate(DesignModel model, RuleBook rules)
    {
        var problems = new List<string>();
        problems.AddRange(rules.UnusedEntries());

        foreach (var excluded in model.Settings.ApiExcluded.Where(e => !model.TryGetTable(e, out _)))
        {
            problems.Add($"codegen-settings.yaml api_excluded names unknown table {excluded}");
        }

        foreach (var table in model.Tables)
        {
            if (table.Partition is { } partition)
            {
                foreach (var unique in table.Uniques.Where(u => !u.Items.Contains(partition.Column)))
                {
                    problems.Add($"{table}: unique key {unique.Name} on a partitioned table must include {partition.Column} (README rule 8)");
                }
            }

            if (table.Database == DatabaseKind.Tenant && table.Columns.Exists(c => c.Name == "tenant_id"))
            {
                problems.Add($"{table}: tenant_id is not allowed in a customer database (D-47)");
            }

            problems.AddRange(LaterChangeProblems(model, table));
            problems.AddRange(AuditProblems(table));
        }

        // Document types of the numbering key (S1.08) are one registry for the whole customer database.
        foreach (var duplicate in model.Tables.SelectMany(t => t.Numbering).GroupBy(n => n.DocumentType, StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            problems.Add($"numbering document type {duplicate.Key} is declared more than once");
        }

        // Index and constraint names share one namespace per schema in PostgreSQL.
        foreach (var schema in model.Tables.GroupBy(t => (t.Database, t.Schema)))
        {
            var names = schema.SelectMany(t =>
                    t.Uniques.Select(u => u.Name)
                        .Concat(t.Indexes.Select(i => i.Name))
                        .Concat(t.Exclusions.Select(e => e.Name))
                        .Concat(t.Checks.Select(c => t.Name + "/" + c.Name))
                        .Concat(t.ForeignKeys.Select(f => t.Name + "/" + f.Name))
                        .Append("pk_" + t.Name))
                .GroupBy(n => n, StringComparer.Ordinal)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key);
            problems.AddRange(names.Select(n => $"schema {schema.Key.Schema}: object name {n} is generated twice"));

            var stubs = schema.SelectMany(t => t.Stubs).GroupBy(s => s.Name).Where(g => g.Count() > 1).Select(g => g.Key);
            problems.AddRange(stubs.Select(s => $"schema {schema.Key.Schema}: stub {s} defined twice"));
        }

        if (problems.Count > 0)
        {
            throw new DesignException("data design", Environment.NewLine + string.Join(Environment.NewLine, problems));
        }
    }

    /// <summary>
    /// Limits of the design migrations written for changes after the first migrations (added_in): expand only, and only
    /// shapes the generator can add to an existing database without guessing.
    /// </summary>
    private static IEnumerable<string> LaterChangeProblems(DesignModel model, Table table)
    {
        // hrm design files exist from S1.11a (the outbox retry columns); other modules have no migrations yet.
        if (table.ChangedIn.Any() && table.Module is not ("kernel" or "controlplane" or "hrm"))
        {
            yield return $"{table}: added_in is supported for kernel, hrm and control-plane tables only (other module design migrations are not built yet)";
        }

        // Control plane (S1.07 whole tables; S1.09b also optional columns, enum values and unique keys, CR-036, CR-039; S1.17a also
        // required columns made optional, the checks of added enum columns and indexes, CR-073 S1.17a detail: the same expand-only
        // statements as the kernel's design files).
        if (table.Database == DatabaseKind.ControlPlane && table.AddedIn is null
            && (table.Columns.Exists(c => c.AddedIn is not null && c.Required)
                || table.Checks.Exists(c => c.AddedIn is not null && !table.Columns.Exists(col => col.AddedIn == c.AddedIn)) || table.UpdatableAddedIn.Count > 0))
        {
            yield return $"{table}: on the control plane a table changed later may only gain optional columns, enum values, unique keys and indexes, and make required columns optional";
        }

        if (table.AddedIn is not null && table.Stubs.Count > 0)
        {
            yield return $"{table}: a table added later cannot carry placeholder rules";
        }

        if (table.AddedIn is null)
        {
            // A column added later may reference a table the same slice adds (S1.61a, CR-133: iam.sessions.device_id): its design migration creates the
            // table first and the key after it, so the frozen first migrations never name the later table.
            foreach (var fk in table.ForeignKeys.Where(f => model.TryGetTable(f.TargetTable, out var target) && target.AddedIn is not null && table.ForeignKeyAddedIn(f) != target.AddedIn))
            {
                yield return $"{table}: frozen table references {fk.TargetTable}, which is added later";
            }
        }

        foreach (var column in table.Columns.Where(c => c.AddedIn is not null))
        {
            // A table of a later slice may gain columns in a still later slice (S1.11b2), never in its own or an earlier one.
            if (table.AddedIn is not null && Emit.SqlEmitter.UpTo(model.Settings, column.AddedIn!, table.AddedIn))
            {
                yield return $"{table}.{column.Name}: column added_in must be a slice after the one that added the table";
            }

            // An optional enum, code or i18n column may come later with its own value check (NULL passes it, so existing rows
            // stay valid). A required column may come later only with a constant default, which PostgreSQL 11+ adds without
            // rewriting the table and which every existing row then satisfies (S1.09a, CR-036).
            if ((column.Required && column.Default is null) || (!column.Required && column.Default is not null) || column.IsGenerated
                || (column.Required && column.Kind is ColumnKind.Code or ColumnKind.I18n))
            {
                yield return $"{table}.{column.Name}: a column added later must be optional, or required with a constant default (bool, number or text), without generated value (expand only)";
            }

            // A required enum column may come later with one of its values as default (S1.11a, job.definitions.source): every
            // existing row takes the default, which passes the column's check added in the same file. Keys, indexes and
            // foreign keys on the column are allowed when the same slice adds them (S1.09b unique keys; S1.11a indexes and
            // foreign keys, CR-045), so its design migration creates them together.
            if (table.ForeignKeys.Exists(f => f.Columns.Contains(column.Name) && table.ForeignKeyAddedIn(f) != column.AddedIn) || table.Uniques.Exists(u => u.Items.Contains(column.Name) && u.AddedIn != column.AddedIn)
                || table.Indexes.Exists(i => i.Items.Contains(column.Name) && i.AddedIn != column.AddedIn) || table.Checks.Exists(c => c.AddedIn != column.AddedIn && c.Sql.Contains(column.Name, StringComparison.Ordinal)))
            {
                yield return $"{table}.{column.Name}: a column added later cannot have keys, indexes or checks yet, except ones the same slice adds (S1.09b, S1.11a)";
            }
        }

        foreach (var index in table.Indexes.Where(i => i.AddedIn is not null && (i.AddedIn == table.AddedIn || i.Where is not null)))
        {
            yield return $"{table}: index {index.Name} added later must be a plain index on an existing table";
        }

        // A numbered column is filled by the numbering service on create (S1.08), so it needs no default.
        foreach (var column in table.Columns.Where(c => c.ApiReadOnly && c.Required && c.Default is null && c.Name != "status" && !table.Numbering.Exists(n => n.Column == c.Name)))
        {
            yield return $"{table}.{column.Name}: api_read_only on a required column needs a database default";
        }

        if (table.PayWithoutClass && table.Columns.Exists(c => c.FieldClass == "salary"))
        {
            yield return $"{table}: holds_pay is for a table without a salary-class field; a table with one holds pay in any case";
        }

        // A withheld column is shown by nothing generated, so a class, a name mark or a filter on it would promise a rule that nobody applies (CR-213). With field_view a hand-written view applies the class (S1.93).
        if (table.OwnOnly && (table.NotOwn || !table.ScopeLocators.ContainsKey("user")))
        {
            yield return $"{table}: own_only needs the user column of scope and excludes not_own";
        }

        foreach (var column in table.Columns.Where(c => c.ApiWithheld && ((c.FieldClass is not null && !c.InFieldCatalogue) || c.IsName || c.IsSensitive || c.Name is "id" or "status" or "company_id" or "is_active"
            || table.ForeignKeys.Exists(f => f.Columns.Contains(c.Name)))))
        {
            yield return $"{table}.{column.Name}: api_withheld is for a plain column without a name mark or a foreign key, and with a field class only when field_view names it too";
        }
    }

    /// <summary>
    /// Audit keys (slice S1.07 Q4, CR-026): append-only tables and tables without a uuid key must say <c>audit: false</c>
    /// with a reason, so the list of tables the change log skips is visible and reviewed; personal and restricted fields
    /// need a person (directly or through an employment) whose key encrypts them (R-21).
    /// </summary>
    private static IEnumerable<string> AuditProblems(Table table)
    {
        if (table.Database != DatabaseKind.Tenant)
        {
            if (!table.Audited || table.AuditReason is not null)
            {
                yield return $"{table}: audit keys apply to customer-database tables only";
            }

            yield break;
        }

        if (!table.Audited)
        {
            yield break;
        }

        if (table.IsAppendOnly)
        {
            yield return $"{table}: append-only table must declare audit: false with audit_reason (the row itself is the record, S1.07 Q4)";
        }

        if (table.AuditKeyColumn is null)
        {
            yield return $"{table}: no uuid key column for the change log's entity_id; declare audit: false with audit_reason";
        }

        foreach (var column in table.Columns.Where(c => c.FieldClass is "personal" or "restricted"))
        {
            if (!column.HasNoSubject && !table.ScopeLocators.ContainsKey("person") && !table.ScopeLocators.ContainsKey("employment"))
            {
                yield return $"{table}.{column.Name}: field class {column.FieldClass} needs a person or employment scope locator (the data subject whose key encrypts it, R-21), or field_class_no_subject";
            }
        }
    }
}
