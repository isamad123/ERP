using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Learning;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Learning;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Learning;

/// <summary>
/// The mandatory training, certification and learning report endpoints of slice S1.50b (FR-HRM-LND-04, LND-05, GHR-09, FR-XM-32): the rules of mandatory training
/// (made, changed, switched off and applied now), a person's and everybody's required training with waiver, certifications with their expiry state, and three reports
/// (hours and cost, compliance, expiring certifications) by unit. Reads are inside the caller's data scope. The generated reads of
/// <c>/api/hrm/mandatory-training-rules</c> and <c>/api/hrm/training-requirements</c> stay; their generated writes are closed.
/// </summary>
public static class TrainingEndpoints
{
    private static readonly EntitlementMetadata Learning = new("hrm.learning", "hrm");

    public static IEndpointRouteBuilder MapHrmTrainingEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        Tag(app.MapGet("/api/hrm/learning/training-rules", async (Guid? courseId, string? status, ITrainingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RulesAsync(courseId, status, ct).ConfigureAwait(false))), "catalog", "hrm.mandatory_training_rules", LearningPermissions.ReadRules);
        Tag(app.MapPost("/api/hrm/learning/training-rules", async (TrainingRuleInput body, ITrainingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CreateRuleAsync(body, ct).ConfigureAwait(false))), "create", "hrm.mandatory_training_rules", LearningPermissions.ManageRules);
        Tag(app.MapPut("/api/hrm/learning/training-rules/{id:guid}", async (Guid id, TrainingRuleInput body, ITrainingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.UpdateRuleAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.mandatory_training_rules", LearningPermissions.ManageRules);
        Tag(app.MapPost("/api/hrm/learning/training-rules/{id:guid}/deactivate", async (Guid id, LearningRowVersion? body, ITrainingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.DeactivateRuleAsync(id, body?.RowVersion, ct).ConfigureAwait(false))), "record_action", "hrm.mandatory_training_rules", LearningPermissions.ManageRules);
        Tag(app.MapPost("/api/hrm/learning/training-rules/{id:guid}/apply", async (Guid id, ITrainingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ApplyRuleAsync(id, ct).ConfigureAwait(false))), "record_action", "hrm.mandatory_training_rules", LearningPermissions.ManageRules);

        Tag(app.MapGet("/api/hrm/learning/requirements", async (string? status, Guid? unitId, Guid? courseId, Guid? ruleId, Guid? employmentId, int? limit, ITrainingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.RequirementsAsync(status, unitId, courseId, ruleId, employmentId, limit, ct).ConfigureAwait(false))), "catalog", "hrm.training_requirements", LearningPermissions.ReadRequirements);
        Tag(app.MapGet("/api/hrm/learning/my/requirements", async (Guid? employmentId, ITrainingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MyRequirementsAsync(employmentId, ct).ConfigureAwait(false))), "record_action", "hrm.training_requirements", LearningPermissions.ReadRequirements);
        Tag(app.MapPost("/api/hrm/learning/requirements/{id:guid}/waive", async (Guid id, TrainingWaiveInput body, ITrainingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.WaiveAsync(id, body, ct).ConfigureAwait(false))), "record_action", "hrm.training_requirements", LearningPermissions.Waive);

        Tag(app.MapGet("/api/hrm/learning/certifications", async (string? state, Guid? unitId, Guid? employmentId, int? limit, ITrainingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.CertificationsAsync(state, unitId, employmentId, limit, ct).ConfigureAwait(false))), "catalog", "hrm.learning_records", LearningPermissions.ReadRecords);
        Tag(app.MapGet("/api/hrm/learning/my/certifications", async (Guid? employmentId, ITrainingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.MyCertificationsAsync(employmentId, ct).ConfigureAwait(false))), "record_action", "hrm.learning_records", LearningPermissions.ReadRecords);

        Tag(app.MapGet("/api/hrm/learning/reports/hours-cost", async (DateOnly? from, DateOnly? to, ITrainingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.HoursAndCostReportAsync(from, to, ct).ConfigureAwait(false))), "catalog", "hrm.learning_records", LearningPermissions.ReadRecords);
        Tag(app.MapGet("/api/hrm/learning/reports/budget-actual", async (int? year, Guid? unitId, ITrainingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.BudgetActualReportAsync(year, unitId, ct).ConfigureAwait(false))), "catalog", "hrm.learning_records", LearningPermissions.ReadRecords);
        Tag(app.MapGet("/api/hrm/learning/reports/compliance", async (ITrainingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ComplianceReportAsync(ct).ConfigureAwait(false))), "catalog", "hrm.training_requirements", LearningPermissions.ReadRequirements);
        Tag(app.MapGet("/api/hrm/learning/reports/expiring", async (int? withinDays, Guid? unitId, ITrainingService s, CancellationToken ct) =>
            PersonEndpoints.Answer(await s.ExpiringReportAsync(withinDays, unitId, ct).ConfigureAwait(false))), "catalog", "hrm.learning_records", LearningPermissions.ReadRecords);
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags("hrm.learning").WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Learning);
}
