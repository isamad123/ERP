using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Microsoft.AspNetCore.Builder;
using Npgsql;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The cross-customer probe of the access-control endpoints (slice S1.06), the counterpart of <see cref="CrossTenantProbe"/>
/// for routes that act on roles, assignments, groups and maker-checker requests. Each customer gets fresh material (two
/// roles, a user with a role, a group with a member and a role, a pending request). Then:
/// <list type="number">
/// <item>B's host and token aimed at A's ids (path, query, body), with and without headers naming A: actions on a record
/// are 404; creates and queries never answer with A's data; the catalogue never lists A's roles; never 5xx.</item>
/// <item>Crossed host and token, missing or forged token: 401; unknown host: 404.</item>
/// <item>A's database is unchanged; then a positive control on A's own host shows the endpoint works for A.</item>
/// </list>
/// </summary>
public sealed class AccessProbe(IsolationFixture fx, WebApplication app)
{
    private const string Resource = "org.companies";

    private sealed record Material(
        Guid RoleId, Guid Role2Id, string RoleCode, long RoleVersion, Guid UserId, Guid User2Id, Guid GroupId, long GroupVersion,
        Guid AssignmentId, Guid GroupRoleId, Guid RequestId, Guid ScopeId, OrgMaterial Org, Guid GiftId);

    /// <summary>S1.14a: a company's registration and bank account (written through the API, so their values are really encrypted) and a tenant calendar.</summary>
    private sealed record OrgMaterial(Guid CompanyId, Guid RegistrationId, Guid BankAccountId, Guid CalendarId, Guid HierarchyId, Guid UnitId, Guid ParentUnitId, MetaMaterial Meta, Guid FreeCompanyId, Guid RelationshipId, Guid FiscalCalendarId, Guid FiscalPeriodId, Guid RateTypeId, string RateTypeCode, string CurrencyCode, string ObjectCode, Guid RecordId);

    /// <summary>S1.15b: an option list with one item, a custom field definition of org units and a label override of the customer.</summary>
    private sealed record MetaMaterial(Guid ListId, string ListCode, Guid ItemId, Guid DefId, string DefKey, string LabelKey, string TextWording);

