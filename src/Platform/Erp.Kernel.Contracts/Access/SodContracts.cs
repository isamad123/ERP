using Erp.BuildingBlocks.Contracts.Security;

namespace Erp.Kernel.Contracts.Access;

/// <summary>
/// Codes of segregation of duties (slice S1.63c, FR-KRN-IAM-15, FR-ADM-ROL-08; CR-143). A rule pairs two codes one person must not hold together (scope
/// <c>user</c>: permission codes) or must not both do to the same record (scope <c>document</c>: action codes, see <see cref="SodActions"/>). Rules are the
/// customer's data; the modules' shipped suggestions (<c>Access/sod-rules.json</c>) stay inactive until the customer adds them (R-830).
/// </summary>
public static class SodCodes
{
    /// <summary>The licence key of the rules' administration (D-24 catalogue). Rules already added are enforced whatever the licence (R-833).</summary>
    public const string Entitlement = "iam.sod";

    /// <summary>A block rule refuses the change or decision; the answer names the rules (<c>sod</c> in the problem's extensions).</summary>
    public const string ErrorConflict = "errors.access.sod_conflict";

    public const string ErrorCode = "errors.sod.code_invalid";
    public const string ErrorName = "errors.sod.name_required";
    public const string ErrorSeverity = "errors.sod.severity_invalid";
    public const string ErrorScope = "errors.sod.scope_invalid";
    public const string ErrorSide = "errors.sod.side_invalid";
    public const string ErrorSameSides = "errors.sod.same_sides";
    public const string ErrorUnknownPermission = "errors.sod.unknown_permission";
    public const string ErrorUnknownSuggestion = "errors.sod.unknown_suggestion";
    public const string ErrorExists = "errors.sod.rule_exists";
    public const string ErrorNotActive = "errors.sod.not_active";
    public const string ErrorDate = "errors.sod.date_invalid";
    public const string ErrorNoConflict = "errors.sod.no_conflict";

    public const string EventRuleAdded = "iam.sod_rule_added";
    public const string EventRuleChanged = "iam.sod_rule_changed";
    public const string EventRuleEnded = "iam.sod_rule_ended";
    public const string EventConflictAcknowledged = "iam.sod_conflict_acknowledged";

    /// <summary>The access-change kind of a rule change held for a second person (maker-checker, FR-KRN-IAM-14; Build item 16).</summary>
    public const string HeldKind = "iam.sod_rule.change";
}

/// <summary>
/// Action codes of scope <c>document</c> rules (R-831): <c>create:&lt;table&gt;</c> (the person created the record, from the change log),
/// <c>change:&lt;table&gt;</c> (created or changed it), <c>request:&lt;kind&gt;</c> (asked for an approval route or a held change of that kind about it),
/// <c>approve:&lt;kind&gt;</c> (approved a step of that route, or the held change). The record is the route's document or the held change's subject.
/// </summary>
public static class SodActions
{
    public const string Create = "create";
    public const string Change = "change";
    public const string Request = "request";
    public const string Approve = "approve";
}

/// <summary>Permissions of the segregation-of-duties screens (slice S1.63c): reading rules, findings and the conflict report; adding, changing and ending rules and acknowledging a conflict.</summary>
public static class SodPermissions
{
    public const string Read = "iam.sod.read";
    public const string Manage = "iam.sod.manage";

    public static IReadOnlyList<PermissionDefinition> All { get; } =
    [
        new(Read, "iam", "permissions.iam.sod.read", true),
        new(Manage, "iam", "permissions.iam.sod.manage", true),
    ];
}

/// <summary>Codes of temporary access (slice S1.63c, FR-KRN-IAM-16): a role given with an end date; it stops by the engine's date check, the job only tells people.</summary>
public static class TemporaryAccessCodes
{
    public const string ReminderJob = "kernel.temporary_access_reminders";
    public const string EventExpiring = "iam.temporary_access.expiring";
    public const string NoticeDaysSetting = "iam.temporary_access.notice_days";
}
