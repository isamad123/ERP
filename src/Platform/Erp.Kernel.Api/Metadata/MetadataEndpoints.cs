using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Contracts.Api;
using Erp.Kernel.Api.Identity;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Kernel.Api.Metadata;

/// <summary>
/// Label overrides, option lists and custom-field definitions (slice S1.15b; contracts "Label administration API", "Option list
/// API", "Custom field API", "Custom field form API"). The generated writes of the four tables are closed; reads of the tables
/// stay generated. Error titles are localization keys (<c>Metadata/Localization/metadata.*.json</c>). The tenant-isolation
/// suite probes these as access-control endpoints.
/// </summary>
public static class MetadataEndpoints
{
    public static IEndpointRouteBuilder MapMetadataEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        MapLabels(app);
        MapOptionLists(app);
        MapCustomFields(app);
        MapStatusModels(app);
        MapCustomObjects(app);
        return app;
    }

    private static void MapCustomObjects(IEndpointRouteBuilder app)
    {
        const string objects = "cfg.custom_objects";
        const string records = "cfg.custom_records";
        var g = app.MapGroup("/api/cfg/custom-objects").WithTags(objects);
        Tag(g.MapGet("/", (ICustomObjectService s, CancellationToken ct) => AnswerAsync(async () => Results.Ok(new { items = await s.ListAsync(ct).ConfigureAwait(false) }))),
            "catalog", objects, CustomObjectPermissions.Read);
        Tag(g.MapGet("/{code}", (string code, ICustomObjectService s, CancellationToken ct) => AnswerAsync(async () => Results.Ok(await s.GetAsync(code, ct).ConfigureAwait(false)))),
            "record_action", objects, CustomObjectPermissions.Read);
        Tag(g.MapPost("/", (CustomObjectWrite body, ICustomObjectService s, CancellationToken ct) => AnswerAsync(async () =>
        {
            var view = await s.CreateAsync(body, ct).ConfigureAwait(false);
            return Results.Created("/api/cfg/custom-objects/" + view.Code, view);
        })), "create", objects, CustomObjectPermissions.Manage);
        Tag(g.MapPut("/{code}", (string code, CustomObjectWrite body, ICustomObjectService s, CancellationToken ct) => AnswerAsync(async () => Results.Ok(await s.ChangeAsync(code, body, ct).ConfigureAwait(false)))),
            "record_action", objects, CustomObjectPermissions.Manage);

        var r = app.MapGroup("/api/custom/{code}").WithTags(records).AskWherePayIsClassed(records); // R-2698
        Tag(r.MapGet("/", (string code, Guid companyId, int? offset, int? limit, ICustomObjectService s, CancellationToken ct) =>
            AnswerAsync(async () => Results.Ok(await s.RecordsAsync(code, companyId, offset ?? 0, limit ?? 50, ct).ConfigureAwait(false)))),
            "record_action", records, CustomObjectPermissions.RecordsRead);
        Tag(r.MapGet("/{id:guid}", (string code, Guid id, ICustomObjectService s, CancellationToken ct) => AnswerAsync(async () => Results.Ok(await s.RecordAsync(code, id, ct).ConfigureAwait(false)))),
            "record_action", records, CustomObjectPermissions.RecordsRead);
        Tag(r.MapPost("/", (string code, CustomRecordWrite body, ICustomObjectService s, CancellationToken ct) => AnswerAsync(async () =>
        {
            var view = await s.AddRecordAsync(code, body, ct).ConfigureAwait(false);
            return Results.Created($"/api/custom/{code}/{view.Id}", view);
        })), "record_action", records, CustomObjectPermissions.RecordsWrite);
        Tag(r.MapPut("/{id:guid}", (string code, Guid id, CustomRecordWrite body, ICustomObjectService s, CancellationToken ct) =>
            AnswerAsync(async () => Results.Ok(await s.ChangeRecordAsync(code, id, body, ct).ConfigureAwait(false)))), "record_action", records, CustomObjectPermissions.RecordsWrite);
        Tag(r.MapDelete("/{id:guid}", (string code, Guid id, long rowVersion, ICustomObjectService s, CancellationToken ct) => AnswerAsync(async () =>
        {
            await s.RemoveRecordAsync(code, id, rowVersion, ct).ConfigureAwait(false);
            return Results.NoContent();
        })), "record_action", records, CustomObjectPermissions.RecordsWrite);
    }

    /// <summary>For services that check the permission themselves (they also need the company or the object to decide).</summary>
    private static async Task<IResult> AnswerAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (MetadataRefusedException refusal)
        {
            return refusal.Field is { } field
                ? Results.ValidationProblem(new Dictionary<string, string[]> { [field] = [refusal.ErrorKey] }, statusCode: refusal.Status, title: refusal.ErrorKey)
                : Results.Problem(statusCode: refusal.Status, title: refusal.ErrorKey);
        }
    }

    private static void MapStatusModels(IEndpointRouteBuilder app)
    {
        const string resource = "cfg.status_models";
        var g = app.MapGroup("/api/cfg/status-models").WithTags(resource);
        Tag(g.MapGet("/", (IStatusModelAdministration s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, StatusModelPermissions.Read, async () => Results.Ok(new { items = await s.ListAsync(ct).ConfigureAwait(false) }), ct)),
            "catalog", resource, StatusModelPermissions.Read);
        Tag(g.MapGet("/{code}", (string code, IStatusModelAdministration s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, StatusModelPermissions.Read, async () => await s.GetAsync(code, ct).ConfigureAwait(false) is { } view ? Results.Ok(view) : NotFound(), ct)),
            "catalog", resource, StatusModelPermissions.Read);
        Tag(g.MapPut("/{code}", (string code, StatusModelRulesRequest body, IStatusModelAdministration s, ICallerAccess caller, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, StatusModelPermissions.Update, async () =>
                // The rules are the whole customer's, so only somebody who holds the right for every company changes them (review S1.74 part c1 M5).
                await caller.CoversCompanyAsync(StatusModelPermissions.Update, null, ct).ConfigureAwait(false)
                    ? Results.Ok(await s.SetAsync(code, body, ct).ConfigureAwait(false))
                    : Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "errors.access.forbidden"), ct)),
            "create", resource, StatusModelPermissions.Update);
    }

    private static void MapLabels(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/cfg/label-overrides").WithTags("cfg.labels");
        Tag(g.MapGet("/", (ILabelAdministration s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, MetadataPermissions.LabelsRead, async () => Results.Ok(await s.ListAsync(ct).ConfigureAwait(false)), ct)),
            "catalog", "cfg.labels", MetadataPermissions.LabelsRead);
        Tag(g.MapPut("/", (LabelOverrideWrite body, ILabelAdministration s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, MetadataPermissions.LabelsUpdate, async () => Results.Ok(await s.SetAsync(body, ct).ConfigureAwait(false)), ct)),
            "create", "cfg.labels", MetadataPermissions.LabelsUpdate);
    }

    private static void MapOptionLists(IEndpointRouteBuilder app)
    {
        const string lists = "cfg.option_lists";
        var g = app.MapGroup("/api/cfg/option-lists").WithTags(lists);
        Tag(g.MapGet("/", (IOptionListAdministration s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, MetadataPermissions.OptionListsRead, async () => Results.Ok(new { items = await s.ListAsync(ct).ConfigureAwait(false) }), ct)),
            "catalog", lists, MetadataPermissions.OptionListsRead);
        Tag(g.MapGet("/{id:guid}", (Guid id, IOptionListAdministration s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, MetadataPermissions.OptionListsRead, async () => await s.GetAsync(id, ct).ConfigureAwait(false) is { } detail ? Results.Ok(detail) : NotFound(), ct)),
            "record_action", lists, MetadataPermissions.OptionListsRead);
        Wide(g.MapPost("/", (OptionListCreate body, IOptionListAdministration s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, MetadataPermissions.OptionListsCreate, async () =>
            {
                var detail = await s.CreateAsync(body, ct).ConfigureAwait(false);
                return Results.Created("/api/cfg/option-lists/" + detail.Id, detail);
            }, ct)),
            "create", lists, MetadataPermissions.OptionListsCreate);
        Tag(g.MapGet("/{id:guid}/uses", (Guid id, IDependencies s, IPermissionChecker p, CancellationToken ct) =>
            DependencyAnswers.UsesAsync(DependencyKinds.OptionList, MetadataPermissions.OptionListsRead, id, s, p, ct)), "record_action", lists, MetadataPermissions.OptionListsRead); // S1.74d2 (FR-ADM-NAV-06)
        Wide(g.MapPut("/{id:guid}", (Guid id, OptionListEdit body, IOptionListAdministration s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, MetadataPermissions.OptionListsUpdate, async () => Results.Ok(await s.EditAsync(id, body, ct).ConfigureAwait(false)), ct)),
            "record_action", lists, MetadataPermissions.OptionListsUpdate);
        Wide(g.MapPost("/{id:guid}/items", (Guid id, OptionItemCreate body, IOptionListAdministration s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, MetadataPermissions.OptionItemsCreate, async () =>
            {
                var detail = await s.AddItemAsync(id, body with { Attributes = null }, ct).ConfigureAwait(false);
                return Results.Created("/api/cfg/option-lists/" + id, detail);
            }, ct)),
            "record_action", lists, MetadataPermissions.OptionItemsCreate);
        Wide(g.MapPut("/{id:guid}/items/{itemId:guid}", (Guid id, Guid itemId, OptionItemEdit body, IOptionListAdministration s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, MetadataPermissions.OptionItemsUpdate, async () => Results.Ok(await s.EditItemAsync(id, itemId, body with { Attributes = null }, ct).ConfigureAwait(false)), ct)),
            "record_action", lists, MetadataPermissions.OptionItemsUpdate);
        Wide(g.MapPost("/{id:guid}/items/order", (Guid id, OptionOrder body, IOptionListAdministration s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, MetadataPermissions.OptionItemsUpdate, async () => Results.Ok(await s.OrderAsync(id, body, ct).ConfigureAwait(false)), ct)),
            "record_action", lists, MetadataPermissions.OptionItemsUpdate);
    }

    private static void MapCustomFields(IEndpointRouteBuilder app)
    {
        const string defs = "cfg.custom_field_defs";
        var g = app.MapGroup("/api/cfg").WithTags(defs);
        Tag(g.MapGet("/custom-field-entities", (ICustomFieldAdministration s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, MetadataPermissions.CustomFieldsRead, async () => Results.Ok(await s.EntitiesAsync(ct).ConfigureAwait(false)), ct)),
            "catalog", defs, MetadataPermissions.CustomFieldsRead);
        Tag(g.MapGet("/custom-fields", ([FromQuery] string? entityType, ICustomFieldAdministration s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, MetadataPermissions.CustomFieldsRead, async () => Results.Ok(await s.ListAsync(entityType, ct).ConfigureAwait(false)), ct)),
            "catalog", defs, MetadataPermissions.CustomFieldsRead);
        Wide(g.MapPost("/custom-fields", (CustomFieldCreate body, ICustomFieldAdministration s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, MetadataPermissions.CustomFieldsCreate, async () =>
            {
                var created = await s.CreateAsync(body, ct).ConfigureAwait(false);
                return Results.Created("/api/cfg/custom-fields/" + created.Id, created);
            }, ct)),
            "create", defs, MetadataPermissions.CustomFieldsCreate);
        Wide(g.MapPut("/custom-fields/{id:guid}", (Guid id, CustomFieldEdit body, ICustomFieldAdministration s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, MetadataPermissions.CustomFieldsUpdate, async () => Results.Ok(await s.EditAsync(id, body, ct).ConfigureAwait(false)), ct)),
            "record_action", defs, MetadataPermissions.CustomFieldsUpdate);
        Tag(g.MapGet("/custom-fields/{id:guid}/uses", (Guid id, IDependencies s, IPermissionChecker p, CancellationToken ct) =>
            DependencyAnswers.UsesAsync(DependencyKinds.CustomField, MetadataPermissions.CustomFieldsRead, id, s, p, ct)), "record_action", defs, MetadataPermissions.CustomFieldsRead); // S1.74d2 (FR-ADM-NAV-06)
        Wide(g.MapPost("/custom-fields/{id:guid}/retire", (Guid id, CustomFieldState body, ICustomFieldAdministration s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, MetadataPermissions.CustomFieldsUpdate, async () => Results.Ok(await s.SetStateAsync(id, body, restore: false, ct).ConfigureAwait(false)), ct)),
            "record_action", defs, MetadataPermissions.CustomFieldsUpdate);
        Wide(g.MapPost("/custom-fields/{id:guid}/restore", (Guid id, CustomFieldState body, ICustomFieldAdministration s, IPermissionChecker p, CancellationToken ct) =>
            RunAsync(p, MetadataPermissions.CustomFieldsUpdate, async () => Results.Ok(await s.SetStateAsync(id, body, restore: true, ct).ConfigureAwait(false)), ct)),
            "record_action", defs, MetadataPermissions.CustomFieldsUpdate);

        // The fields a record form shows: for anyone who may read the table (checked in the service), so no administrator permission.
        app.MapGet("/api/kernel/custom-fields/{entityType}", async (string entityType, [FromQuery] Guid? companyId, ICustomFieldAdministration s, IPermissionChecker p, CancellationToken ct) =>
            await p.HasPermissionAsync(IdentityPermissions.SelfManage, ct).ConfigureAwait(false)
                ? await s.FormAsync(entityType, companyId, ct).ConfigureAwait(false) is { } form ? Results.Ok(form) : Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "errors.data.not_found")
                : Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "errors.access.forbidden"))
            .WithTags("kernel.custom_fields")
            .WithMetadata(new IdentityEndpointMetadata("self", IdentityPermissions.SelfManage, AllowedWhenReadOnly: true));
    }

    private static async Task<IResult> RunAsync(IPermissionChecker permissions, string permission, Func<Task<IResult>> action, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(permission, cancellationToken).ConfigureAwait(false))
        {
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "errors.access.forbidden");
        }

        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (MetadataRefusedException refusal)
        {
            return refusal.Field is { } field
                ? Results.ValidationProblem(new Dictionary<string, string[]> { [field] = [refusal.ErrorKey] }, statusCode: refusal.Status, title: refusal.ErrorKey)
                : Results.Problem(statusCode: refusal.Status, title: refusal.ErrorKey);
        }
    }

    private static IResult NotFound() => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "errors.data.not_found");

    /// <summary>A write of something that belongs to the whole customer: the right must cover all companies (S1.94, R-2860).</summary>
    private static void Wide(RouteHandlerBuilder endpoint, string kind, string resource, string permission) => Tag(Generated.GeneratedEndpointSupport.ForAllCompanies(endpoint, permission), kind, resource, permission);

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithMetadata(new AccessEndpointMetadata(kind, resource, permission));
}
