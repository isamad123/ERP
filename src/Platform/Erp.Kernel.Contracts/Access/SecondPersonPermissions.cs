namespace Erp.Kernel.Contracts.Access;

/// <summary>
/// Rights of a module that nobody gets without a second person (G35, CR-267, R-3948; additive): giving a role that holds one of them, to a person or a group, putting somebody into a group that has such a role and adding
/// one of them to a role wait for approval, also while the customer's setting <c>iam.maker_checker.sensitive_roles</c> is off and also when the giver holds the right. The module registers one instance in the API host.
/// </summary>
public sealed record SecondPersonPermissions(IReadOnlyCollection<string> Codes);
