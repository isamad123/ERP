using System.Globalization;
using Erp.Kernel.Application.Geo;
using Erp.Kernel.Contracts.Geo;

namespace Erp.UnitTests.Geo;

/// <summary>
/// The kernel's geospatial rules (slice S1.64a Build item 1; FR-KRN-GEO-01, FR-HRM-ATT-25, -26, -32, BR-ATT-A; D-36): haversine reference values, the
/// accuracy rule table, circles at their edges, concave polygons, holes, self-intersection, the date line and the poles refused, overlap and GeoJSON.
/// </summary>
[Trait("Requirement", "FR-KRN-GEO-01")]
public sealed class GeoRulesTests
{
    private static readonly GeoLimits NoLimits = new(null, null);
    private static readonly GeoPoint Karachi = new(24.860700m, 67.001100m);

    private static GeoPoint P(string lat, string lon) => new(decimal.Parse(lat, CultureInfo.InvariantCulture), decimal.Parse(lon, CultureInfo.InvariantCulture));

    /// <summary>A point the given metres north of <paramref name="from"/> (one degree of latitude is R·π/180 metres on the sphere).</summary>
    private static GeoPoint North(GeoPoint from, double metres) =>
        new(Math.Round(from.Latitude + (decimal)(metres / (GeoRules.EarthRadiusM * Math.PI / 180)), 6, MidpointRounding.AwayFromZero), from.Longitude);

    // ------------------------------------------------------------------ distances

    [Theory]
    [InlineData("0", "0", "1", "0", "111195.08")] // one degree along a meridian
    [InlineData("0", "0", "0", "180", "20015114.44")] // half the equator
    [InlineData("51.5007", "-0.1246", "40.6892", "-74.0445", "5574848.16")] // London to New York
    [InlineData("24.8607", "67.0011", "31.5204", "74.3587", "1033000.26")] // Karachi to Lahore
    [InlineData("24.8607", "67.0011", "24.8607", "67.0011", "0")]
    public void FR_KRN_GEO_01_haversine_reference_values(string lat1, string lon1, string lat2, string lon2, string metres)
    {
        Assert.Equal(decimal.Parse(metres, CultureInfo.InvariantCulture), GeoRules.Distance(P(lat1, lon1), P(lat2, lon2)));
        Assert.Equal(GeoRules.Distance(P(lat1, lon1), P(lat2, lon2)), GeoRules.Distance(P(lat2, lon2), P(lat1, lon1)));
    }

    // ------------------------------------------------------------------ accuracy rule (BR-ATT-A)

    [Theory]
    // distance from the centre, accuracy, tolerance, threshold, expected
    [InlineData(50, 10, 0, null, GeoResults.Inside)] // 50 + 10 <= 100
    [InlineData(90, 10, 0, null, GeoResults.Inside)] // exactly on the inner edge
    [InlineData(95, 10, 0, null, GeoResults.AccuracyInsufficient)] // could be either side
    [InlineData(105, 10, 0, null, GeoResults.AccuracyInsufficient)]
    [InlineData(110, 10, 0, null, GeoResults.AccuracyInsufficient)] // 110 - 10 is not beyond 100
    [InlineData(111, 10, 0, null, GeoResults.Outside)]
    [InlineData(200, 10, 0, null, GeoResults.Outside)]
    [InlineData(105, 10, 20, null, GeoResults.Inside)] // the tolerance widens the boundary
    [InlineData(400, 10, 20, null, GeoResults.Outside)]
    [InlineData(50, 60, 0, 50, GeoResults.AccuracyInsufficient)] // reported accuracy above the policy's threshold
    [InlineData(400, 60, 0, 50, GeoResults.AccuracyInsufficient)]
    [InlineData(50, 0, 0, null, GeoResults.Inside)]
    [InlineData(100, 0, 0, null, GeoResults.Inside)] // on the circle with perfect accuracy
    public void BR_ATT_A_accuracy_rule_table_for_a_circle(int metres, int accuracy, int tolerance, int? threshold, string expected)
    {
        var fence = GeoShape.Circle(Karachi, 100m);
        var position = North(Karachi, metres);
        var judged = GeoRules.Judge(fence, position, accuracy, tolerance, threshold);
        Assert.Equal(expected, judged.Result);
        Assert.InRange(judged.CentreDistanceM, metres - 0.2m, metres + 0.2m); // six decimal places hold the position to about 0.11 m
        Assert.Equal(judged.CentreDistanceM - 100m, judged.BoundaryDistanceM, 1);
    }

