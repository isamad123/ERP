using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Contracts.Metadata;
using Erp.Kernel.Infrastructure.Identity;
using Erp.Kernel.Infrastructure.Org;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Metadata;

/// <summary>
/// Status models as data with a customer's tightening (FR-KRN-MET-30, R-1703). A module ships its model; a customer may only switch off a move a person
/// makes or make a reason or comment compulsory, so no rule ever adds a move or widens who may make one. Each replacement is in the change log.
/// </summary>
public sealed class StatusModelService(ITenantConnectionProvider tenant, IClock clock, ICurrentActor actor, IEnumerable<IStatusModelSource> sources) : IStatusModelAdministration, IStatusModelRules
{
    public const string Table = "cfg.status_model_rules";
    public const string Unknown = "errors.metadata.status_model_unknown";
    public const string RuleUnknown = "errors.metadata.status_rule_unknown";
    public const string RuleDuplicate = "errors.metadata.status_rule_duplicate";
    public const string RuleFixed = "errors.metadata.status_rule_fixed";
    public const string NoWayOut = "errors.metadata.status_rule_dead_end";
    public const string NoText = "errors.metadata.status_rule_no_text";

    public async Task<IReadOnlyList<StatusModelRule>> ReadAsync(string code, CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        return await RulesAsync(c, null, code, cancellationToken).ConfigureAwait(false);
    }

    public IReadOnlyList<StatusModelView> Definitions() => [.. sources.Select(s => View(s.Model, []))];

    public async Task<IReadOnlyList<StatusModelView>> ListAsync(CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var list = new List<StatusModelView>();
        foreach (var source in sources.OrderBy(s => s.Model.Code, StringComparer.Ordinal))
        {
            list.Add(View(source.Model, await RulesAsync(c, null, source.Model.Code, cancellationToken).ConfigureAwait(false)));
        }

        return list;
    }

    public async Task<StatusModelView?> GetAsync(string code, CancellationToken cancellationToken)
    {
        var model = sources.FirstOrDefault(s => s.Model.Code == code)?.Model;
        return model is null ? null : View(model, await ReadAsync(code, cancellationToken).ConfigureAwait(false));
    }

    public async Task<StatusModelView> SetAsync(string code, StatusModelRulesRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var model = sources.FirstOrDefault(s => s.Model.Code == code)?.Model ?? throw new MetadataRefusedException(404, Unknown);
        var rules = request.Rules ?? [];
        if (rules.Any(r => r is null || r.Action is null || r.From is null))
        {
            throw new MetadataRefusedException(400, RuleUnknown);
        }

        var seen = new HashSet<(string, string)>();
        foreach (var rule in rules)
        {
            var transition = model.Transitions.FirstOrDefault(t => t.Action == rule.Action && t.From == rule.From) ?? throw new MetadataRefusedException(400, RuleUnknown);
            if (!seen.Add((rule.Action, rule.From)))
            {
                throw new MetadataRefusedException(400, RuleDuplicate);
            }

            if (rule.Removed && transition.Fixed)
            {
                throw new MetadataRefusedException(400, RuleFixed);
            }

            if ((rule.ReasonRequired || rule.CommentRequired) && !transition.TakesText)
            {
                throw new MetadataRefusedException(400, NoText);
            }
        }

        // Every status a record can be in keeps a way to the end.
        var left = model.Transitions.Where(t => !rules.Any(r => r.Removed && r.Action == t.Action && r.From == t.From)).ToList();
        var reaches = new HashSet<string>(StringComparer.Ordinal) { model.Terminal };
        while (left.Where(t => reaches.Contains(t.To) && !reaches.Contains(t.From)).Select(t => t.From).ToList() is { Count: > 0 } more)
        {
            reaches.UnionWith(more);
        }

        if (model.Statuses.Any(s => !reaches.Contains(s)))
        {
            throw new MetadataRefusedException(400, NoWayOut);
        }

        var kept = rules.Where(r => r.Removed || r.ReasonRequired || r.CommentRequired).ToList();
        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(c, tx, "select pg_advisory_xact_lock(hashtext($1))", cancellationToken, Table + ":" + code).ConfigureAwait(false);
        var before = await RulesAsync(c, tx, code, cancellationToken).ConfigureAwait(false);
        if (request.Version != VersionOf(before))
        {
            throw new MetadataRefusedException(409, "errors.data.concurrency"); // somebody else replaced the rules meanwhile (review S1.74 part c1 L10)
        }

        await IdentityDb.ExecuteAsync(c, tx, "delete from cfg.status_model_rules where model_code = $1", cancellationToken, code).ConfigureAwait(false);
        foreach (var rule in kept)
        {
            await IdentityDb.ExecuteAsync(c, tx, """
                insert into cfg.status_model_rules (id, model_code, action, from_status, removed, reason_required, comment_required, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $8, $9)
                """, cancellationToken, Guid.CreateVersion7(now), code, rule.Action, rule.From, rule.Removed, rule.ReasonRequired, rule.CommentRequired, now, actor.UserId).ConfigureAwait(false);
        }

        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(Table + ":" + code)).AsSpan(0, 16)); // the rules of a model have no key of their own
        await OrganizationAdministrationService.WriteChangesAsync(c, tx, [OrganizationAdministrationService.Entry(Table, id, null, "update", now, actor.UserId,
            [("model", null, code, false), ("rules", JsonSerializer.Serialize(before), JsonSerializer.Serialize(kept), false)])], cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return View(model, kept);
    }

    private static StatusModelView View(StatusModelDefinition m, IReadOnlyList<StatusModelRule> rules) => new(m.Code, m.Module, m.Name, m.Statuses, m.Transitions, rules, VersionOf(rules));

    private static string VersionOf(IReadOnlyList<StatusModelRule> rules) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(rules.OrderBy(r => r.Action, StringComparer.Ordinal).ThenBy(r => r.From, StringComparer.Ordinal)))).AsSpan(0, 8));

    private static async Task<List<StatusModelRule>> RulesAsync(NpgsqlConnection c, NpgsqlTransaction? tx, string code, CancellationToken ct)
    {
        await using var command = IdentityDb.Command(c, tx, "select action, from_status, removed, reason_required, comment_required from cfg.status_model_rules where model_code = $1 order by action, from_status", code);
        await using var r = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var list = new List<StatusModelRule>();
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new StatusModelRule(r.GetString(0), r.GetString(1), r.GetBoolean(2), r.GetBoolean(3), r.GetBoolean(4)));
        }

        return list;
    }
}
