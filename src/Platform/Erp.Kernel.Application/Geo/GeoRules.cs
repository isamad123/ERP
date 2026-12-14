using System.Globalization;
using System.Text;
using System.Text.Json;
using Erp.Kernel.Contracts.Geo;

namespace Erp.Kernel.Application.Geo;

/// <summary>
/// The kernel's geospatial rules (slice S1.64a Build item 1; FR-KRN-GEO-01, FR-HRM-ATT-25, -26, -32, BR-ATT-A; D-36: no database extension). Pure and deterministic.
/// The method is written down in <c>docs/runbooks/geo-method.md</c>:
/// <list type="bullet">
/// <item>Distances between two points are great-circle distances on a sphere of radius <see cref="EarthRadiusM"/> (haversine).</item>
/// <item>Polygon tests project the vertices onto a flat plane around a reference point (equirectangular: east = R·Δλ·cos φ₀, north = R·Δφ), then use ray casting for
/// containment and point-to-segment distances for the boundary distance. Over the largest boundary the service takes (<see cref="MaxExtentM"/>) the error stays far below
/// a phone's reported accuracy.</item>
/// <item>Boundaries are refused near the poles (beyond ±<see cref="MaxAbsLatitude"/>°) and across the date line, where that projection breaks down.</item>
/// <item>Results are rounded to the centimetre (<c>MidpointRounding.AwayFromZero</c>) before they are compared, so the same inputs always give the same answer.</item>
/// </list>
/// Trigonometry uses <see cref="double"/>; every input and answer is <see cref="decimal"/> (coordinates with six places, metres with two).
/// </summary>
public static class GeoRules
{
    /// <summary>Mean earth radius in metres (IUGG R1).</summary>
    public const double EarthRadiusM = 6_371_008.8;

    /// <summary>The largest latitude a boundary may reach: beyond it the flat projection of the polygon tests is not trusted (the poles are refused).</summary>
    public const decimal MaxAbsLatitude = 85m;

    /// <summary>The largest distance from a boundary's centre to its edge the service takes (a method limit: 100 km).</summary>
    public const decimal MaxExtentM = 100_000m;

    /// <summary>The fewest and most vertices of a polygon (FR-HRM-ATT-25; the slice's limit of 200).</summary>
    public const int MinVertices = 3;
    public const int MaxVertices = 200;

    public const string KindKey = "errors.geo.kind";
    public const string ShapeKey = "errors.geo.shape";
    public const string CoordinateRange = "errors.geo.coordinate_range";
    public const string NearPole = "errors.geo.near_pole";
    public const string CrossesDateLine = "errors.geo.crosses_date_line";
    public const string RadiusRequired = "errors.geo.radius_required";
    public const string RadiusPositive = "errors.geo.radius_positive";
    public const string RadiusBelowMinimum = "errors.geo.radius_below_minimum";
    public const string RadiusAboveMaximum = "errors.geo.radius_above_maximum";
    public const string TooLarge = "errors.geo.too_large";
    public const string VertexCount = "errors.geo.vertex_count";
    public const string RepeatedVertex = "errors.geo.repeated_vertex";
    public const string NoArea = "errors.geo.no_area";
    public const string SelfIntersecting = "errors.geo.self_intersecting";
    public const string FileTooLarge = "errors.geo.file_too_large";
    public const string FileInvalid = "errors.geo.file_invalid";
    public const string UnsupportedGeometry = "errors.geo.unsupported_geometry";
    public const string HolesNotSupported = "errors.geo.holes_not_supported";
    public const string TooManyShapes = "errors.geo.too_many_shapes";
    public const string NoShapes = "errors.geo.no_shapes";

    private const double Epsilon = 1e-6; // metres in the flat plane

    // ------------------------------------------------------------------ distances

