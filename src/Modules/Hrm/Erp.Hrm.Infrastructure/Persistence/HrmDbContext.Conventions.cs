using System.Text.Json;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Domain.Generated;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Erp.Hrm.Infrastructure.Generated;

/// <summary>Model conventions of the HR context that the generated mapping does not express (hand-written part of the generated context).</summary>
public sealed partial class HrmDbContext
{
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);
        configurationBuilder.Conventions.Add(_ => new DayExplanationStorageConvention());
    }
}

/// <summary>
/// S1.52b (CR-130 c, R-527): a day result's explanation is written in its compact stored form and read back as the full JSON the engine made
/// (<see cref="DayExplanationStorage"/>), for every reader through this context: the engine's comparison, the hand-written answers and the generated read API alike.
/// </summary>
internal sealed class DayExplanationStorageConvention : IModelFinalizingConvention
{
    public static readonly ValueConverter<JsonDocument, JsonDocument> Converter = new(
        full => Stored(full),
        stored => Full(stored));

    public void ProcessModelFinalizing(IConventionModelBuilder modelBuilder, IConventionContext<IConventionModelBuilder> context)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.Metadata.FindEntityType(typeof(AttendanceDay))?.FindProperty(nameof(AttendanceDay.Explanation))?.Builder.HasConversion(Converter);
    }

    private static JsonDocument Stored(JsonDocument full) => JsonDocument.Parse(DayExplanationStorage.Compact(full.RootElement).ToJsonString());

    private static JsonDocument Full(JsonDocument stored) =>
        DayExplanationStorage.IsCompact(stored.RootElement) ? JsonDocument.Parse(DayExplanationStorage.Expand(stored.RootElement).GetRawText()) : stored;
}
