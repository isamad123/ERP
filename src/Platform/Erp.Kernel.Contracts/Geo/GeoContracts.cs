namespace Erp.Kernel.Contracts.Geo;

/// <summary>A point on the earth in decimal degrees (WGS 84), six decimal places as stored (<c>numeric(9,6)</c>, about 0.11 m).</summary>
public sealed record GeoPoint(decimal Latitude, decimal Longitude);

/// <summary>The shape kinds of a boundary (FR-KRN-GEO-01): a circle (centre and radius in metres) or a polygon (one outer ring, no holes).</summary>
public static class GeoShapeKinds
{
    public const string Circle = "circle";
    public const string Polygon = "polygon";
}

/// <summary>
/// A boundary (FR-KRN-GEO-01, FR-HRM-ATT-25): a circle has <see cref="Center"/> and <see cref="RadiusM"/> and no vertices; a polygon has its vertices in order
/// (the closing vertex is not repeated) and no centre or radius. Validated by <see cref="IGeoService.Validate"/> before it is stored.
/// </summary>
public sealed record GeoShape(string Kind, GeoPoint? Center, decimal? RadiusM, IReadOnlyList<GeoPoint> Vertices)
{
    public static GeoShape Circle(GeoPoint center, decimal radiusM) => new(GeoShapeKinds.Circle, center, radiusM, []);

    public static GeoShape Polygon(IReadOnlyList<GeoPoint> vertices) => new(GeoShapeKinds.Polygon, null, null, vertices);
}

/// <summary>The customer's limits a boundary must keep (FR-HRM-ATT-26, -32): the least and greatest radius in metres; null means the customer set none.</summary>
public sealed record GeoLimits(decimal? MinRadiusM, decimal? MaxRadiusM);

/// <summary>One reason a boundary is refused: a localization key and the place it concerns (<c>center</c>, <c>radiusM</c>, <c>vertices[3]</c>, <c>vertices</c>).</summary>
public sealed record GeoProblem(string Key, string Path);

/// <summary>The results of the accuracy-aware test (BR-ATT-A, method note <c>docs/runbooks/geo-method.md</c>).</summary>
public static class GeoResults
{
    public const string Inside = "inside";
    public const string Outside = "outside";
    public const string AccuracyInsufficient = "accuracy_insufficient";
}

/// <summary>
/// The answer of the accuracy-aware test: the result, the signed distance from the boundary in metres (negative inside, positive outside; rounded to the
/// centimetre) and the distance from the boundary's centre (a circle's centre, a polygon's vertex average) in metres.
/// </summary>
public sealed record GeoJudgement(string Result, decimal BoundaryDistanceM, decimal CentreDistanceM);

/// <summary>One shape read from a boundary file, with the name its feature carried (or null).</summary>
public sealed record GeoImportedShape(string? Name, GeoShape Shape);

/// <summary>What a boundary file gave: the shapes, or the reasons it was refused (a refused file gives no shape).</summary>
public sealed record GeoImportResult(IReadOnlyList<GeoImportedShape> Shapes, IReadOnlyList<GeoProblem> Problems);

/// <summary>
/// The kernel's geospatial service (KER-01, FR-KRN-GEO-01; D-36): distances and point-in-boundary tests are computed in the application, never by a
/// database extension. Pure and deterministic: the same inputs always give the same answer. Distances are on a sphere of radius 6,371,008.8 m (haversine);
/// a polygon is measured in a local flat projection around the tested point (the method note gives the error bounds). A business module never computes a
/// distance itself (BR-ATT-A).
/// </summary>
public interface IGeoService
{
    /// <summary>The great-circle distance between two points in metres, rounded to the centimetre.</summary>
    decimal Distance(GeoPoint origin, GeoPoint destination);

    /// <summary>
    /// The accuracy-aware test of a reported position against a boundary (BR-ATT-A): inside when the position is inside even if it is off by the whole reported
    /// accuracy (signed distance + accuracy &lt;= tolerance), outside when it is outside even then (signed distance - accuracy &gt; tolerance), otherwise accuracy
    /// insufficient; also accuracy insufficient when the reported accuracy is above <paramref name="accuracyThresholdM"/> (when given).
    /// </summary>
    GeoJudgement Judge(GeoShape boundary, GeoPoint position, decimal accuracyM, decimal toleranceM, decimal? accuracyThresholdM);

    /// <summary>The reasons a boundary cannot be stored (empty when it is valid): coordinate ranges, poles and the date line, radius limits, vertex count, self-intersection.</summary>
    IReadOnlyList<GeoProblem> Validate(GeoShape boundary, GeoLimits limits);

    /// <summary>True when two valid boundaries share any area or touch (the warning about overlapping fences of different sites, FR-HRM-ATT-32).</summary>
    bool Overlaps(GeoShape first, GeoShape second);

    /// <summary>
    /// Reads a GeoJSON boundary file (RFC 7946: a FeatureCollection, a Feature or a bare geometry; Polygon with one ring, or Point with a numeric
    /// <c>radius</c> property in metres), at most <paramref name="maxBytes"/> bytes and <paramref name="maxShapes"/> shapes; each shape is validated.
    /// </summary>
    GeoImportResult ReadGeoJson(string text, int maxBytes, int maxShapes, GeoLimits limits);

    /// <summary>The boundary as a GeoJSON Feature (a Polygon, or a Point with the <c>radius</c> property), with <c>name</c> when given: what <see cref="ReadGeoJson"/> reads back.</summary>
    string ToGeoJson(GeoShape boundary, string? name);
}

/// <summary>One place an address search found: a label in the asked language and its point.</summary>
public sealed record AddressMatch(string Label, GeoPoint Point);

/// <summary>
/// An address search provider adapter (FR-HRM-ATT-31, slice S1.64 finding 7): no provider ships and none is hard-coded; a customer's provider account comes with a
/// later adapter registered in the hosts. Without one, the map editor places points by hand or by typed coordinates.
/// </summary>
public interface IAddressSearch
{
    /// <summary>The adapter's code (shown to administrators).</summary>
    string Code { get; }

    Task<IReadOnlyList<AddressMatch>> SearchAsync(string query, string language, int limit, CancellationToken cancellationToken);
}