    [Fact]
    public void FR_HRM_ATT_36_a_position_400_metres_away_is_outside_with_its_distance()
    {
        var judged = GeoRules.Judge(GeoShape.Circle(Karachi, 100m), North(Karachi, 400), 15m, 0m, 50m);
        Assert.Equal(GeoResults.Outside, judged.Result);
        Assert.InRange(judged.CentreDistanceM, 399.8m, 400.2m);
        Assert.InRange(judged.BoundaryDistanceM, 299.8m, 300.2m);
    }

    [Fact]
    public void BR_ATT_A_negative_accuracy_or_tolerance_is_a_programming_error()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => GeoRules.Judge(GeoShape.Circle(Karachi, 100m), Karachi, -1m, 0m, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => GeoRules.Judge(GeoShape.Circle(Karachi, 100m), Karachi, 1m, -1m, null));
    }

    // ------------------------------------------------------------------ polygons

    /// <summary>An L-shaped (concave) factory yard about 200 m by 200 m with the north-east quarter cut out.</summary>
    private static GeoShape LShape() => GeoShape.Polygon([
        P("24.860000", "67.000000"), P("24.860000", "67.002000"), P("24.861000", "67.002000"),
        P("24.861000", "67.001000"), P("24.862000", "67.001000"), P("24.862000", "67.000000")]);

    [Fact]
    public void FR_HRM_ATT_25_a_concave_polygon_is_valid_and_its_notch_is_outside()
    {
        var yard = LShape();
        Assert.Empty(GeoRules.Validate(yard, NoLimits));
        Assert.Equal(GeoResults.Inside, GeoRules.Judge(yard, P("24.860500", "67.000500"), 5m, 0m, null).Result); // in the corner of the L
        Assert.Equal(GeoResults.Inside, GeoRules.Judge(yard, P("24.861500", "67.000500"), 5m, 0m, null).Result); // up the long arm
        Assert.Equal(GeoResults.Inside, GeoRules.Judge(yard, P("24.860500", "67.001500"), 5m, 0m, null).Result); // along the short arm
        var notch = GeoRules.Judge(yard, P("24.861500", "67.001500"), 5m, 0m, null); // the cut-out quarter
        Assert.Equal(GeoResults.Outside, notch.Result);
        Assert.True(notch.BoundaryDistanceM > 40m);
        Assert.Equal(GeoResults.Outside, GeoRules.Judge(yard, P("24.870000", "67.000500"), 5m, 0m, null).Result);
    }

    [Fact]
    public void FR_HRM_ATT_25_a_polygon_inside_distance_is_negative_and_near_the_edge_accuracy_decides()
    {
        var square = GeoShape.Polygon([P("24.860000", "67.000000"), P("24.860000", "67.001000"), P("24.861000", "67.001000"), P("24.861000", "67.000000")]);
        var centre = GeoRules.Judge(square, P("24.860500", "67.000500"), 5m, 0m, null);
        Assert.Equal(GeoResults.Inside, centre.Result);
        Assert.True(centre.BoundaryDistanceM < -40m);
        // About 2 m inside the southern edge with 10 m accuracy: it could be either side.
        Assert.Equal(GeoResults.AccuracyInsufficient, GeoRules.Judge(square, P("24.860018", "67.000500"), 10m, 0m, null).Result);
    }

    [Fact]
    public void FR_HRM_ATT_32_a_repeated_closing_vertex_is_accepted()
    {
        var closed = GeoShape.Polygon([P("24.86", "67.00"), P("24.86", "67.01"), P("24.87", "67.01"), P("24.86", "67.00")]);
        Assert.Empty(GeoRules.Validate(closed, NoLimits));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(201)]
    public void FR_HRM_ATT_32_a_polygon_has_3_to_200_vertices(int count)
    {
        var ring = Enumerable.Range(0, count).Select(i =>
        {
            var angle = 2 * Math.PI * i / count;
            return new GeoPoint(Math.Round(24.86m + (decimal)(0.005 * Math.Sin(angle)), 6), Math.Round(67.00m + (decimal)(0.005 * Math.Cos(angle)), 6));
        }).ToList();
        Assert.Contains(GeoRules.Validate(GeoShape.Polygon(ring), NoLimits), p => p.Key == GeoRules.VertexCount);
    }

    [Fact]
    public void FR_HRM_ATT_32_two_hundred_vertices_are_accepted()
    {
        var ring = Enumerable.Range(0, 200).Select(i =>
        {
            var angle = 2 * Math.PI * i / 200;
            return new GeoPoint(Math.Round(24.86m + (decimal)(0.005 * Math.Sin(angle)), 6), Math.Round(67.00m + (decimal)(0.005 * Math.Cos(angle)), 6));
        }).ToList();
        Assert.Empty(GeoRules.Validate(GeoShape.Polygon(ring), NoLimits));
    }

    [Fact]
    public void FR_HRM_ATT_32_a_self_intersecting_polygon_is_refused()
    {
        var bowTie = GeoShape.Polygon([P("24.860", "67.000"), P("24.861", "67.001"), P("24.860", "67.001"), P("24.861", "67.000")]);
        Assert.Contains(GeoRules.Validate(bowTie, NoLimits), p => p.Key == GeoRules.SelfIntersecting);
    }

    [Fact]
    public void FR_HRM_ATT_32_a_polygon_that_touches_itself_or_folds_back_is_refused()
    {
        // A vertex lying on a non-neighbouring edge.
        var touching = GeoShape.Polygon([P("24.860", "67.000"), P("24.860", "67.002"), P("24.861", "67.001"), P("24.860", "67.001"), P("24.8605", "67.0005")]);
        Assert.Contains(GeoRules.Validate(touching, NoLimits), p => p.Key == GeoRules.SelfIntersecting);
        // A spike: an edge running back along its neighbour.
        var spike = GeoShape.Polygon([P("24.860", "67.000"), P("24.860", "67.002"), P("24.860", "67.001"), P("24.861", "67.001")]);
        Assert.Contains(GeoRules.Validate(spike, NoLimits), p => p.Key is GeoRules.SelfIntersecting or GeoRules.NoArea);
    }

    [Fact]
    public void FR_HRM_ATT_32_repeated_vertices_and_flat_polygons_are_refused()
    {
        Assert.Contains(GeoRules.Validate(GeoShape.Polygon([P("24.86", "67.00"), P("24.86", "67.00"), P("24.87", "67.01"), P("24.86", "67.01")]), NoLimits), p => p.Key == GeoRules.RepeatedVertex);
        Assert.Contains(GeoRules.Validate(GeoShape.Polygon([P("24.86", "67.00"), P("24.87", "67.00"), P("24.88", "67.00")]), NoLimits), p => p.Key is GeoRules.NoArea or GeoRules.SelfIntersecting); // a flat ring folds back on itself
    }

    [Fact]
    public void FR_KRN_GEO_01_a_polygon_with_holes_is_refused()
    {
        const string withHole = """
            {"type":"Polygon","coordinates":[
              [[67.00,24.86],[67.02,24.86],[67.02,24.88],[67.00,24.88],[67.00,24.86]],
              [[67.005,24.865],[67.010,24.865],[67.010,24.870],[67.005,24.865]]]}
            """;
        var read = GeoRules.ReadGeoJson(withHole, 100_000, 10, NoLimits);
        Assert.Empty(read.Shapes);
        Assert.Equal(GeoRules.HolesNotSupported, Assert.Single(read.Problems).Key);
    }

    // ------------------------------------------------------------------ ranges, poles, date line, radius

    [Theory]
    [InlineData("91", "67")]
    [InlineData("-90.000001", "67")]
    [InlineData("24", "180.5")]
    [InlineData("24", "-181")]
    public void FR_HRM_ATT_32_coordinates_outside_their_ranges_are_refused(string lat, string lon)
    {
        Assert.Contains(GeoRules.Validate(GeoShape.Circle(P(lat, lon), 100m), NoLimits), p => p.Key == GeoRules.CoordinateRange && p.Path == "center");
    }

    [Theory]
    [InlineData("90", "0")]
    [InlineData("-89.5", "10")]
    [InlineData("85.000001", "10")]
    public void FR_KRN_GEO_01_the_poles_are_refused(string lat, string lon)
    {
        Assert.Contains(GeoRules.Validate(GeoShape.Circle(P(lat, lon), 100m), NoLimits), p => p.Key == GeoRules.NearPole);
        Assert.Contains(GeoRules.Validate(GeoShape.Polygon([P(lat, lon), P("84", lon), P("84", "11")]), NoLimits), p => p.Key == GeoRules.NearPole);
    }

    [Fact]
    public void FR_KRN_GEO_01_a_circle_that_reaches_past_85_degrees_is_refused()
    {
        Assert.Empty(GeoRules.Validate(GeoShape.Circle(P("84.99", "10"), 100m), NoLimits));
        Assert.Contains(GeoRules.Validate(GeoShape.Circle(P("84.999", "10"), 500m), NoLimits), p => p.Key == GeoRules.NearPole);
    }

    [Fact]
    public void FR_KRN_GEO_01_the_date_line_is_refused()
    {
        var across = GeoShape.Polygon([P("-17.0", "179.99"), P("-17.0", "-179.99"), P("-17.01", "-179.99"), P("-17.01", "179.99")]);
        Assert.Contains(GeoRules.Validate(across, NoLimits), p => p.Key == GeoRules.CrossesDateLine);
        Assert.Contains(GeoRules.Validate(GeoShape.Circle(P("-17.0", "179.9999"), 100m), NoLimits), p => p.Key == GeoRules.CrossesDateLine);
        Assert.Empty(GeoRules.Validate(GeoShape.Circle(P("-17.0", "179.99"), 100m), NoLimits));
    }

    [Theory]
    [InlineData("0", GeoRules.RadiusPositive)]
    [InlineData("-5", GeoRules.RadiusPositive)]
    [InlineData("49.99", GeoRules.RadiusBelowMinimum)]
    [InlineData("500.01", GeoRules.RadiusAboveMaximum)]
    [InlineData("100000.01", GeoRules.TooLarge)]
    public void FR_HRM_ATT_26_the_radius_keeps_the_customers_limits(string radius, string key)
    {
        var limits = new GeoLimits(50m, key == GeoRules.TooLarge ? null : 500m);
        Assert.Contains(GeoRules.Validate(GeoShape.Circle(Karachi, decimal.Parse(radius, CultureInfo.InvariantCulture)), limits), p => p.Key == key && p.Path == "radiusM");
    }

    [Theory]
    [InlineData("50")]
    [InlineData("500")]
    public void FR_HRM_ATT_26_a_radius_on_a_limit_is_accepted(string radius)
    {
        Assert.Empty(GeoRules.Validate(GeoShape.Circle(Karachi, decimal.Parse(radius, CultureInfo.InvariantCulture)), new GeoLimits(50m, 500m)));
    }

    [Fact]
    public void FR_KRN_GEO_01_a_shape_must_be_one_kind_or_the_other()
    {
        Assert.Contains(GeoRules.Validate(new GeoShape("square", Karachi, 10m, []), NoLimits), p => p.Key == GeoRules.KindKey);
        Assert.Contains(GeoRules.Validate(new GeoShape(GeoShapeKinds.Circle, Karachi, null, []), NoLimits), p => p.Key == GeoRules.RadiusRequired);
        Assert.Contains(GeoRules.Validate(new GeoShape(GeoShapeKinds.Circle, Karachi, 10m, [Karachi]), NoLimits), p => p.Key == GeoRules.ShapeKey);
        Assert.Contains(GeoRules.Validate(new GeoShape(GeoShapeKinds.Polygon, Karachi, null, LShape().Vertices), NoLimits), p => p.Key == GeoRules.ShapeKey);
    }

    [Fact]
    public void FR_KRN_GEO_01_a_polygon_wider_than_the_method_limit_is_refused()
    {
        var huge = GeoShape.Polygon([P("24", "66"), P("24", "68"), P("26", "68"), P("26", "66")]);
        Assert.Contains(GeoRules.Validate(huge, NoLimits), p => p.Key == GeoRules.TooLarge);
    }

    // ------------------------------------------------------------------ overlap

    [Fact]
    public void FR_HRM_ATT_32_overlap_of_circles()
    {
        var a = GeoShape.Circle(Karachi, 100m);
        Assert.True(GeoRules.Overlaps(a, GeoShape.Circle(North(Karachi, 150), 100m)));
        Assert.False(GeoRules.Overlaps(a, GeoShape.Circle(North(Karachi, 250), 100m)));
    }

    [Fact]
    public void FR_HRM_ATT_32_overlap_of_circles_and_polygons()
    {
        var yard = LShape();
        Assert.True(GeoRules.Overlaps(yard, GeoShape.Circle(P("24.861500", "67.000500"), 10m))); // centre inside the arm
        Assert.True(GeoRules.Overlaps(GeoShape.Circle(P("24.861500", "67.001500"), 60m), yard)); // in the notch but reaching the edges
        Assert.False(GeoRules.Overlaps(GeoShape.Circle(P("24.861500", "67.001500"), 10m), yard)); // in the notch, clear of the edges
    }

    [Fact]
    public void FR_HRM_ATT_32_overlap_of_polygons_crossing_contained_and_apart()
    {
        var big = GeoShape.Polygon([P("24.860", "67.000"), P("24.860", "67.004"), P("24.864", "67.004"), P("24.864", "67.000")]);
        var inner = GeoShape.Polygon([P("24.861", "67.001"), P("24.861", "67.002"), P("24.862", "67.002"), P("24.862", "67.001")]);
        var crossing = GeoShape.Polygon([P("24.863", "67.003"), P("24.863", "67.006"), P("24.866", "67.006"), P("24.866", "67.003")]);
        var apart = GeoShape.Polygon([P("24.870", "67.010"), P("24.870", "67.011"), P("24.871", "67.011"), P("24.871", "67.010")]);
        Assert.True(GeoRules.Overlaps(big, inner));
        Assert.True(GeoRules.Overlaps(inner, big));
        Assert.True(GeoRules.Overlaps(big, crossing));
        Assert.False(GeoRules.Overlaps(big, apart));
    }

    // ------------------------------------------------------------------ GeoJSON

    [Fact]
    public void FR_HRM_ATT_31_a_geojson_file_is_read_and_written_back_the_same()
    {
        var yard = LShape();
        var circle = GeoShape.Circle(Karachi, 120.5m);
        var file = "{\"type\":\"FeatureCollection\",\"features\":[" + GeoRules.ToGeoJson(yard, "Yard") + "," + GeoRules.ToGeoJson(circle, "Gate") + "]}";
        var read = GeoRules.ReadGeoJson(file, 100_000, 10, NoLimits);
        Assert.Empty(read.Problems);
        Assert.Equal(2, read.Shapes.Count);
        Assert.Equal("Yard", read.Shapes[0].Name);
        Assert.Equal(yard.Vertices, read.Shapes[0].Shape.Vertices);
        Assert.Equal("Gate", read.Shapes[1].Name);
        Assert.Equal(circle with { Vertices = read.Shapes[1].Shape.Vertices }, read.Shapes[1].Shape);
    }

    [Fact]
    public void FR_HRM_ATT_31_a_file_over_its_size_or_count_or_of_another_geometry_is_refused()
    {
        var one = GeoRules.ToGeoJson(GeoShape.Circle(Karachi, 50m), null);
        Assert.Equal(GeoRules.FileTooLarge, Assert.Single(GeoRules.ReadGeoJson(one, 10, 10, NoLimits).Problems).Key);
        var three = "{\"type\":\"FeatureCollection\",\"features\":[" + one + "," + one + "," + one + "]}";
        Assert.Equal(GeoRules.TooManyShapes, Assert.Single(GeoRules.ReadGeoJson(three, 100_000, 2, NoLimits).Problems).Key);
        Assert.Equal(GeoRules.UnsupportedGeometry, Assert.Single(GeoRules.ReadGeoJson("{\"type\":\"MultiPolygon\",\"coordinates\":[]}", 1000, 2, NoLimits).Problems).Key);
        Assert.Equal(GeoRules.FileInvalid, Assert.Single(GeoRules.ReadGeoJson("{not json", 1000, 2, NoLimits).Problems).Key);
        Assert.Equal(GeoRules.RadiusRequired, Assert.Single(GeoRules.ReadGeoJson("{\"type\":\"Point\",\"coordinates\":[67.0,24.86]}", 1000, 2, NoLimits).Problems).Key);
        Assert.Equal(GeoRules.NoShapes, Assert.Single(GeoRules.ReadGeoJson("{\"type\":\"FeatureCollection\",\"features\":[]}", 1000, 2, NoLimits).Problems).Key);
    }

    [Fact]
    public void FR_HRM_ATT_32_an_invalid_shape_in_a_file_refuses_the_whole_file_with_its_place()
    {
        var bowTie = "{\"type\":\"Feature\",\"properties\":{},\"geometry\":{\"type\":\"Polygon\",\"coordinates\":[[[67.000,24.860],[67.001,24.861],[67.001,24.860],[67.000,24.861],[67.000,24.860]]]}}";
        var file = "{\"type\":\"FeatureCollection\",\"features\":[" + GeoRules.ToGeoJson(LShape(), "ok") + "," + bowTie + "]}";
        var read = GeoRules.ReadGeoJson(file, 100_000, 10, NoLimits);
        Assert.Empty(read.Shapes);
        var problem = Assert.Single(read.Problems);
        Assert.Equal(GeoRules.SelfIntersecting, problem.Key);
        Assert.StartsWith("features[1].vertices[", problem.Path, StringComparison.Ordinal);
    }

    [Fact]
    public void FR_KRN_GEO_01_geojson_coordinates_are_longitude_first_and_kept_to_six_places()
    {
        var read = GeoRules.ReadGeoJson("{\"type\":\"Point\",\"coordinates\":[67.00110049,24.8607],\"radius\":80.004}", 1000, 1, NoLimits);
        var shape = Assert.Single(read.Shapes).Shape;
        Assert.Equal(new GeoPoint(24.860700m, 67.001100m), shape.Center);
        Assert.Equal(80.00m, shape.RadiusM);
    }

    [Fact]
    public void FR_KRN_GEO_01_the_service_answers_as_the_rules()
    {
        var service = new GeoService();
        Assert.IsAssignableFrom<IGeoService>(service);
        Assert.Equal(GeoRules.Distance(Karachi, North(Karachi, 10)), service.Distance(Karachi, North(Karachi, 10)));
        Assert.Equal(GeoResults.Inside, service.Judge(GeoShape.Circle(Karachi, 50m), Karachi, 5m, 0m, null).Result);
        Assert.Empty(service.Validate(LShape(), NoLimits));
        Assert.True(service.Overlaps(LShape(), LShape()));
        Assert.Single(service.ReadGeoJson(service.ToGeoJson(LShape(), "x"), 10_000, 1, NoLimits).Shapes);
    }

    [Fact]
    public void FR_KRN_GEO_01_review_M1_a_position_at_the_opposite_meridian_or_far_away_is_outside_a_polygon()
    {
        var square = GeoShape.Polygon([P("28.35", "70.2"), P("28.35", "70.4"), P("28.45", "70.4"), P("28.45", "70.2")]);
        Assert.Empty(GeoRules.Validate(square, NoLimits));
        var antipodal = GeoRules.Judge(square, P("28.4", "-109.7"), 10m, 0m, null);
        Assert.Equal(GeoResults.Outside, antipodal.Result);
        Assert.True(antipodal.BoundaryDistanceM > 10_000_000m, antipodal.BoundaryDistanceM.ToString(CultureInfo.InvariantCulture));
        var thousandKm = GeoRules.Judge(square, North(P("28.4", "70.3"), 1_000_000), 10m, 0m, null);
        Assert.Equal(GeoResults.Outside, thousandKm.Result);
        Assert.InRange(thousandKm.BoundaryDistanceM, 980_000m, 1_000_000m);
        Assert.Equal(GeoResults.Inside, GeoRules.Judge(square, P("28.4", "70.3"), 10m, 0m, null).Result);
    }

    [Fact]
    public void FR_KRN_GEO_01_review_L1_a_feature_whose_type_is_not_text_is_an_invalid_file()
    {
        var read = GeoRules.ReadGeoJson("{\"type\":\"FeatureCollection\",\"features\":[{\"type\":1}]}", 1000, 2, NoLimits);
        Assert.Equal(GeoRules.FileInvalid, Assert.Single(read.Problems).Key);
    }
}
