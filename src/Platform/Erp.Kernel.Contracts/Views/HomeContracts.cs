using Erp.BuildingBlocks.Contracts.Security;

namespace Erp.Kernel.Contracts.Views;

/// <summary>Permissions of the home page set-up per role (slice S1.91, CR-217; FR-HRM-SSP-06). Reading one's own home needs only <c>iam.self.manage</c>.</summary>
public static class HomeLayoutPermissions
{
    public const string Read = "cfg.home_layouts.read";
    public const string Update = "cfg.home_layouts.update";

    public static IReadOnlyList<PermissionDefinition> All { get; } =
    [
        new(Read, "cfg", "permissions.cfg.home_layouts.read", false),
        new(Update, "cfg", "permissions.cfg.home_layouts.update", false),
    ];
}

public static class HomeLayoutLimits
{
    public const int Tiles = 50;
    public const int Cards = 50;
    public const int Links = 8;
    public const int WelcomeLength = 500;

    /// <summary>The phone's card of work not yet sent to the server: a person must always see it, so no set-up hides it.</summary>
    public const string AlwaysShownCard = "pending_sync";
}

/// <summary>A web tile or phone card of the home page: its id and whether it shows. Those a set-up does not name follow the named ones.</summary>
public sealed record HomeTile(string Id, bool Shown = true);

/// <summary>Plain text in both languages; never HTML.</summary>
public sealed record HomeWelcome(string En, string Ur);

/// <summary>A change of a role's set-up. <paramref name="RowVersion"/> is absent only for a new one.</summary>
public sealed record HomeLayoutWrite(
    IReadOnlyList<HomeTile>? Tiles,
    IReadOnlyList<HomeTile>? Cards,
    IReadOnlyList<string>? Links,
    HomeWelcome? Welcome,
    string? Language,
    long? RowVersion);

/// <summary>A role in the wanted order, with the version of its set-up that the page showed.</summary>
public sealed record HomeOrderEntry(Guid RoleId, long RowVersion);

/// <summary>The wanted order; set-ups that are not listed follow in their present order.</summary>
public sealed record HomeOrderWrite(IReadOnlyList<HomeOrderEntry>? Roles);

public sealed record HomeLayoutItem(
    Guid RoleId,
    int Position,
    IReadOnlyList<HomeTile> Tiles,
    IReadOnlyList<HomeTile> Cards,
    IReadOnlyList<string> Links,
    HomeWelcome? Welcome,
    string? Language,
    long RowVersion);

public sealed record HomeRole(Guid Id, string Code, IReadOnlyDictionary<string, string> Name);

/// <summary>The administrator's page: the set-ups in the order of the roles, and every active role.</summary>
/// <remarks><c>MayChange</c>: a set-up reaches the people of every company, so only the right for all companies changes one.</remarks>
public sealed record HomeSetupView(IReadOnlyList<HomeLayoutItem> Layouts, IReadOnlyList<HomeRole> Roles, bool MayChange);

/// <summary>The set-up that applies to the signed-in person. It only arranges: a tile or link shows only when the person may use it.</summary>
public sealed record MyHomeLayout(
    HomeRole Role,
    IReadOnlyList<HomeTile> Tiles,
    IReadOnlyList<string> Links,
    HomeWelcome? Welcome);

public sealed record MyHomeView(MyHomeLayout? Layout);

public sealed record HomeOutcome(HomeSetupView? View, int Status, string? ErrorKey = null, string? Field = null);

public interface IHomeLayoutService
{
    Task<HomeSetupView> SetupAsync(CancellationToken cancellationToken);
    Task<HomeOutcome> SaveAsync(Guid roleId, HomeLayoutWrite write, CancellationToken cancellationToken);
    Task<HomeOutcome> ReorderAsync(HomeOrderWrite write, CancellationToken cancellationToken);
    Task<HomeOutcome> DeleteAsync(Guid roleId, long rowVersion, CancellationToken cancellationToken);
    Task<MyHomeView> MineAsync(CancellationToken cancellationToken);
}
