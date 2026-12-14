# Geospatial method note (BR-ATT-A, FR-KRN-GEO-01; slice S1.64a)

The kernel computes every distance and every boundary test in application code (`Erp.Kernel.Application/Geo/GeoRules.cs`, contract `IGeoService` in
`Erp.Kernel.Contracts/Geo`). No database geospatial extension is used (D-36; architecture test `NoGeospatialExtensionTests`). A business module never
computes a distance itself: it asks `IGeoService`.

## Coordinates
- Decimal degrees on WGS 84, latitude first in the API (`{latitude, longitude}`), longitude first in GeoJSON files (RFC 7946).
- Six decimal places are kept (about 0.11 m); more are rounded half away from zero when a value is read.
- Latitude −90 to 90 and longitude −180 to 180, else `errors.geo.coordinate_range`.

## Distance
Great-circle distance on a sphere of radius 6,371,008.8 m (the IUGG mean radius) by the haversine formula. The ellipsoid differs by at most about 0.5 %,
far less than a phone's reported accuracy at the distances attendance cares about. Reference values (unit test `FR_KRN_GEO_01_haversine_reference_values`):
one degree of latitude 111,195.08 m; half the equator 20,015,114.44 m; London to New York 5,574,848.16 m; Karachi to Lahore 1,033,000.26 m.

## Boundaries
- **Circle:** centre and radius in metres (two decimal places). Signed distance = distance from the centre − radius.
- **Polygon:** one outer ring of 3 to 200 vertices in order; a repeated closing vertex is dropped; no holes (a GeoJSON polygon with an inner ring is refused,
  `errors.geo.holes_not_supported`); concave shapes are allowed. The vertices are projected onto a flat plane around the tested point
  (equirectangular: east = R·Δλ·cos φ₀, north = R·Δφ). Containment is ray casting; the boundary distance is the distance to the nearest edge, negative inside.
  Over the largest boundary the service accepts (100 km from its centre to any edge) the projection's error is well under 1 %, and far smaller for site-sized fences.
- **Refused:** a boundary reaching beyond ±85° latitude (`errors.geo.near_pole`) or crossing the 180° meridian (`errors.geo.crosses_date_line`), where the flat
  projection breaks down; a radius or polygon extent above 100 km (`errors.geo.too_large`); a polygon that crosses or touches itself or folds back along an edge
  (`errors.geo.self_intersecting`); repeated consecutive vertices (`errors.geo.repeated_vertex`); a ring with no area (`errors.geo.no_area`).
- **Customer limits (FR-HRM-ATT-26):** the least and greatest radius are the settings `hrm.att.fence_min_radius_m` and `hrm.att.fence_max_radius_m`
  (no default: unset means only the method limits above apply; R-795).

## Accuracy-aware test (BR-ATT-A)
With `s` the signed distance (negative inside), `a` the reported accuracy, `t` the policy's boundary tolerance and `T` the policy's accuracy threshold, all
rounded to the centimetre before they are compared:

| Condition | Result |
| --- | --- |
| `a > T` (when the policy sets `T`) | `accuracy_insufficient` |
| `s + a ≤ t` | `inside`: inside even if the position is off by its whole accuracy |
| `s − a > t` | `outside`: outside even then |
| otherwise | `accuracy_insufficient` |

The answer also gives the distance from the boundary's centre (a circle's centre, a polygon's vertex average), the figure an employee is shown
("400 m from the site", FR-HRM-ATT-36). The rule table is unit test `BR_ATT_A_accuracy_rule_table_for_a_circle`.

## Overlap warning (FR-HRM-ATT-32)
Two boundaries overlap when they share any area or touch: two circles when the distance between centres is at most the sum of the radii; a circle and a polygon when
the circle's centre is inside the polygon or within its radius of an edge; two polygons when any edges cross or touch or one contains a vertex of the other. An
overlap between fences of different sites is a warning, never a refusal.

## Versions (FR-HRM-ATT-30)
A fence is never changed: a new boundary is a new version from a date no earlier than the company's today. The validator of part b reads the version in force on
the capture's local date, so a later change never alters a past result (property test `FR_HRM_ATT_30_a_later_version_never_changes_an_earlier_answer`).