    /// <summary>The great-circle distance in metres, unrounded.</summary>
    public static double Haversine(GeoPoint from, GeoPoint to)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        var p1 = Rad(from.Latitude);
        var p2 = Rad(to.Latitude);
        var dp = p2 - p1;
        var dl = Rad(to.Longitude) - Rad(from.Longitude);
        var a = Math.Sin(dp / 2) * Math.Sin(dp / 2) + Math.Cos(p1) * Math.Cos(p2) * Math.Sin(dl / 2) * Math.Sin(dl / 2);
        return 2 * EarthRadiusM * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }

    /// <summary>The great-circle distance in metres, rounded to the centimetre.</summary>
    public static decimal Distance(GeoPoint from, GeoPoint to) => Metres(Haversine(from, to));

    /// <summary>The centre of a boundary: a circle's centre, a polygon's vertex average.</summary>
    public static GeoPoint Centre(GeoShape shape)
    {
        ArgumentNullException.ThrowIfNull(shape);
        if (shape.Kind == GeoShapeKinds.Circle)
        {
            return shape.Center!;
        }

        var v = Ring(shape.Vertices);
        return new GeoPoint(Math.Round(v.Average(p => p.Latitude), 6, MidpointRounding.AwayFromZero), Math.Round(v.Average(p => p.Longitude), 6, MidpointRounding.AwayFromZero));
    }

    /// <summary>
    /// The signed distance of a position from a valid boundary in metres (negative inside, positive outside), unrounded. A circle: distance from the centre less
    /// the radius. A polygon: the distance to the nearest edge, negative when the position is inside (ray casting) — both in the flat plane around the position; a position more
    /// than twice <see cref="MaxExtentM"/> from the polygon's centre is outside, at a lower bound of its distance (review S1.64 M1).
    /// </summary>
    public static double SignedDistance(GeoShape shape, GeoPoint position)
    {
        ArgumentNullException.ThrowIfNull(shape);
        ArgumentNullException.ThrowIfNull(position);
        if (shape.Kind == GeoShapeKinds.Circle)
        {
            return Haversine(shape.Center!, position) - (double)shape.RadiusM!.Value;
        }

        // Review S1.64 M1: far from the boundary the flat plane around the position would wrap longitudes (a position at the opposite meridian looked inside).
        // A valid polygon lies within MaxExtentM of its centre, so a position beyond twice that is outside; its distance from the centre less the farthest
        // corner's is a lower bound of the true distance, far above any tolerance or accuracy.
        var ring = Ring(shape.Vertices);
        var centre = Centre(shape);
        var fromCentre = Haversine(centre, position);
        if (fromCentre > 2 * (double)MaxExtentM)
        {
            return fromCentre - ring.Max(p => Haversine(centre, p));
        }

        var plane = Project(ring, position);
        var distance = double.MaxValue;
        for (var i = 0; i < plane.Count; i++)
        {
            distance = Math.Min(distance, SegmentDistance(0, 0, plane[i], plane[(i + 1) % plane.Count]));
        }

        return Contains(plane, 0, 0) ? -distance : distance;
    }

    /// <summary>The accuracy-aware test (BR-ATT-A, slice S1.64 finding 6); see <see cref="IGeoService.Judge"/>.</summary>
    public static GeoJudgement Judge(GeoShape boundary, GeoPoint position, decimal accuracyM, decimal toleranceM, decimal? accuracyThresholdM)
    {
        ArgumentNullException.ThrowIfNull(boundary);
        ArgumentNullException.ThrowIfNull(position);
        ArgumentOutOfRangeException.ThrowIfNegative(accuracyM);
        ArgumentOutOfRangeException.ThrowIfNegative(toleranceM);
        var signed = Metres(SignedDistance(boundary, position));
        var centre = Distance(Centre(boundary), position);
        string result;
        if (accuracyThresholdM is { } threshold && accuracyM > threshold)
        {
            result = GeoResults.AccuracyInsufficient;
        }
        else if (signed + accuracyM <= toleranceM)
        {
            result = GeoResults.Inside;
        }
        else if (signed - accuracyM > toleranceM)
        {
            result = GeoResults.Outside;
        }
        else
        {
            result = GeoResults.AccuracyInsufficient;
        }

        return new GeoJudgement(result, signed, centre);
    }

    // ------------------------------------------------------------------ validation

    /// <summary>The reasons a boundary cannot be stored; empty when it is valid (FR-HRM-ATT-25, -26, -32).</summary>
    public static IReadOnlyList<GeoProblem> Validate(GeoShape shape, GeoLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        var problems = new List<GeoProblem>();
        if (shape is null || shape.Kind is not (GeoShapeKinds.Circle or GeoShapeKinds.Polygon))
        {
            problems.Add(new GeoProblem(KindKey, "shape"));
            return problems;
        }

        if (shape.Kind == GeoShapeKinds.Circle)
        {
            ValidateCircle(shape, limits, problems);
        }
        else
        {
            ValidatePolygon(shape, problems);
        }

        return problems;
    }

    private static void ValidateCircle(GeoShape shape, GeoLimits limits, List<GeoProblem> problems)
    {
        if (shape.Vertices is { Count: > 0 })
        {
            problems.Add(new GeoProblem(ShapeKey, "vertices"));
        }

        if (shape.Center is null)
        {
            problems.Add(new GeoProblem(ShapeKey, "center"));
        }
        else
        {
            PointProblems(shape.Center, "center", problems);
        }

        if (shape.RadiusM is not { } radius)
        {
            problems.Add(new GeoProblem(RadiusRequired, "radiusM"));
            return;
        }

        if (radius <= 0)
        {
            problems.Add(new GeoProblem(RadiusPositive, "radiusM"));
            return;
        }

        if (limits.MinRadiusM is { } min && radius < min)
        {
            problems.Add(new GeoProblem(RadiusBelowMinimum, "radiusM"));
        }

        if (limits.MaxRadiusM is { } max && radius > max)
        {
            problems.Add(new GeoProblem(RadiusAboveMaximum, "radiusM"));
        }

        if (radius > MaxExtentM)
        {
            problems.Add(new GeoProblem(TooLarge, "radiusM"));
            return;
        }

        if (problems.Count > 0 || shape.Center is null)
        {
            return;
        }

        // The circle's reach in degrees: north and south along a meridian, east and west along its parallel.
        var reachLat = (double)radius / EarthRadiusM * 180 / Math.PI;
        if (Math.Abs((double)shape.Center.Latitude) + reachLat > (double)MaxAbsLatitude)
        {
            problems.Add(new GeoProblem(NearPole, "center"));
            return;
        }

        var reachLon = reachLat / Math.Cos(Rad(shape.Center.Latitude));
        if (Math.Abs((double)shape.Center.Longitude) + reachLon > 180)
        {
            problems.Add(new GeoProblem(CrossesDateLine, "center"));
        }
    }

    private static void ValidatePolygon(GeoShape shape, List<GeoProblem> problems)
    {
        if (shape.Center is not null || shape.RadiusM is not null)
        {
            problems.Add(new GeoProblem(ShapeKey, "shape"));
        }

        if (shape.Vertices is null)
        {
            problems.Add(new GeoProblem(VertexCount, "vertices"));
            return;
        }

        var ring = Ring(shape.Vertices);
        if (ring.Count is < MinVertices or > MaxVertices)
        {
            problems.Add(new GeoProblem(VertexCount, "vertices"));
            return;
        }

        var before = problems.Count;
        for (var i = 0; i < ring.Count; i++)
        {
            PointProblems(ring[i], $"vertices[{i}]", problems);
        }

        if (problems.Count > before)
        {
            return;
        }

        for (var i = 0; i < ring.Count; i++)
        {
            var next = ring[(i + 1) % ring.Count];
            if (Math.Abs(next.Longitude - ring[i].Longitude) > 180)
            {
                problems.Add(new GeoProblem(CrossesDateLine, $"vertices[{i}]"));
                return;
            }

            if (next == ring[i])
            {
                problems.Add(new GeoProblem(RepeatedVertex, $"vertices[{(i + 1) % ring.Count}]"));
                return;
            }
        }

        if (ring.Max(p => p.Longitude) - ring.Min(p => p.Longitude) > 180)
        {
            problems.Add(new GeoProblem(CrossesDateLine, "vertices"));
            return;
        }

        var centre = Centre(shape);
        if (ring.Any(p => Haversine(centre, p) > (double)MaxExtentM))
        {
            problems.Add(new GeoProblem(TooLarge, "vertices"));
            return;
        }

        var plane = Project(ring, centre);
        if (SelfIntersection(plane) is { } at)
        {
            problems.Add(new GeoProblem(SelfIntersecting, $"vertices[{at}]"));
            return;
        }

        if (Math.Abs(Area(plane)) < Epsilon)
        {
            problems.Add(new GeoProblem(NoArea, "vertices"));
        }
    }

    private static void PointProblems(GeoPoint p, string path, List<GeoProblem> problems)
    {
        if (p.Latitude is < -90 or > 90 || p.Longitude is < -180 or > 180)
        {
            problems.Add(new GeoProblem(CoordinateRange, path));
        }
        else if (Math.Abs(p.Latitude) > MaxAbsLatitude)
        {
            problems.Add(new GeoProblem(NearPole, path));
        }
    }

    /// <summary>The index of the first edge that crosses or touches a non-neighbouring edge (or folds back on its neighbour), or null.</summary>
    private static int? SelfIntersection(List<(double X, double Y)> plane)
    {
        var n = plane.Count;
        for (var i = 0; i < n; i++)
        {
            var a1 = plane[i];
            var a2 = plane[(i + 1) % n];
            for (var j = i + 1; j < n; j++)
            {
                var b1 = plane[j];
                var b2 = plane[(j + 1) % n];
                var neighbours = j == i + 1 || (i == 0 && j == n - 1);
                if (neighbours)
                {
                    // Neighbours share one vertex; they must not run back along each other.
                    var shared = j == i + 1 ? a2 : a1;
                    var otherA = j == i + 1 ? a1 : a2;
                    var otherB = j == i + 1 ? b2 : b1;
                    if (Math.Abs(Cross(shared, otherA, otherB)) < Epsilon && Dot(shared, otherA, otherB) > 0)
                    {
                        return j;
                    }

                    continue;
                }

                if (SegmentsTouch(a1, a2, b1, b2))
                {
                    return j;
                }
            }
        }

        return null;
    }

    // ------------------------------------------------------------------ overlap

    /// <summary>True when two valid boundaries share area or touch (FR-HRM-ATT-32's warning).</summary>
    public static bool Overlaps(GeoShape first, GeoShape second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        if (first.Kind == GeoShapeKinds.Circle && second.Kind == GeoShapeKinds.Circle)
        {
            return Haversine(first.Center!, second.Center!) <= (double)(first.RadiusM!.Value + second.RadiusM!.Value);
        }

        if (first.Kind == GeoShapeKinds.Circle)
        {
            return SignedDistance(second, first.Center!) <= (double)first.RadiusM!.Value;
        }

        if (second.Kind == GeoShapeKinds.Circle)
        {
            return SignedDistance(first, second.Center!) <= (double)second.RadiusM!.Value;
        }

        var origin = Centre(first);
        var a = Project(Ring(first.Vertices), origin);
        var b = Project(Ring(second.Vertices), origin);
        for (var i = 0; i < a.Count; i++)
        {
            for (var j = 0; j < b.Count; j++)
            {
                if (SegmentsTouch(a[i], a[(i + 1) % a.Count], b[j], b[(j + 1) % b.Count]))
                {
                    return true;
                }
            }
        }

        return Contains(b, a[0].X, a[0].Y) || Contains(a, b[0].X, b[0].Y);
    }

    // ------------------------------------------------------------------ GeoJSON

    /// <summary>Reads a GeoJSON boundary file; see <see cref="IGeoService.ReadGeoJson"/>.</summary>
    public static GeoImportResult ReadGeoJson(string text, int maxBytes, int maxShapes, GeoLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        if (string.IsNullOrWhiteSpace(text))
        {
            return Refused(new GeoProblem(NoShapes, "file"));
        }

        if (Encoding.UTF8.GetByteCount(text) > maxBytes)
        {
            return Refused(new GeoProblem(FileTooLarge, "file"));
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 16 });
        }
        catch (JsonException)
        {
            return Refused(new GeoProblem(FileInvalid, "file"));
        }

        using (doc)
        {
            var features = new List<(JsonElement Geometry, string? Name, string Path)>();
            var root = doc.RootElement;
            var type = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            switch (type)
            {
                case "FeatureCollection":
                    if (!root.TryGetProperty("features", out var list) || list.ValueKind != JsonValueKind.Array)
                    {
                        return Refused(new GeoProblem(FileInvalid, "file"));
                    }

                    var index = 0;
                    foreach (var f in list.EnumerateArray())
                    {
                        if (!Feature(f, $"features[{index}]", features, out var problem))
                        {
                            return Refused(problem!);
                        }

                        index++;
                    }

                    break;
                case "Feature":
                    if (!Feature(root, "features[0]", features, out var single))
                    {
                        return Refused(single!);
                    }

                    break;
                case "Polygon" or "Point":
                    features.Add((root, null, "features[0]"));
                    break;
                case null:
                    return Refused(new GeoProblem(FileInvalid, "file"));
                default:
                    return Refused(new GeoProblem(UnsupportedGeometry, "file"));
            }

            if (features.Count == 0)
            {
                return Refused(new GeoProblem(NoShapes, "file"));
            }

            if (features.Count > maxShapes)
            {
                return Refused(new GeoProblem(TooManyShapes, "file"));
            }

            var shapes = new List<GeoImportedShape>();
            var problems = new List<GeoProblem>();
            foreach (var (geometry, name, path) in features)
            {
                var (shape, problem) = ShapeOf(geometry, path);
                if (problem is not null)
                {
                    problems.Add(problem);
                    continue;
                }

                var found = Validate(shape!, limits);
                if (found.Count > 0)
                {
                    problems.AddRange(found.Select(p => new GeoProblem(p.Key, path + "." + p.Path)));
                    continue;
                }

                shapes.Add(new GeoImportedShape(name, shape!));
            }

            return problems.Count > 0 ? new GeoImportResult([], problems) : new GeoImportResult(shapes, []);
        }
    }

    /// <summary>A boundary as a GeoJSON Feature; see <see cref="IGeoService.ToGeoJson"/>.</summary>
    public static string ToGeoJson(GeoShape shape, string? name)
    {
        ArgumentNullException.ThrowIfNull(shape);
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            w.WriteString("type", "Feature");
            w.WriteStartObject("geometry");
            if (shape.Kind == GeoShapeKinds.Circle)
            {
                w.WriteString("type", "Point");
                w.WriteStartArray("coordinates");
                w.WriteNumberValue(shape.Center!.Longitude);
                w.WriteNumberValue(shape.Center.Latitude);
                w.WriteEndArray();
            }
            else
            {
                w.WriteString("type", "Polygon");
                w.WriteStartArray("coordinates");
                w.WriteStartArray();
                var ring = Ring(shape.Vertices);
                foreach (var p in ring.Append(ring[0]))
                {
                    w.WriteStartArray();
                    w.WriteNumberValue(p.Longitude);
                    w.WriteNumberValue(p.Latitude);
                    w.WriteEndArray();
                }

                w.WriteEndArray();
                w.WriteEndArray();
            }

            w.WriteEndObject();
            w.WriteStartObject("properties");
            if (name is not null)
            {
                w.WriteString("name", name);
            }

            if (shape.Kind == GeoShapeKinds.Circle)
            {
                w.WriteNumber("radius", shape.RadiusM!.Value);
            }

            w.WriteEndObject();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static bool Feature(JsonElement f, string path, List<(JsonElement, string?, string)> into, out GeoProblem? problem)
    {
        problem = null;
        if (f.ValueKind != JsonValueKind.Object || !f.TryGetProperty("type", out var t) || t.ValueKind != JsonValueKind.String || t.GetString() != "Feature"
            || !f.TryGetProperty("geometry", out var g) || g.ValueKind != JsonValueKind.Object)
        {
            problem = new GeoProblem(FileInvalid, path);
            return false;
        }

        string? name = null;
        if (f.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object && props.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
        {
            name = n.GetString();
        }

        // A Point's radius is a property of its feature; carry it on the geometry for the reader.
        into.Add((Merge(g, props), name, path));
        return true;
    }

    private static JsonElement Merge(JsonElement geometry, JsonElement props)
    {
        if (props.ValueKind != JsonValueKind.Object || !props.TryGetProperty("radius", out var radius))
        {
            return geometry;
        }

        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            foreach (var p in geometry.EnumerateObject().Where(p => p.Name != "radius"))
            {
                p.WriteTo(w);
            }

            w.WritePropertyName("radius");
            radius.WriteTo(w);
            w.WriteEndObject();
        }

        using var merged = JsonDocument.Parse(stream.ToArray());
        return merged.RootElement.Clone();
    }

    private static (GeoShape? Shape, GeoProblem? Problem) ShapeOf(JsonElement g, string path)
    {
        var type = g.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        if (!g.TryGetProperty("coordinates", out var c) || c.ValueKind != JsonValueKind.Array)
        {
            return (null, new GeoProblem(type is "Polygon" or "Point" ? FileInvalid : UnsupportedGeometry, path));
        }

        if (type == "Point")
        {
            var point = Position(c);
            if (point is null)
            {
                return (null, new GeoProblem(FileInvalid, path));
            }

            if (!g.TryGetProperty("radius", out var r) || r.ValueKind != JsonValueKind.Number || !r.TryGetDecimal(out var radius))
            {
                return (null, new GeoProblem(RadiusRequired, path + ".radiusM"));
            }

            return (GeoShape.Circle(point, Math.Round(radius, 2, MidpointRounding.AwayFromZero)), null);
        }

        if (type != "Polygon")
        {
            return (null, new GeoProblem(UnsupportedGeometry, path));
        }

        if (c.GetArrayLength() != 1)
        {
            return (null, new GeoProblem(c.GetArrayLength() > 1 ? HolesNotSupported : FileInvalid, path));
        }

        var ring = c[0];
        if (ring.ValueKind != JsonValueKind.Array || ring.GetArrayLength() > MaxVertices + 1)
        {
            return (null, new GeoProblem(ring.ValueKind == JsonValueKind.Array ? VertexCount : FileInvalid, path + ".vertices"));
        }

        var vertices = new List<GeoPoint>();
        foreach (var position in ring.EnumerateArray())
        {
            if (Position(position) is not { } p)
            {
                return (null, new GeoProblem(FileInvalid, path));
            }

            vertices.Add(p);
        }

        return (GeoShape.Polygon(Ring(vertices)), null);
    }

    private static GeoPoint? Position(JsonElement c)
    {
        if (c.ValueKind != JsonValueKind.Array || c.GetArrayLength() is < 2 or > 3
            || c[0].ValueKind != JsonValueKind.Number || c[1].ValueKind != JsonValueKind.Number
            || !c[0].TryGetDecimal(out var lon) || !c[1].TryGetDecimal(out var lat))
        {
            return null;
        }

        return new GeoPoint(Math.Round(lat, 6, MidpointRounding.AwayFromZero), Math.Round(lon, 6, MidpointRounding.AwayFromZero));
    }

    private static GeoImportResult Refused(GeoProblem problem) => new([], [problem]);

    // ------------------------------------------------------------------ plane helpers

    /// <summary>The vertices without a repeated closing vertex.</summary>
    public static IReadOnlyList<GeoPoint> Ring(IReadOnlyList<GeoPoint> vertices)
    {
        ArgumentNullException.ThrowIfNull(vertices);
        return vertices.Count > 1 && vertices[0] == vertices[^1] ? [.. vertices.Take(vertices.Count - 1)] : vertices;
    }

    private static List<(double X, double Y)> Project(IReadOnlyList<GeoPoint> points, GeoPoint origin)
    {
        var cos = Math.Cos(Rad(origin.Latitude));
        return [.. points.Select(p =>
        {
            var dl = (double)(p.Longitude - origin.Longitude);
            if (dl > 180)
            {
                dl -= 360;
            }
            else if (dl < -180)
            {
                dl += 360;
            }

            return (EarthRadiusM * dl * Math.PI / 180 * cos, EarthRadiusM * (double)(p.Latitude - origin.Latitude) * Math.PI / 180);
        })];
    }

    private static bool Contains(List<(double X, double Y)> polygon, double x, double y)
    {
        var inside = false;
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
        {
            var (xi, yi) = polygon[i];
            var (xj, yj) = polygon[j];
            if ((yi > y) != (yj > y) && x < (xj - xi) * (y - yi) / (yj - yi) + xi)
            {
                inside = !inside;
            }
        }

        return inside;
    }

    private static double SegmentDistance(double px, double py, (double X, double Y) a, (double X, double Y) b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var length = dx * dx + dy * dy;
        var t = length == 0 ? 0 : Math.Clamp(((px - a.X) * dx + (py - a.Y) * dy) / length, 0, 1);
        var cx = a.X + t * dx - px;
        var cy = a.Y + t * dy - py;
        return Math.Sqrt(cx * cx + cy * cy);
    }

    private static double Area(List<(double X, double Y)> plane)
    {
        double sum = 0;
        for (var i = 0; i < plane.Count; i++)
        {
            var (x1, y1) = plane[i];
            var (x2, y2) = plane[(i + 1) % plane.Count];
            sum += x1 * y2 - x2 * y1;
        }

        return sum / 2;
    }

    private static double Cross((double X, double Y) o, (double X, double Y) a, (double X, double Y) b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

    private static double Dot((double X, double Y) o, (double X, double Y) a, (double X, double Y) b) => (a.X - o.X) * (b.X - o.X) + (a.Y - o.Y) * (b.Y - o.Y);

    private static bool OnSegment((double X, double Y) p, (double X, double Y) a, (double X, double Y) b) =>
        p.X <= Math.Max(a.X, b.X) + Epsilon && p.X >= Math.Min(a.X, b.X) - Epsilon && p.Y <= Math.Max(a.Y, b.Y) + Epsilon && p.Y >= Math.Min(a.Y, b.Y) - Epsilon;

    private static int Orientation((double X, double Y) a, (double X, double Y) b, (double X, double Y) c)
    {
        var v = Cross(a, b, c);
        return Math.Abs(v) < Epsilon ? 0 : v > 0 ? 1 : -1;
    }

    /// <summary>True when two segments cross or touch (an end on the other segment, or collinear overlap).</summary>
    private static bool SegmentsTouch((double X, double Y) p1, (double X, double Y) p2, (double X, double Y) q1, (double X, double Y) q2)
    {
        var o1 = Orientation(p1, p2, q1);
        var o2 = Orientation(p1, p2, q2);
        var o3 = Orientation(q1, q2, p1);
        var o4 = Orientation(q1, q2, p2);
        if (o1 != o2 && o3 != o4)
        {
            return true;
        }

        return (o1 == 0 && OnSegment(q1, p1, p2)) || (o2 == 0 && OnSegment(q2, p1, p2)) || (o3 == 0 && OnSegment(p1, q1, q2)) || (o4 == 0 && OnSegment(p2, q1, q2));
    }

    private static double Rad(decimal degrees) => (double)degrees * Math.PI / 180;

    private static decimal Metres(double value) => Math.Round((decimal)value, 2, MidpointRounding.AwayFromZero);

    /// <summary>A coordinate as text with six decimal places (invariant culture), as logs never show it and exports write it.</summary>
    public static string Text(decimal coordinate) => coordinate.ToString("0.000000", CultureInfo.InvariantCulture);
}

/// <summary>The kernel's <see cref="IGeoService"/> over <see cref="GeoRules"/> (registered as a singleton in both hosts).</summary>
public sealed class GeoService : IGeoService
{
    public decimal Distance(GeoPoint origin, GeoPoint destination) => GeoRules.Distance(origin, destination);

    public GeoJudgement Judge(GeoShape boundary, GeoPoint position, decimal accuracyM, decimal toleranceM, decimal? accuracyThresholdM) =>
        GeoRules.Judge(boundary, position, accuracyM, toleranceM, accuracyThresholdM);

    public IReadOnlyList<GeoProblem> Validate(GeoShape boundary, GeoLimits limits) => GeoRules.Validate(boundary, limits);

    public bool Overlaps(GeoShape first, GeoShape second) => GeoRules.Overlaps(first, second);

    public GeoImportResult ReadGeoJson(string text, int maxBytes, int maxShapes, GeoLimits limits) => GeoRules.ReadGeoJson(text, maxBytes, maxShapes, limits);

    public string ToGeoJson(GeoShape boundary, string? name) => GeoRules.ToGeoJson(boundary, name);
}
