namespace Erp.Kernel.Contracts.Access;

/// <summary>
/// The permissions a module leaves to a person who left (gap part G24, R-3861), one per module, registered in the hosts. They give nothing: of the roles the person still holds only these codes count, and
/// only over the person's own records. A module that names none leaves nothing.
/// </summary>
public sealed record LeaverPermissions(string Module, IReadOnlyList<string> Codes);
