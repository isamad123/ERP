namespace Erp.Hrm.Contracts.Trails;

/// <summary>
/// Permissions of work-time trails (slice S1.81b, CR-199 Part B; R-1934, R-1941). Assigning, configuring and looking are three different rights. A person's own notice, answer and trail use
/// <c>hrm.attendance.punch</c>, as their own punches do. No support grant, executive, payroll or auditor role holds any of them in the baseline.
/// </summary>
public static class TrailPermissions
{
    /// <summary>
    /// One person's trail of one day with its positions, after the acceptable use and with a purpose; only HR Admin in the baseline. The code does not end in <c>.read</c> on purpose: a role that
    /// takes every <c>hrm.*.read</c>, as the shipped auditor does, must never receive it (R-1941).
    /// </summary>
    public const string Read = "hrm.trails.read_person";

    /// <summary>The trails of people below the viewer, as much as the company's trail rules show the viewer's role (R-1949); the baseline's line manager. The permission alone shows nothing: a role without a line in the rules sees nobody.</summary>
    public const string ReadTeam = "hrm.trails.read_team";

    /// <summary>Who may be recorded: making, changing and ending assignments, and approving another person's.</summary>
    public const string Assign = "hrm.trails.assign";

    /// <summary>The company's trail rules, its protected people and its notice; also the record of the legal review and switching trails off.</summary>
    public const string Configure = "hrm.trails.configure";

    public static IReadOnlyList<string> HandWritten { get; } = [Read, ReadTeam, Assign, Configure];
}

/// <summary>Codes the trails share with the kernel, the jobs and the phone (slice S1.81b).</summary>
public static class TrailNames
{
    /// <summary>The licence key (R-1945).</summary>
    public const string Entitlement = "hrm.field_trails";

    /// <summary>The phone's one way to send points (<c>Access/mobile-commands.json</c>).</summary>
    public const string PointsCommand = "hrm.trail.points";

    /// <summary>The purpose a position is sealed under.</summary>
    public const string PositionPurpose = "hrm.trail_points.position";

    /// <summary>The held change of an assignment that needs a second person (R-1933).</summary>
    public const string AssignKind = "hrm.trail.assign";

    /// <summary>The held change of rules that keep positions longer than a year or loosen a safeguard (R-1934).</summary>
    public const string PolicyKind = "hrm.trail.policy_change";

    public const string CloseJob = "hrm.trail_sessions_close";
    public const string PurgeJob = "hrm.trail_purge";

    /// <summary>The consumer that ends a session when the phone's sign-in ends or the phone is blocked or revoked (R-1937, R-1946).</summary>
    public const string DeviceEndsConsumer = "hrm.trail_device_ends";

    /// <summary>The consumer that ends a session when a hire or a move ends the person's cover (X1, R-3336).</summary>
    public const string CoverEndsConsumer = "hrm.trail_cover_ends";

    /// <summary>The export type of one person's trail of one day (R-1943).</summary>
    public const string ExportCode = "hrm.trail_day";
}