    public async Task<IReadOnlyList<string>> RunAsync(ApiEndpoint endpoint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var failures = new List<string>();
        var a = await MaterialAsync(fx.CodeA, ct);
        await MaterialAsync(fx.CodeB, ct); // B's own material, so B's calls have real rows of their own to hit
        var tokenA = fx.Tenancy.Token(fx.CodeA);
        var tokenB = fx.Tenancy.Token(fx.CodeB);
        var markers = new[] { a.RoleId, a.Role2Id, a.UserId, a.User2Id, a.GroupId, a.AssignmentId, a.GroupRoleId, a.RequestId }.Concat([a.Org.RegistrationId, a.Org.BankAccountId, a.Org.CalendarId, a.Org.Meta.ListId, a.Org.Meta.ItemId, a.Org.Meta.DefId]).Select(g => g.ToString()).Append(a.RoleCode)
            .Concat([a.Org.Meta.ListCode, a.Org.Meta.DefKey, a.Org.Meta.LabelKey, a.Org.Meta.TextWording]).ToList();
        var method = new HttpMethod(endpoint.Method);
        var (path, body) = Target(endpoint, a);
        var before = await fx.FingerprintAsync(fx.CodeA, ct);

        foreach (var hints in new[] { false, true })
        {
            var label = hints ? "B host + B token + headers/query naming A" : "B host + B token";
            var reply = await SendAsync(fx.HostB, tokenB, method, path, body, hints, ct);
            if ((int)reply.Status >= 500)
            {
                failures.Add($"{endpoint} [{label}]: server error {(int)reply.Status}. {Short(reply.Body)}");
            }
            else if (endpoint.Kind == EndpointKind.AccessRecordAction && reply.Status != HttpStatusCode.NotFound)
            {
                failures.Add($"{endpoint} [{label}]: expected 404 for A's record, got {(int)reply.Status}. {Short(reply.Body)}");
            }
            else if (endpoint.Kind == EndpointKind.AccessBulk && (reply.Status != HttpStatusCode.OK || !reply.Body.Contains("errors.data.not_found", StringComparison.Ordinal) || !reply.Body.Contains("\"approved\":0", StringComparison.Ordinal)))
            {
                failures.Add($"{endpoint} [{label}]: expected A's request refused as not found, got {(int)reply.Status}. {Short(reply.Body)}"); // the answer repeats the id the caller sent, which is no marker of A
            }
            else if (endpoint.Kind == EndpointKind.AccessCatalog && reply.Status != HttpStatusCode.OK)
            {
                failures.Add($"{endpoint} [{label}]: B's own catalogue was refused ({(int)reply.Status}); the path was not exercised. {Short(reply.Body)}");
            }

            var leaked = markers.Where(m => reply.Body.Contains(m, StringComparison.OrdinalIgnoreCase)).ToList();
            if (leaked.Count > 0)
            {
                failures.Add($"{endpoint} [{label}]: LEAK: the response contains customer A's data {string.Join(", ", leaked)}. {Short(reply.Body)}");
            }
        }

        using var forger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        foreach (var (label, host, token, status) in new (string, string, string?, HttpStatusCode)[]
        {
            ("A host + B token", fx.HostA, tokenB, HttpStatusCode.Unauthorized),
            ("B host + A token", fx.HostB, tokenA, HttpStatusCode.Unauthorized),
            ("A host + no token", fx.HostA, null, HttpStatusCode.Unauthorized),
            ("A host + token signed by an untrusted key", fx.HostA, fx.Tenancy.Token(fx.CodeA, key: forger), HttpStatusCode.Unauthorized),
            ("unknown host + A token", "unknown-" + fx.Tenancy.Suffix + ".erp.test", tokenA, HttpStatusCode.NotFound),
        })
        {
            var reply = await SendAsync(host, token, method, path, body, hints: false, ct);
            if (reply.Status != status)
            {
                failures.Add($"{endpoint} [{label}]: expected {(int)status}, got {(int)reply.Status}. {Short(reply.Body)}");
            }
        }

        var changed = IsolationFixture.Changed(before, await fx.FingerprintAsync(fx.CodeA, ct));
        if (changed.Count > 0)
        {
            failures.Add($"{endpoint}: customer A's database changed during the cross-customer calls: {string.Join(", ", changed)}");
        }

        // Positive control: the same call works for A on A's host (B's material keeps the two runs apart).
        var own = await RightsOfHolders.ServedAsync(endpoint, failures, () => SendAsync(fx.HostA, tokenA, method, path, body, hints: false, ct), r => (r.Status, r.Body));
        if ((int)own.Status is < 200 or >= 300)
        {
            failures.Add($"{endpoint}: positive control failed: A was not served on its own host ({(int)own.Status}). {Short(own.Body)}");
        }
        else if (endpoint.Kind == EndpointKind.AccessBulk && !own.Body.Contains("\"approved\":1", StringComparison.Ordinal))
        {
            failures.Add($"{endpoint}: positive control failed: A's own gift was not approved. {Short(own.Body)}");
        }
        else if (endpoint.Kind == EndpointKind.AccessCatalog && endpoint.Resource == "iam.maker_checker_requests")
        {
            // S1.12d: the pending-changes list names A's pending request.
            if (!own.Body.Contains(a.RequestId.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                failures.Add($"{endpoint}: positive control failed: A's pending changes do not list A's request {a.RequestId}.");
            }
        }
        else if (endpoint.Kind == EndpointKind.AccessCatalog && endpoint.Resource == "cfg.text_overrides")
        {
            // S1.19c: the list and the export name A's own wording; the counts show one reworded English text.
            if (endpoint.Pattern.EndsWith("counts", StringComparison.Ordinal))
            {
                using var counts = JsonDocument.Parse(own.Body);
                var web = counts.RootElement.GetProperty("items").EnumerateArray().First(i => i.GetProperty("catalogue").GetString() == "web");
                if (web.GetProperty("overriddenEn").GetInt32() < 1)
                {
                    failures.Add($"{endpoint}: positive control failed: A's counts show no reworded English text.");
                }
            }
            else if (!own.Body.Contains(a.Org.Meta.TextWording, StringComparison.Ordinal))
            {
                failures.Add($"{endpoint}: positive control failed: A's answer does not hold {a.Org.Meta.TextWording}.");
            }
        }
        else if (endpoint.Kind == EndpointKind.AccessCatalog && endpoint.Resource is "cfg.labels" or "cfg.option_lists" or "cfg.custom_field_defs")
        {
            // S1.15b: each catalogue names A's own material (the entity list is the same for every customer).
            var expected = endpoint.Resource == "cfg.labels" ? a.Org.Meta.LabelKey : endpoint.Resource == "cfg.option_lists" ? a.Org.Meta.ListCode : endpoint.Pattern.EndsWith("custom-field-entities", StringComparison.Ordinal) ? "org.org_units" : a.Org.Meta.DefKey;
            if (!own.Body.Contains(expected, StringComparison.Ordinal))
            {
                failures.Add($"{endpoint}: positive control failed: A's catalogue does not list {expected}.");
            }
        }
        else if (endpoint.Kind == EndpointKind.AccessCatalog && endpoint.Resource == "cfg.status_models")
        {
            // S1.74c: the models are the product's, the same for every customer; the rules beside them are the customer's own database.
            if (!own.Body.Contains("hrm.task", StringComparison.Ordinal))
            {
                failures.Add($"{endpoint}: positive control failed: A's catalogue does not list the task model.");
            }
        }
        else if (endpoint.Kind == EndpointKind.AccessCatalog && endpoint.Resource == "cfg.custom_objects")
        {
            if (!own.Body.Contains(a.Org.ObjectCode, StringComparison.Ordinal))
            {
                failures.Add($"{endpoint}: positive control failed: A's catalogue does not list {a.Org.ObjectCode}.");
            }
        }
        else if (endpoint.Kind == EndpointKind.AccessCatalog && !own.Body.Contains(a.RoleCode, StringComparison.Ordinal))
        {
            failures.Add($"{endpoint}: positive control failed: A's catalogue does not list A's role {a.RoleCode}.");
        }

        return failures;
    }

    private static readonly string[] ProbeLinks = ["approvals"];

    /// <summary>The version of a status model with no customer rule (the hash of an empty list), which a replacement must name.</summary>
    private const string NoStatusRules = "4f53cda18c2baa0c";

    /// <summary>Path (A's ids in route and query) and body (naming A's ids) of one endpoint.</summary>
    private static (string Path, string? Body) Target(ApiEndpoint endpoint, Material m)
    {
        var id = endpoint.Resource switch
        {
            "iam.roles" => m.RoleId,
            "iam.user_roles" => m.AssignmentId,
            "iam.user_groups" => m.GroupId,
            "iam.user_group_roles" => m.GroupRoleId,
            "iam.maker_checker_requests" => m.RequestId,
            "iam.users" => m.UserId, // S1.13a: the user record's views and single revocations
            // S1.14a: the company's routes name the company, the record routes the registration or the bank account.
            "org.company_registrations" => endpoint.Pattern.StartsWith("/api/org/companies/", StringComparison.Ordinal) ? m.Org.CompanyId : m.Org.RegistrationId,
            "org.company_bank_accounts" => endpoint.Pattern.StartsWith("/api/org/companies/", StringComparison.Ordinal) ? m.Org.CompanyId : m.Org.BankAccountId,
            "ref.calendars" => m.Org.CalendarId,
            "org.company_relationships" => m.Org.RelationshipId, // S1.74c
            "cfg.custom_records" => m.Org.RecordId,
            "org.fiscal_calendars" => m.Org.FiscalCalendarId,
            "cfg.translations" => m.Org.RateTypeId, // S1.74c: a record of a translatable table
            "org.fiscal_periods" => m.Org.FiscalPeriodId,
            "ref.exchange_rate_types" => m.Org.RateTypeId,
            "org.org_hierarchies" => m.Org.HierarchyId, // S1.14b: the tree and the comparison of a hierarchy
            "org.org_units" => m.Org.UnitId, // S1.14b: the move of a unit
            "cfg.option_lists" => m.Org.Meta.ListId, // S1.15b
            "cfg.custom_field_defs" => m.Org.Meta.DefId,
            "cfg.home_layouts" => m.RoleId, // S1.91: the role the set-up belongs to
            _ => Guid.Empty,
        };
        var path = endpoint.Pattern.Replace("{id:guid}", id.ToString(), StringComparison.Ordinal).Replace("{itemId:guid}", m.Org.Meta.ItemId.ToString(), StringComparison.Ordinal).Replace("{userId:guid}", m.UserId.ToString(), StringComparison.Ordinal)
            .Replace("{sessionId:guid}", Guid.NewGuid().ToString(), StringComparison.Ordinal).Replace("{deviceId:guid}", Guid.NewGuid().ToString(), StringComparison.Ordinal);
        var unique = Guid.NewGuid().ToString("N")[..10];
        var key = endpoint.Method + " " + endpoint.Pattern.TrimEnd('/');
        return key switch
        {
            "GET /api/iam/roles/compare" => ($"{path}?left={m.RoleId}&right={m.Role2Id}", null),
            "GET /api/iam/roles/{id:guid}/field-preview" => ($"{path}?resource={Resource}", null),
            "GET /api/org/hierarchies/{id:guid}/compare" => ($"{path}?from=2026-01-01&to=2027-01-01", null),
            "GET /api/iam/data-scope-preview" => ($"{path}?userId={m.UserId}&resource={Resource}", null),
            "GET /api/cfg/custom-fields" => ($"{path}?entityType=org.org_units", null),
            "GET /api/cfg/texts/export" => ($"{path}?format=csv", null), // S1.19c
            "GET /api/ref/exchange-rate-gaps" => ($"{path}?from=2026-01-01&to=2026-01-31", null), // S1.74d
            "GET /api/cfg/translations/rows" => ($"{path}?table=ref.exchange_rate_types", null),
            "GET /api/cfg/translations/export" => ($"{path}?table=ref.exchange_rate_types&format=csv", null),
            "GET /api/cfg/status-models/{code}" => (path.Replace("{code}", "hrm.task", StringComparison.Ordinal), null), // S1.74c: a module's model, not a tenant's record
            "PUT /api/cfg/status-models/{code}" => (path.Replace("{code}", "hrm.task", StringComparison.Ordinal), Json(new { rules = Array.Empty<object>(), version = NoStatusRules })),
            "GET /api/custom/{code}" => (path.Replace("{code}", m.Org.ObjectCode, StringComparison.Ordinal) + "?companyId=" + m.Org.CompanyId, null), // S1.74c
            "GET /api/custom/{code}/{id:guid}" => (path.Replace("{code}", m.Org.ObjectCode, StringComparison.Ordinal), null),
            "POST /api/custom/{code}" => (path.Replace("{code}", m.Org.ObjectCode, StringComparison.Ordinal), Json(new { companyId = m.Org.CompanyId, values = new { title = "Probe" } })),
            "PUT /api/custom/{code}/{id:guid}" => (path.Replace("{code}", m.Org.ObjectCode, StringComparison.Ordinal), Json(new { values = new { title = "Probe" }, rowVersion = 1 })),
            "DELETE /api/custom/{code}/{id:guid}" => (path.Replace("{code}", m.Org.ObjectCode, StringComparison.Ordinal) + "?rowVersion=1", null),
            "GET /api/cfg/custom-objects/{code}" => (path.Replace("{code}", m.Org.ObjectCode, StringComparison.Ordinal), null),
            "POST /api/cfg/custom-objects" => (path, Json(new { code = "probe_n_" + unique, name = new { en = "Probe" }, fields = new[] { new { key = "title", type = "text", label = new { en = "Title" } } } })),
            "PUT /api/cfg/custom-objects/{code}" => (path.Replace("{code}", m.Org.ObjectCode, StringComparison.Ordinal), Json(new { name = new { en = "Probe renamed" }, fields = new[] { new { key = "title", type = "text", label = new { en = "Title" } } }, rowVersion = 1 })),
            _ when endpoint.Method == "GET" => (path, null),
            // S1.15b: labels, option lists and custom fields (the material of the customer the ids belong to).
            // S1.19c: the customer's own wording of a shipped text, its reset and a one-row sheet (multipart; see SendAsync).
            // S1.91: A's role has a set-up (row version 1); on B's host its id must be unknown.
            "PUT /api/cfg/home-setup/{id:guid}" => (path, Json(new { links = ProbeLinks, rowVersion = 1 })),
            "PUT /api/cfg/home-setup/order" => (path, Json(new { roles = new[] { new { roleId = m.RoleId, rowVersion = 1 } } })),
            "DELETE /api/cfg/home-setup/{id:guid}" => (path + "?rowVersion=1", null),
            "PUT /api/cfg/texts" => (path, Json(new { catalogue = "web", key = "test.plain", texts = new { en = "Probe start" } })),
            "POST /api/cfg/texts/reset" => (path, Json(new { catalogue = "web", key = "test.plain" })),
            "POST /api/cfg/texts/import" => (path, SheetPrefix + "Catalogue,Key,English (shipped),Urdu (shipped),English (in force),Urdu (in force),Urdu reviewed on\nweb,test.plain,Home,ہوم,Probe sheet,ہوم,\n"),
            "PUT /api/cfg/translations/rows/{id:guid}" => ($"{path}?table=ref.exchange_rate_types", Json(new { values = new { ur = "جانچ" }, rowVersion = 1 })),
            "POST /api/cfg/translations/import" => (path, SheetPrefix + "table,id,english,ur\nref.exchange_rate_types," + m.Org.RateTypeId + ",x,جانچ\n"),
            "PUT /api/cfg/label-overrides" => (path, Json(new { key = m.Org.Meta.LabelKey, layer = "company", companyId = m.Org.CompanyId, texts = new { en = "Probe company text" } })),
            "POST /api/cfg/option-lists" => (path, Json(new { code = "probe_n_" + unique, name = new { en = "Probe" } })),
            "PUT /api/cfg/option-lists/{id:guid}" => (path, Json(new { name = new { en = "Probe renamed" }, rowVersion = 1 })),
            "POST /api/cfg/option-lists/{id:guid}/items" => (path, Json(new { code = "probe_" + unique, label = new { en = "Probe" } })),
            "PUT /api/cfg/option-lists/{id:guid}/items/{itemId:guid}" => (path, Json(new { label = new { en = "Probe renamed" }, isActive = true, rowVersion = 1 })),
            "POST /api/cfg/option-lists/{id:guid}/items/order" => (path, Json(new { itemIds = new[] { m.Org.Meta.ItemId } })),
            "POST /api/cfg/custom-fields" => (path, Json(new { entityType = "org.org_units", fieldKey = "probe_n_" + unique, dataType = "text", label = new { en = "Probe" } })),
            "PUT /api/cfg/custom-fields/{id:guid}" => (path, Json(new { label = new { en = "Probe renamed" }, rowVersion = 1 })),
            "POST /api/cfg/custom-fields/{id:guid}/retire" or "POST /api/cfg/custom-fields/{id:guid}/restore" => (path, Json(new { rowVersion = 1 })),
            "POST /api/ref/currencies" => (path, Json(new { code = "Z" + (char)('A' + Random.Shared.Next(26)) + (char)('A' + Random.Shared.Next(26)), name = new { en = "Probe" }, symbol = "P", decimals = 2, isActive = true })),
            "PUT /api/ref/currencies/{code}" => (path.Replace("{code}", m.Org.CurrencyCode, StringComparison.Ordinal), Json(new { name = new { en = "Probe" }, symbol = "Rs", decimals = 2, isActive = true })),
            "POST /api/ref/exchange-rate-types" => (path, Json(new { code = "probe_" + unique, name = new { en = "Probe" } })),
            "PUT /api/ref/exchange-rate-types/{id:guid}" => (path, Json(new { name = new { en = "Probe" }, isActive = true })), // S1.74d
            "POST /api/ref/exchange-rates" => (path, Json(new { rateTypeId = m.Org.RateTypeId, fromCurrency = "XPA", toCurrency = "XPB", rateDate = "2026-01-01", rate = 1 })),
            "POST /api/ref/exchange-rates/import" => (path, SheetPrefix + "rate_type,from,to,date,rate\n" + m.Org.RateTypeCode + ",XPA,XPB,2026-01-02,1\n"),
            "POST /api/org/fiscal-calendars" => (path, Json(new { companyId = m.Org.CompanyId, code = "probe_" + unique, name = new { en = "Probe" }, pattern = "monthly", startMonth = 1, adjustmentPeriods = 0 })),
            "POST /api/org/fiscal-calendars/{id:guid}/years" => (path, Json(new { fiscalYear = 2040, startsOn = "2040-01-01", fiftyThreeWeeks = false })),
            "POST /api/org/fiscal-periods/{id:guid}/status" => (path, Json(new { status = "open", rowVersion = 1 })),
            "POST /api/org/company-relationships" => (path, Json(new { parentCompanyId = m.Org.CompanyId, subsidiaryCompanyId = m.Org.FreeCompanyId, ownershipPercent = 60, validFrom = "2026-01-01" })),
            "PUT /api/org/company-relationships/{id:guid}" => (path, Json(new { ownershipPercent = 55, rowVersion = 1 })),
            "POST /api/org/companies/{id:guid}/registrations" => (path, Json(new { kind = "other", authority = "probe" + unique, value = "PROBE-" + unique, validFrom = "2026-01-01" })),
            "PUT /api/org/company-registrations/{id:guid}" => (path, Json(new { validTo = "2030-12-31", rowVersion = 1 })),
            "POST /api/org/companies/{id:guid}/bank-accounts" => (path, Json(new { bankCode = "PROBEBANK", accountTitle = "Probe " + unique, accountNumber = "99" + unique, currencyCode = "PKR" })),
            "PUT /api/org/company-bank-accounts/{id:guid}" => (path, Json(new { accountTitle = "Probe renamed", rowVersion = 1 })),
            "POST /api/org/company-bank-accounts/{id:guid}/remove" => (path, Json(new { rowVersion = 1, reason = "probe" })),
            "POST /api/org/org-units/{id:guid}/move" => (path, Json(new { hierarchyId = m.Org.HierarchyId, newParentId = m.Org.ParentUnitId, effectiveFrom = "2027-01-01", reason = "probe" })),
            "POST /api/ref/calendars/{id:guid}/copy-year" => (path, Json(new { fromYear = 2026, toYear = 2027 })),
            "POST /api/iam/roles" => (path, Json(new { code = "probe_new_" + unique, name = new { en = "Probe" }, copyFromRoleId = m.RoleId })),
            "PUT /api/iam/roles/{id:guid}" => (path, Json(new { name = new { en = "Probe renamed" }, rowVersion = m.RoleVersion })),
            "PUT /api/iam/roles/{id:guid}/permissions" => (path, Json(new { permissions = new[] { Resource + ".read" }, reason = "probe" })),
            "PUT /api/iam/roles/{id:guid}/data-scopes" => (path, Json(new { scopes = new[] { new { resource = Resource, dataScopeId = m.ScopeId } }, reason = "probe" })),
            "PUT /api/iam/roles/{id:guid}/field-policies" => (path, Json(new { fields = new[] { new { resource = Resource, field = "legal_name", access = "read_only" } }, reason = "probe" })),
            "POST /api/iam/user-roles" => (path, Json(new { userId = m.UserId, roleId = m.Role2Id, reason = "probe" })),
            "POST /api/iam/user-groups" => (path, Json(new { code = "probe_g_" + unique, name = new { en = "Probe group" } })),
            "PUT /api/iam/user-groups/{id:guid}" => (path, Json(new { name = new { en = "Probe group renamed" }, rowVersion = m.GroupVersion })),
            "POST /api/iam/user-groups/{id:guid}/members" => (path, Json(new { userId = m.User2Id })),
            "POST /api/iam/user-groups/{id:guid}/members/{userId:guid}/remove" => (path, null),
            "POST /api/iam/user-groups/{id:guid}/roles" => (path, Json(new { roleId = m.Role2Id, reason = "probe" })),
            "POST /api/iam/data-scopes" => (path, Json(new { code = "probe_s_" + unique, name = new { en = "Probe scope" }, kind = "own", definition = new { } })),
            "PUT /api/iam/settings/{key}" => (path.Replace("{key}", "iam.session.idle_minutes", StringComparison.Ordinal), Json(new { value = 30, reason = "probe" })),
            "POST /api/iam/users/{id:guid}/authenticator" => (path, Json(new { required = true, reason = "probe" })), // G28
            "POST /api/iam/maker-checker-requests/approve-together" => (path, Json(new { ids = new[] { m.GiftId }, confirmedCount = 1, reason = "probe" })),
            _ when endpoint.Kind == EndpointKind.AccessRecordAction => (path, Json(new { reason = "probe" })),
            _ => throw new InvalidOperationException($"No probe target for access endpoint {key}; extend AccessProbe."),
        };
    }

    /// <summary>Fresh access-control material in the customer's database, written as the database owner would.</summary>
    private async Task<Material> MaterialAsync(string code, CancellationToken ct)
    {
        var system = BaselineSeed.SystemUserId;
        var n = Guid.NewGuid().ToString("N")[..10];
        var (role, role2, user, user2, group) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var (assignment, groupRole, request) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await using var c = await fx.OpenAdminAsync(code, ct);
        await ExecAsync(c, """
            insert into iam.users (id, username, email, display_name, language, time_zone, is_system, status, created_at, created_by, updated_at, updated_by)
            values ($1, $3, $3 || '@probe.test', $3, 'en', 'Asia/Karachi', false, 'active', now(), $4, now(), $4),
                   ($2, $3 || 'b', $3 || 'b@probe.test', $3, 'en', 'Asia/Karachi', false, 'active', now(), $4, now(), $4)
            """, ct, user, user2, "ap" + n, system);
        await ExecAsync(c, """
            insert into iam.roles (id, code, name_i18n, source, created_at, created_by, updated_at, updated_by)
            values ($1, $3, '{"en":"Probe role"}', 'tenant', now(), $4, now(), $4), ($2, $3 || '_b', '{"en":"Probe role B"}', 'tenant', now(), $4, now(), $4)
            """, ct, role, role2, "probe_role_" + n, system);
        await ExecAsync(c, "insert into iam.role_permissions (role_id, permission_id) select $1, id from iam.permissions where code = 'org.companies.read'", ct, role);
        await ExecAsync(c, "insert into iam.user_groups (id, code, name_i18n, created_at, created_by, updated_at, updated_by) values ($1, $2, '{\"en\":\"Probe group\"}', now(), $3, now(), $3)", ct, group, "probe_group_" + n, system);
        await ExecAsync(c, "insert into iam.user_group_members (group_id, user_id) values ($1, $2)", ct, group, user);
        await ExecAsync(c, """
            insert into iam.user_roles (id, user_id, role_id, reason, valid_from, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'probe', $4, now(), $5, now(), $5)
            """, ct, assignment, user, role, today.AddDays(-1), system);
        await ExecAsync(c, """
            insert into iam.user_group_roles (id, group_id, role_id, reason, valid_from, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'probe', $4, now(), $5, now(), $5)
            """, ct, groupRole, group, role, today.AddDays(-1), system);
        await ExecAsync(c, """
            insert into iam.maker_checker_requests (id, action_type, subject_type, subject_id, payload, requested_by, status, created_at, created_by, updated_at, updated_by)
            values ($1, 'iam.role.set_permissions', 'iam.roles', $2, jsonb_build_object('kind', 'iam.role.set_permissions', 'roleId', $2::text, 'permissions', '[]'::jsonb), $3, 'pending', now(), $3, now(), $3)
            """, ct, request, role2, user);
        var gift = Guid.CreateVersion7(); // G28: a role that waits to be given to the second person
        await ExecAsync(c, """
            insert into iam.maker_checker_requests (id, action_type, subject_type, subject_id, payload, requested_by, status, created_at, created_by, updated_at, updated_by)
            values ($1, 'iam.role.assign', 'iam.users', $2, jsonb_build_object('kind', 'iam.role.assign', 'userId', $2::text, 'roleId', $3::text, 'validFrom', $5::text, 'reason', 'probe'), $4, 'pending', now(), $4, now(), $4)
            """, ct, gift, user2, role2, user, today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        await ExecAsync(c, "insert into cfg.home_layouts (id, role_id, position, tiles, cards, links, created_at, created_by, updated_at, updated_by) values ($1, $2, 1, '[]', '[]', '[]', now(), $3, now(), $3)", ct, Guid.CreateVersion7(), role, system);
        var scope = await ScalarAsync<Guid>(c, "select id from iam.data_scopes where code = 'all'", ct);
        var org = await OrgMaterialAsync(code, c, ct);
        return new Material(role, role2, "probe_role_" + n, 1, user, user2, group, 1, assignment, groupRole, request, scope, org, gift);
    }

    private static int _currencyCodes;

    /// <summary>
    /// S1.14a material: a bank for the bank accounts, a tenant calendar, and (through the API, with maker-checker off for the
    /// moment, so the values are encrypted by the real service and the account is written at once) one registration and one
    /// bank account of the customer's own default company.
    /// </summary>
    private async Task<OrgMaterial> OrgMaterialAsync(string code, NpgsqlConnection c, CancellationToken ct)
    {
        var system = BaselineSeed.SystemUserId;
        var company = await ScalarAsync<Guid>(c, "select id from org.companies where not is_deleted order by created_at, id limit 1", ct);
        var calendar = Guid.CreateVersion7();
        await ExecAsync(c, "insert into ref.banks (id, code, name_i18n, country_code, created_at, created_by, updated_at, updated_by) values ($1, 'PROBEBANK', '{\"en\":\"Probe bank\"}', 'PK', now(), $2, now(), $2) on conflict do nothing", ct, Guid.CreateVersion7(), system);
        await ExecAsync(c, "insert into ref.calendars (id, code, name_i18n, source, created_at, created_by, updated_at, updated_by) values ($1, $2, '{\"en\":\"Probe calendar\"}', 'tenant', now(), $3, now(), $3)", ct, calendar, "probe_cal_" + Guid.NewGuid().ToString("N")[..8], system);
        await ExecAsync(c, """
            insert into cfg.setting_values (id, setting_key, layer, scope_id, value, created_at, created_by, updated_at, updated_by)
            values ($1, 'iam.maker_checker.sensitive_roles', 'tenant', null, 'false'::jsonb, now(), $2, now(), $2)
            on conflict (setting_key, layer, scope_id) do update set value = excluded.value
            """, ct, Guid.CreateVersion7(), system);
        try
        {
            var (host, token) = code == fx.CodeA ? (fx.HostA, fx.Tenancy.Token(fx.CodeA)) : (fx.HostB, fx.Tenancy.Token(fx.CodeB));
            var n = Guid.NewGuid().ToString("N")[..8];
            var registration = await SendAsync(host, token, HttpMethod.Post, $"/api/org/companies/{company}/registrations", Json(new { kind = "ntn", authority = "probe" + n, value = "REG-" + n, validFrom = "2026-01-01" }), hints: false, ct);
            var bank = await SendAsync(host, token, HttpMethod.Post, $"/api/org/companies/{company}/bank-accounts", Json(new { bankCode = "PROBEBANK", accountTitle = "Probe account", accountNumber = "ACC-" + n, currencyCode = "PKR" }), hints: false, ct);
            // S1.14b: a hierarchy with two units (a unit and a parent) for the tree, compare and move routes.
            var hierarchy = Guid.CreateVersion7();
            var unitType = Guid.CreateVersion7();
            var unit = Guid.CreateVersion7();
            var parent = Guid.CreateVersion7();
            await ExecAsync(c, "insert into org.org_hierarchies (id, code, name_i18n, kind, created_at, created_by, updated_at, updated_by) values ($1, $2, '{\"en\":\"Probe\"}', 'reporting', now(), $3, now(), $3)", ct, hierarchy, "probe_h_" + n, system);
            await ExecAsync(c, "insert into org.org_unit_types (id, code, name_i18n, created_at, created_by, updated_at, updated_by) values ($1, $2, '{\"en\":\"Probe\"}', now(), $3, now(), $3)", ct, unitType, "probe_t_" + n, system);
            foreach (var (id, label) in new[] { (unit, "u"), (parent, "p") })
            {
                await ExecAsync(c, "insert into org.org_units (id, company_id, code, name_i18n, unit_type_id, created_at, created_by, updated_at, updated_by) values ($1, $2, $3, '{\"en\":\"Probe\"}', $4, now(), $5, now(), $5)", ct, id, company, "probe_" + label + "_" + n, unitType, system);
                await ExecAsync(c, "insert into org.org_unit_links (id, hierarchy_id, unit_id, parent_unit_id, valid_from, created_at, created_by, updated_at, updated_by) values ($1, $2, $3, null, '2026-01-01', now(), $4, now(), $4)", ct, Guid.CreateVersion7(), hierarchy, id, system);
            }

            // S1.15b: an option list with one item, a custom field definition and a label override.
            var list = Guid.CreateVersion7();
            var item = Guid.CreateVersion7();
            var def = Guid.CreateVersion7();
            var (listCode, defKey, labelKey) = ("probe_l_" + n, "probe_f_" + n, "nav.probe_" + n);
            await ExecAsync(c, "insert into cfg.option_lists (id, code, name_i18n, is_system, created_at, created_by, updated_at, updated_by) values ($1, $2, '{\"en\":\"Probe\"}', false, now(), $3, now(), $3)", ct, list, listCode, system);
            await ExecAsync(c, "insert into cfg.option_list_items (id, list_id, code, label_i18n, seq, is_active, attributes, created_at, created_by, updated_at, updated_by) values ($1, $2, 'probe_item', '{\"en\":\"Probe\"}', 10, true, '{}', now(), $3, now(), $3)", ct, item, list, system);
            await ExecAsync(c, "insert into cfg.custom_field_defs (id, entity_type, field_key, data_type, label_i18n, validation, is_required, is_unique, seq, version, status, created_at, created_by, updated_at, updated_by) values ($1, 'org.org_units', $2, 'text', '{\"en\":\"Probe\"}', '{}', false, false, 10, 1, 'active', now(), $3, now(), $3)", ct, def, defKey, system);
            await ExecAsync(c, "insert into cfg.labels (id, key, language, layer, text, created_at, created_by, updated_at, updated_by) values ($1, $2, 'en', 'tenant', 'Probe', now(), $3, now(), $3)", ct, Guid.CreateVersion7(), labelKey, system);
            // S1.19c: the customer's own wording of one shipped text (the test host's shipped texts hold test.greet).
            var textWording = "Probe wording " + n + " {name}";
            await ExecAsync(c, "insert into cfg.text_overrides (id, catalogue, key, language, value, created_at, created_by, updated_at, updated_by) values ($1, 'web', 'test.greet', 'en', $2, now(), $3, now(), $3) on conflict (catalogue, key, language) do update set value = excluded.value", ct, Guid.CreateVersion7(), textWording, system);

            // S1.74c: a subsidiary with an ownership link, and a second company without one for the create probe.
            var (linked, free, relationship) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
            foreach (var (id, label) in new[] { (linked, "l"), (free, "f") })
            {
                await ExecAsync(c, "insert into org.companies (id, code, name_i18n, legal_name, country_code, base_currency_code, default_language, cost_center_model, status, is_active, created_at, created_by, updated_at, updated_by) select $1, $2, '{\"en\":\"Probe\"}', 'Probe', country_code, base_currency_code, default_language, cost_center_model, 'active', true, now(), $3, now(), $3 from org.companies where id = $4", ct, id, "probe_" + label + "_" + n, system, company);
            }

            await ExecAsync(c, "insert into org.company_relationships (id, parent_company_id, subsidiary_company_id, ownership_percent, valid_from, created_at, created_by, updated_at, updated_by) values ($1, $2, $3, 100, '2026-01-01', now(), $4, now(), $4)", ct, relationship, company, linked, system);

            await ExecAsync(c, "insert into ref.currencies (code, name_i18n, symbol, decimals, is_active) values ('XPA', '{\"en\":\"Probe\"}', 'P', 2, true), ('XPB', '{\"en\":\"Probe\"}', 'P', 2, true) on conflict do nothing", ct);
            // A currency only this customer has, for the change probe: counted, never random, so two customers cannot pick the same code.
            var next = Interlocked.Increment(ref _currencyCodes);
            var currency = (next < 676 ? "Y" : "Q") + (char)('A' + (next / 26 % 26)) + (char)('A' + (next % 26));
            await ExecAsync(c, "insert into ref.currencies (code, name_i18n, symbol, decimals, is_active) values ($1, '{\"en\":\"Probe\"}', 'P', 2, true) on conflict do nothing", ct, currency);
            var rateType = Guid.CreateVersion7();
            await ExecAsync(c, "insert into ref.exchange_rate_types (id, code, name_i18n, is_active, created_at, created_by, updated_at, updated_by) values ($1, $2, '{\"en\":\"Probe\"}', true, now(), $3, now(), $3)", ct, rateType, "probe_r_" + n, system);
            var (fiscal, period) = (Guid.CreateVersion7(), Guid.CreateVersion7());
            await ExecAsync(c, "insert into org.fiscal_calendars (id, company_id, code, name_i18n, pattern, start_month, adjustment_periods, is_active, created_at, created_by, updated_at, updated_by) values ($1, $2, $3, '{\"en\":\"Probe\"}', 'monthly', 1, 0, true, now(), $4, now(), $4)", ct, fiscal, company, "probe_y_" + n, system);
            await ExecAsync(c, "insert into org.fiscal_periods (id, company_id, calendar_id, fiscal_year, number, is_adjustment, starts_on, ends_on, status, created_at, created_by, updated_at, updated_by) values ($1, $2, $3, 2026, 1, false, '2026-01-01', '2026-01-31', 'future', now(), $4, now(), $4)", ct, period, company, fiscal, system);

            // S1.74c: a custom object of this customer with one record.
            var (objectId, recordId, objectCode) = (Guid.CreateVersion7(), Guid.CreateVersion7(), "probe_o_" + n);
            await ExecAsync(c, "insert into cfg.custom_objects (id, code, name_i18n, fields, read_roles, write_roles, status, created_at, created_by, updated_at, updated_by) values ($1, $2, '{\"en\":\"Probe\"}', '[{\"key\":\"title\",\"type\":\"text\",\"label\":{\"en\":\"Title\"}}]', '[]', '[]', 'active', now(), $3, now(), $3)", ct, objectId, objectCode, system);
            await ExecAsync(c, "insert into cfg.custom_records (id, company_id, object_id, number, data, is_deleted, created_at, created_by, updated_at, updated_by) values ($1, $2, $3, 'P-1', '{\"title\":\"Probe\"}', false, now(), $4, now(), $4)", ct, recordId, company, objectId, system);

            return new OrgMaterial(company, IdOf(registration), IdOf(bank), calendar, hierarchy, unit, parent, new MetaMaterial(list, listCode, item, def, defKey, labelKey, textWording), free, relationship, fiscal, period, rateType, "probe_r_" + n, currency, objectCode, recordId);
        }
        finally
        {
            await ExecAsync(c, "update cfg.setting_values set value = 'true'::jsonb where setting_key = 'iam.maker_checker.sensitive_roles' and layer = 'tenant' and scope_id is null", ct);
        }
    }

    private static Guid IdOf(Reply reply)
    {
        if ((int)reply.Status is < 200 or >= 300)
        {
            throw new InvalidOperationException($"The probe could not create its organization material: {(int)reply.Status} {reply.Body}");
        }

        using var document = JsonDocument.Parse(reply.Body);
        return document.RootElement.GetProperty("id").GetGuid();
    }

    private async Task<Reply> SendAsync(string host, string? token, HttpMethod method, string pathAndQuery, string? body, bool hints, CancellationToken ct)
    {
        using var client = TenancyFixture.Client(app, host, token);
        var separator = pathAndQuery.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        var target = hints ? pathAndQuery + separator + "tenant=" + fx.CodeA + "&tenantCode=" + fx.CodeA : pathAndQuery;
        using var request = new HttpRequestMessage(method, target);
        if (body is not null && body.StartsWith(SheetPrefix, StringComparison.Ordinal))
        {
            var form = new MultipartFormDataContent();
            var sheet = new StringContent(body[SheetPrefix.Length..], new UTF8Encoding(true), "text/csv");
            form.Add(sheet, "file", "texts.csv");
            request.Content = form;
        }
        else if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
        }

        if (hints)
        {
            request.Headers.Add("X-Tenant", fx.CodeA);
            request.Headers.Add("X-Tenant-Code", fx.CodeA);
            request.Headers.Add("X-Forwarded-Host", fx.HostA);
            request.Headers.Add("Forwarded", "host=" + fx.HostA);
        }

        using var response = await client.SendAsync(request, ct);
        return new Reply(response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    private static async Task ExecAsync(NpgsqlConnection connection, string sql, CancellationToken ct, params object[] values)
    {
#pragma warning disable CA2100 // test SQL text
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql, CancellationToken ct)
    {
#pragma warning disable CA2100 // test SQL text
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        return (T)(await command.ExecuteScalarAsync(ct))!;
    }

    /// <summary>A body that starts with this is sent as a multipart form holding a CSV sheet (S1.19c).</summary>
    private const string SheetPrefix = "multipart-sheet:";

    private static string Json(object value) => JsonSerializer.Serialize(value, JsonSerializerOptions.Web);

    private static string Short(string body) => body.Length <= 300 ? body : body[..300] + "…";

    private sealed record Reply(HttpStatusCode Status, string Body);
}
