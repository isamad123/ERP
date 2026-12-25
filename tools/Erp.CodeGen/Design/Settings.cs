namespace Erp.CodeGen.Design;

/// <summary>tools/Erp.CodeGen/codegen-settings.yaml.</summary>
public sealed class Settings
{
    public required string Release { get; init; }

    public required string MigrationDate { get; init; }

    /// <summary>
    /// Release 1.1 (slice S1.61a, CR-133): the migration files of slices from <see cref="LaterReleaseFromSlice"/> on are dated
    /// <see cref="LaterReleaseMigrationDate"/>, so every 1.1 file sorts after every 1.0 file (the 1.0 sequence band is nearly full).
    /// </summary>
    public string? LaterReleaseMigrationDate { get; init; }

    public int LaterReleaseFromSlice { get; init; } = int.MaxValue;

    /// <summary>1.1 slices whose files were merged with the 1.0 date before the 1.1 date rule existed: they keep it (a merged migration is never renamed).</summary>
    public IReadOnlyList<string> ReleaseOneDateKept { get; init; } = [];

    /// <summary>Release 1.2 (S1.80a, CR-197): the same rule once more, for slices from <see cref="ReleaseTwelveFromSlice"/> on and those named in <see cref="ReleaseTwelveSlices"/>.</summary>
    public string? ReleaseTwelveMigrationDate { get; init; }

    public int ReleaseTwelveFromSlice { get; init; } = int.MaxValue;

    /// <summary>Slices with an earlier number that are made in Release 1.2: a part moved to it (S1.74d) or a revision of a 1.0 or 1.1 slice (S1.07-r2). A named slice takes its revisions along (R-1890).</summary>
    public IReadOnlyList<string> ReleaseTwelveSlices { get; init; } = [];

    public required DateOnly PartitionsFrom { get; init; }

    public required DateOnly PartitionsTo { get; init; }

    public required IReadOnlyList<string> KernelSchemas { get; init; }

    public required IReadOnlyList<string> HrmSchemas { get; init; }

    public required IReadOnlyList<string> ControlPlaneSchemas { get; init; }

    public required IReadOnlySet<string> ApiExcluded { get; init; }

    public IEnumerable<string> TenantSchemas => KernelSchemas.Concat(HrmSchemas);

    public string ModuleOf(string schema) =>
        KernelSchemas.Contains(schema) ? "kernel"
        : HrmSchemas.Contains(schema) ? "hrm"
        : ControlPlaneSchemas.Contains(schema) ? "controlplane"
        : throw new DesignException(schema, "schema is not listed in codegen-settings.yaml");

    public static Settings Load(string path)
    {
        var map = YamlNode.Map(YamlNode.Load(path), path);
        string Get(string key) => YamlNode.Text(map[key], key);
        return new Settings
        {
            Release = Get("release"),
            MigrationDate = Get("migration_date"),
            LaterReleaseMigrationDate = map.TryGetValue("migration_date_1_1", out var later) ? YamlNode.Text(later, "migration_date_1_1") : null,
            ReleaseOneDateKept = map.TryGetValue("migration_date_1_0_kept", out var kept) ? YamlNode.Texts(kept, "migration_date_1_0_kept") : [],
            LaterReleaseFromSlice = map.TryGetValue("migration_date_1_1_from_slice", out var from) ? int.Parse(YamlNode.Text(from, "migration_date_1_1_from_slice"), System.Globalization.CultureInfo.InvariantCulture) : int.MaxValue,
            ReleaseTwelveMigrationDate = map.TryGetValue("migration_date_1_2", out var twelve) ? YamlNode.Text(twelve, "migration_date_1_2") : null,
            ReleaseTwelveFromSlice = map.TryGetValue("migration_date_1_2_from_slice", out var fromTwelve) ? int.Parse(YamlNode.Text(fromTwelve, "migration_date_1_2_from_slice"), System.Globalization.CultureInfo.InvariantCulture) : int.MaxValue,
            ReleaseTwelveSlices = map.TryGetValue("migration_date_1_2_slices", out var named) ? YamlNode.Texts(named, "migration_date_1_2_slices") : [],
            PartitionsFrom = DateOnly.ParseExact(Get("partitions_from") + "-01", "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            PartitionsTo = DateOnly.ParseExact(Get("partitions_to") + "-01", "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            KernelSchemas = YamlNode.Texts(map["kernel_schemas"], "kernel_schemas"),
            HrmSchemas = YamlNode.Texts(map["hrm_schemas"], "hrm_schemas"),
            ControlPlaneSchemas = YamlNode.Texts(map["control_plane_schemas"], "control_plane_schemas"),
            ApiExcluded = YamlNode.Texts(map["api_excluded"], "api_excluded").ToHashSet(StringComparer.Ordinal),
        };
    }
}
