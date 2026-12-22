using Erp.BuildingBlocks.Contracts.Security;

namespace Erp.Kernel.Contracts.Metadata;

/// <summary>Permissions of the status model rules (FR-KRN-MET-30).</summary>
public static class StatusModelPermissions
{
    public const string Read = "cfg.status_models.read";
    public const string Update = "cfg.status_models.update";

    public static IReadOnlyList<PermissionDefinition> All { get; } =
    [
        new(Read, "cfg", "permissions.cfg.status_models.read", false),
        new(Update, "cfg", "permissions.cfg.status_models.update", false),
    ];
}

/// <summary>
/// One transition of a module's status model. <see cref="Fixed"/> ones are made by the system or by an approval and can never be switched off. Only where
/// <see cref="TakesText"/> is true does the request carry a reason and a comment, so only there can a customer make one compulsory. The required flags
/// say what the module itself already asks for.
/// </summary>
public sealed record StatusTransition(string Action, string From, string To, bool Fixed, bool TakesText, bool ReasonRequired, bool CommentRequired);

/// <summary>A status model a module ships: its statuses, the ones a record ends in, and its transitions.</summary>
public sealed record StatusModelDefinition(string Code, string Module, IReadOnlyDictionary<string, string> Name, IReadOnlyList<string> Statuses,
    string Terminal, IReadOnlyList<StatusTransition> Transitions);

public interface IStatusModelSource
{
    StatusModelDefinition Model { get; }
}

/// <summary>A customer's tightening of one transition (R-1703): switch it off, or ask for a reason or a comment.</summary>
public sealed record StatusModelRule(string Action, string From, bool Removed, bool ReasonRequired, bool CommentRequired);

/// <summary>The rules in force, for the module that runs the model.</summary>
public interface IStatusModelRules
{
    Task<IReadOnlyList<StatusModelRule>> ReadAsync(string code, CancellationToken cancellationToken);
}

public sealed record StatusModelView(string Code, string Module, IReadOnlyDictionary<string, string> Name, IReadOnlyList<string> Statuses,
    IReadOnlyList<StatusTransition> Transitions, IReadOnlyList<StatusModelRule> Rules, string Version);

/// <summary>The rules that replace the ones in force; <see cref="Version"/> is the one read with them.</summary>
public sealed record StatusModelRulesRequest(IReadOnlyList<StatusModelRule> Rules, string? Version = null);

public interface IStatusModelAdministration
{
    IReadOnlyList<StatusModelView> Definitions();

    Task<IReadOnlyList<StatusModelView>> ListAsync(CancellationToken cancellationToken);

    Task<StatusModelView?> GetAsync(string code, CancellationToken cancellationToken);

    /// <summary>Replaces the rules of one model; refused when a rule is unknown, switches off a fixed move or leaves a status with no way to the end.</summary>
    Task<StatusModelView> SetAsync(string code, StatusModelRulesRequest request, CancellationToken cancellationToken);
}
