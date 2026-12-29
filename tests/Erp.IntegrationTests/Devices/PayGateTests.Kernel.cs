namespace Erp.IntegrationTests.Devices;

public sealed partial class PayGateTests
{
    /// <summary>
    /// The hand-written addresses of the kernel that ask no phone gate, whatever role reaches them (R-2692), by the reason why their answer, a refusal included, shows nobody's pay. Judged by reading what they
    /// answer; the ones every employee reaches stand on the lists beside this one. <b>A new entry is a security decision</b>: read the answer, not the name; if it can hold somebody's pay, or a total behind which
    /// one person may stand, let it ask <c>RequirePayGate()</c>. The vendor's console (<c>/api/platform/</c>) is left out: it works on the vendor's own database, which holds no record of a customer's people.
    /// </summary>
    private static readonly Dictionary<string, string[]> KernelShowsNoPay = new(StringComparer.Ordinal)
    {
        ["Who may do what: users, roles, groups, scopes, field rules, sign-in, phones, API clients, keys, alert rules, support access. They name people and rights, and the preview of a role answers the name and the level of a field, never a value."] =
        [
            "GET /api/iam/access-explain", "GET /api/iam/api-clients/", "GET /api/iam/api-clients/scope-options", "GET /api/iam/api-clients/{id:guid}",
            "GET /api/iam/api-clients/{id:guid}/usage", "GET /api/iam/data-scope-preview", "GET /api/iam/devices/", "GET /api/iam/devices/{id:guid}", "GET /api/iam/keys",
            "GET /api/iam/people-lookup", "GET /api/iam/permission-catalog", "GET /api/iam/reports/permission-changes", "GET /api/iam/reports/role-usage", "GET /api/iam/roles/compare",
            "GET /api/iam/roles/export", "GET /api/iam/roles/{id:guid}/field-preview", "GET /api/iam/roles/{id:guid}/summary", "GET /api/iam/roles/{id:guid}/uses",
            "GET /api/iam/security-alert-rules", "GET /api/iam/security-dashboard", "GET /api/iam/sod/conflicts", "GET /api/iam/sod/findings", "GET /api/iam/sod/impact",
            "GET /api/iam/sod/rules", "GET /api/iam/sod/suggestions", "GET /api/iam/support-grants", "GET /api/iam/user-groups/{id:guid}/detail", "GET /api/iam/user-groups/{id:guid}/uses",
            "GET /api/iam/user-overview", "GET /api/iam/users/{id:guid}/access", "GET /api/iam/users/{id:guid}/sessions", "POST /api/iam/api-clients/",
            "POST /api/iam/api-clients/{id:guid}/revoke", "POST /api/iam/api-clients/{id:guid}/rotate", "POST /api/iam/data-scopes", "POST /api/iam/devices/{id:guid}/block",
            "POST /api/iam/devices/{id:guid}/revoke", "POST /api/iam/devices/{id:guid}/trust", "POST /api/iam/keys/field-key/rotation",
            "POST /api/iam/maker-checker-requests/{id:guid}/approve", "POST /api/iam/maker-checker-requests/{id:guid}/reject", "POST /api/iam/roles/",
            "POST /api/iam/roles/{id:guid}/archive", "POST /api/iam/security-alert-rules", "POST /api/iam/security-alert-rules/{id:guid}/end", "POST /api/iam/sod/conflicts/acknowledge",
            "POST /api/iam/sod/rules", "POST /api/iam/sod/rules/{id:guid}/end", "POST /api/iam/support-grants/{id:guid}/approve", "POST /api/iam/support-grants/{id:guid}/reject",
            "POST /api/iam/support-grants/{id:guid}/revoke", "POST /api/iam/user-group-roles/{id:guid}/end", "POST /api/iam/user-groups/", "POST /api/iam/user-groups/{id:guid}/archive",
            "POST /api/iam/user-groups/{id:guid}/members", "POST /api/iam/user-groups/{id:guid}/members/{userId:guid}/remove", "POST /api/iam/user-groups/{id:guid}/roles",
            "POST /api/iam/user-roles/", "POST /api/iam/user-roles/{id:guid}/end", "POST /api/iam/users/{id:guid}/email", "POST /api/iam/users/{id:guid}/force-password-change",
            "POST /api/iam/users/{id:guid}/invitation", "POST /api/iam/users/{id:guid}/password-reset-link", "POST /api/iam/users/{id:guid}/reset-mfa",
            "POST /api/iam/users/{id:guid}/revoke-sessions", "POST /api/iam/users/{id:guid}/sessions/{sessionId:guid}/revoke", "POST /api/iam/users/{id:guid}/status",
            "POST /api/iam/users/{id:guid}/trusted-devices/{deviceId:guid}/remove", "POST /api/iam/users/{id:guid}/unlock", "PUT /api/iam/roles/{id:guid}",
            "PUT /api/iam/roles/{id:guid}/data-scopes", "PUT /api/iam/roles/{id:guid}/field-policies", "PUT /api/iam/roles/{id:guid}/permissions",
            "PUT /api/iam/security-alert-rules/{id:guid}", "PUT /api/iam/settings/{key}", "PUT /api/iam/sod/rules/{id:guid}", "PUT /api/iam/user-groups/{id:guid}",
        ],
        ["The change trail around the values: who looked at which fields, security events, archives and their check. The pages that show values ask the gate."] =
        [
            "GET /api/aud/access-log", "GET /api/aud/archives", "GET /api/aud/security-events", "POST /api/aud/archives/{id:guid}/verify", "POST /api/aud/verify",
        ],
        ["Set-up of the customer: settings, flags, texts, labels, translations, option lists, custom fields and objects, numbering, packs, status models, readiness, the licence. Rules and names, about nobody; an amount in a setting is the company's rule."] =
        [
            "DELETE /api/cfg/home-setup/{id:guid}", "GET /api/cfg/custom-field-entities", "GET /api/cfg/custom-fields", "GET /api/cfg/custom-fields/{id:guid}/uses",
            "GET /api/cfg/custom-objects/", "GET /api/cfg/custom-objects/{code}", "GET /api/cfg/diagnostics", "GET /api/cfg/feature-flags", "GET /api/cfg/field-classifications",
            "GET /api/cfg/home-setup/", "GET /api/cfg/label-overrides/", "GET /api/cfg/licence", "GET /api/cfg/licence/usage", "GET /api/cfg/licence/version",
            "GET /api/cfg/numbering/document-types", "GET /api/cfg/numbering/void-report", "GET /api/cfg/option-lists/", "GET /api/cfg/option-lists/{id:guid}",
            "GET /api/cfg/option-lists/{id:guid}/uses", "GET /api/cfg/packs/", "GET /api/cfg/packs/{packId}/impact", "GET /api/cfg/packs/{packId}/items", "GET /api/cfg/readiness/",
            "GET /api/cfg/settings", "GET /api/cfg/settings/file", "GET /api/cfg/settings/{key}", "GET /api/cfg/settings/{key}/history", "GET /api/cfg/status-models/",
            "GET /api/cfg/status-models/{code}", "GET /api/cfg/texts/", "GET /api/cfg/texts/counts", "GET /api/cfg/texts/export", "GET /api/cfg/translations/export",
            "GET /api/cfg/translations/rows", "GET /api/cfg/translations/tables", "POST /api/cfg/custom-fields", "POST /api/cfg/custom-fields/{id:guid}/restore",
            "POST /api/cfg/custom-fields/{id:guid}/retire", "POST /api/cfg/custom-objects/", "POST /api/cfg/feature-flags/{key}/reset", "POST /api/cfg/field-classifications",
            "POST /api/cfg/field-classifications/{id:guid}/end", "POST /api/cfg/licence/file", "POST /api/cfg/numbering/schemes", "POST /api/cfg/numbering/schemes/{id:guid}/retire",
            "POST /api/cfg/option-lists/", "POST /api/cfg/option-lists/{id:guid}/items", "POST /api/cfg/option-lists/{id:guid}/items/order", "POST /api/cfg/packs/install",
            "POST /api/cfg/packs/items/{id:guid}/resolve", "POST /api/cfg/packs/items/{id:guid}/take-pack-value", "POST /api/cfg/packs/{packId}/upgrade",
            "POST /api/cfg/readiness/{module}/go-live", "POST /api/cfg/readiness/{module}/tasks/{key}/complete", "POST /api/cfg/readiness/{module}/tasks/{key}/reopen",
            "POST /api/cfg/readiness/{module}/tasks/{key}/skip", "POST /api/cfg/settings/compare", "POST /api/cfg/settings/history/{id:guid}/revert", "POST /api/cfg/settings/{key}/reset",
            "POST /api/cfg/texts/import", "POST /api/cfg/texts/reset", "POST /api/cfg/translations/import", "PUT /api/cfg/custom-fields/{id:guid}", "PUT /api/cfg/custom-objects/{code}",
            "PUT /api/cfg/feature-flags/{key}", "PUT /api/cfg/home-setup/order", "PUT /api/cfg/home-setup/{id:guid}", "PUT /api/cfg/label-overrides/",
            "PUT /api/cfg/numbering/schemes/{id:guid}", "PUT /api/cfg/option-lists/{id:guid}", "PUT /api/cfg/option-lists/{id:guid}/items/{itemId:guid}", "PUT /api/cfg/settings/{key}",
            "PUT /api/cfg/status-models/{code}", "PUT /api/cfg/texts/", "PUT /api/cfg/translations/rows/{id:guid}",
        ],
        ["Records of tables the customer made itself, under the roles it gave them; the product puts no pay into them. When the customer classes them as pay they ask (R-2698, ClassedPayTests)."] =
        [
            "DELETE /api/custom/{code}/{id:guid}", "GET /api/custom/{code}/", "GET /api/custom/{code}/{id:guid}", "POST /api/custom/{code}/", "PUT /api/custom/{code}/{id:guid}",
        ],
        ["The file itself. The service asks the gate for the owners whose files state pay (IDeviceGatedAttachmentOwner), and a signed or sent document is read as its file first; the list of owners is judged by the test of its own."] =
        [
            "GET /api/doc/attachments/{id:guid}/content", "POST /api/doc/generated/{id:guid}/send", "POST /api/doc/generated/{id:guid}/sign",
        ],
        ["The print agent is an API client; no person's session, a phone's least of all, reaches these."] =
        [
            "GET /api/doc/print-agent/jobs/{id:guid}/content", "POST /api/doc/print-agent/jobs/claim", "POST /api/doc/print-agent/jobs/{id:guid}/result",
        ],
        ["Files by name, size, state and date, never what is in them."] =
        [
            "DELETE /api/doc/attachments/{id:guid}", "GET /api/doc/attachments/", "GET /api/doc/attachments/holdable", "GET /api/doc/attachments/legal-holds", "GET /api/doc/attachments/retention-review",
            "GET /api/doc/attachments/{id:guid}",
            "GET /api/doc/attachments/{id:guid}/versions", "GET /api/doc/templates/generated", "POST /api/doc/attachments/", "POST /api/doc/attachments/{id:guid}/restore",
            "PUT /api/doc/attachments/{id:guid}/legal-hold",
        ],
        ["Printers and print jobs: which document, where and in what state."] =
        [
            "GET /api/doc/print-jobs/", "GET /api/doc/printers/", "POST /api/doc/print-jobs/", "POST /api/doc/print-jobs/{id:guid}/cancel", "POST /api/doc/print-jobs/{id:guid}/reprint",
            "POST /api/doc/printers/", "PUT /api/doc/printers/{id:guid}",
        ],
        ["Templates: their text, fields and versions. A preview uses made-up values or those the person sends with it; producing a document for a record asks the gate."] =
        [
            "GET /api/doc/templates/entity-fields", "GET /api/doc/templates/versions/{versionId:guid}/changes", "GET /api/doc/templates/{id:guid}/uses",
            "GET /api/doc/templates/{id:guid}/versions", "POST /api/doc/templates/", "POST /api/doc/templates/preview", "POST /api/doc/templates/versions/{versionId:guid}/activate",
            "POST /api/doc/templates/{id:guid}/retire", "POST /api/doc/templates/{id:guid}/versions", "PUT /api/doc/templates/versions/{versionId:guid}",
        ],
        ["Exports and exchanges as jobs: list, filter, columns by name, counts, states. The file asks the gate."] =
        [
            "DELETE /api/itg/scheduled-reports/{id:guid}", "GET /api/itg/exports/", "GET /api/itg/exports/sources", "GET /api/itg/exports/sources/{code}/columns",
            "GET /api/itg/exports/{id:guid}", "GET /api/itg/file-exchanges/", "GET /api/itg/file-exchanges/{id:guid}", "GET /api/itg/file-exchanges/{id:guid}/runs",
            // G19: the closing of a customer who leaves: dates, who said what about the copy, ids of copies; a refusal is a fixed key.
            "GET /api/itg/portable-exports/closing", "GET /api/itg/portable-exports/rights", "POST /api/itg/portable-exports/rights", "POST /api/itg/portable-exports/rights/{requestId:guid}/approve",
            "POST /api/itg/portable-exports/declined", "POST /api/itg/portable-exports/{id:guid}/received",
            "GET /api/itg/portable-exports/", "GET /api/itg/portable-exports/waiting", "GET /api/itg/portable-exports/{id:guid}", "GET /api/itg/scheduled-reports/",
            "GET /api/itg/scheduled-reports/failures", "GET /api/itg/scheduled-reports/{id:guid}", "GET /api/itg/scheduled-reports/{id:guid}/runs", "POST /api/itg/exports/check",
            "POST /api/itg/file-exchanges/", "POST /api/itg/file-exchanges/{id:guid}/pause", "POST /api/itg/file-exchanges/{id:guid}/resume", "POST /api/itg/file-exchanges/{id:guid}/run",
            "POST /api/itg/portable-exports/", "POST /api/itg/portable-exports/approvals/{requestId:guid}/approve", "POST /api/itg/portable-exports/{id:guid}/start",
            "POST /api/itg/scheduled-reports/", "POST /api/itg/scheduled-reports/{id:guid}/pause", "POST /api/itg/scheduled-reports/{id:guid}/resume",
            "PUT /api/itg/file-exchanges/{id:guid}", "PUT /api/itg/scheduled-reports/{id:guid}",
        ],
        ["Imports: types, templates, counts, and problems as the row, the field and what is wrong, without the value. The trial of a template shows the first rows of the file sent with that very call. The file of refused rows asks the gate."] =
        [
            "GET /api/itg/imports/batches", "GET /api/itg/imports/batches/{id:guid}", "GET /api/itg/imports/batches/{id:guid}/errors", "GET /api/itg/imports/templates",
            "GET /api/itg/imports/templates/{id:guid}/file", "GET /api/itg/imports/types", "POST /api/itg/imports/batches", "POST /api/itg/imports/batches/{id:guid}/commit",
            "POST /api/itg/imports/batches/{id:guid}/rollback", "POST /api/itg/imports/batches/{id:guid}/validate", "POST /api/itg/imports/templates",
            "POST /api/itg/imports/templates/{id:guid}/test", "PUT /api/itg/imports/templates/{id:guid}",
        ],
        ["Connections to other systems: addresses, events by name, attempts and their state. What was sent is in no answer."] =
        [
            "GET /api/itg/connector-catalogue/", "GET /api/itg/connector-catalogue/{code}/events", "GET /api/itg/webhooks/", "GET /api/itg/webhooks/deliveries/{deliveryId:guid}/attempts",
            "GET /api/itg/webhooks/event-options", "GET /api/itg/webhooks/{id:guid}/deliveries", "PATCH /api/itg/webhooks/{id:guid}", "POST /api/itg/connector-catalogue/{code}/check",
            "POST /api/itg/webhooks/", "POST /api/itg/webhooks/deliveries/{deliveryId:guid}/replay", "POST /api/itg/webhooks/{id:guid}/disable", "POST /api/itg/webhooks/{id:guid}/enable",
            "POST /api/itg/webhooks/{id:guid}/rotate-secret", "POST /api/itg/webhooks/{id:guid}/test",
        ],
        ["Jobs: schedule, state, counts and health; the log of a run counts records and names no amount."] =
        [
            "GET /api/jobs/definitions", "GET /api/jobs/health", "GET /api/jobs/runs", "GET /api/jobs/runs/{id:guid}", "GET /api/jobs/sync-health", "GET /api/jobs/system-health",
            "POST /api/jobs/definitions/{id:guid}/run", "POST /api/jobs/runs/{id:guid}/cancel", "POST /api/jobs/runs/{id:guid}/rerun", "PUT /api/jobs/definitions/{id:guid}/schedule",
        ],
        ["Notices: their texts carry no amount (the fields a text may use are declared in notification-events.json), and the log withholds the text of messages about pay (DeliveryLog.IsBodyWithheld). The preview of a text uses made-up values."] =
        [
            "DELETE /api/ntf/rules/{id:guid}", "GET /api/ntf/catalogue", "GET /api/ntf/centre/items", "GET /api/ntf/centre/preferences", "GET /api/ntf/centre/unread-count",
            "GET /api/ntf/deliveries", "GET /api/ntf/deliveries/daily", "GET /api/ntf/deliveries/summary", "GET /api/ntf/deliveries/{id:guid}", "GET /api/ntf/rules",
            "GET /api/ntf/text-templates", "POST /api/ntf/centre/items/read-all", "POST /api/ntf/centre/items/{id:guid}/read", "POST /api/ntf/centre/items/{id:guid}/unread",
            "POST /api/ntf/deliveries/{id:guid}/resend", "POST /api/ntf/rules", "POST /api/ntf/text-templates", "POST /api/ntf/text-templates/preview",
            "POST /api/ntf/text-templates/restore", "POST /api/ntf/text-templates/test-send", "PUT /api/ntf/centre/preferences", "PUT /api/ntf/rules/{id:guid}",
        ],
        ["Companies, units, calendars, currencies, rates and the company's own accounts; nobody's pay."] =
        [
            "GET /api/org/companies/{id:guid}/bank-accounts", "GET /api/org/companies/{id:guid}/registrations", "GET /api/org/hierarchies/{id:guid}/compare",
            "GET /api/org/hierarchies/{id:guid}/tree", "POST /api/org/companies/{id:guid}/bank-accounts", "POST /api/org/companies/{id:guid}/registrations",
            "POST /api/org/company-bank-accounts/{id:guid}/remove", "POST /api/org/company-relationships", "POST /api/org/fiscal-calendars", "POST /api/org/fiscal-calendars/{id:guid}/years",
            "POST /api/org/fiscal-periods/{id:guid}/status", "POST /api/org/org-units/{id:guid}/move", "POST /api/ref/calendars/{id:guid}/copy-year", "POST /api/ref/currencies",
            "POST /api/ref/exchange-rate-types", "POST /api/ref/exchange-rates", "POST /api/ref/exchange-rates/import", "PUT /api/org/company-bank-accounts/{id:guid}",
            "PUT /api/org/company-registrations/{id:guid}", "PUT /api/org/company-relationships/{id:guid}", "PUT /api/ref/currencies/{code}", "PUT /api/ref/exchange-rate-types/{id:guid}",
        ],
        ["Routes of approval: steps, conditions and people. The trial of a route tests the values the person types. A limit in a condition is the company's rule. Open tasks are titles; ending a request answers its state."] =
        [
            "GET /api/wf/definitions", "GET /api/wf/definitions/{id:guid}", "GET /api/wf/document-types", "GET /api/wf/users/{id:guid}/open-tasks", "GET /api/wf/versions/{id:guid}/changes",
            "POST /api/wf/definitions/{id:guid}/deactivate", "POST /api/wf/definitions/{id:guid}/versions", "POST /api/wf/instances/{id:guid}/cancel",
            "POST /api/wf/users/{id:guid}/reassign-open-tasks", "POST /api/wf/versions/{id:guid}/activate", "POST /api/wf/versions/{id:guid}/check",
            "POST /api/wf/versions/{id:guid}/simulate", "PUT /api/wf/versions/{id:guid}",
        ],
    };
}
