# Polygon area

`ST_Area` accepts POLYGON and MULTIPOLYGON, including MySQL binary
geometry values. It returns DOUBLE and preserves NULL. Other valid
geometry types, including empty collections, return 3516. Malformed
input returns 3037, an unknown SRID returns 3548, and a nonfinite area
returns 1690. A prepared call advertises a GEOMETRY argument and a
nullable DOUBLE result.

Cartesian and projected polygons use their coordinate units squared.
Geographic polygons return square meters using the SRS ellipsoid.
The calculation walks the exterior and holes in the directions used
by MySQL's area strategy. In geographic area, reversing the walk can
change the result because the first-order edge approximation depends
on direction. Polar rings use the pole-crossing adjustment.
[MySQL 8.4 area contract](https://dev.mysql.com/doc/refman/8.4/en/gis-polygon-property-functions.html#function_st-area)
[MySQL 8.4.11 area implementation](https://github.com/mysql/mysql-server/blob/mysql-8.4.11/sql/gis/area.cc)
[Boost 1.84 geographic strategy](https://github.com/boostorg/geometry/blob/boost-1.84.0/include/boost/geometry/strategy/geographic/area.hpp)

```sql
SELECT ST_Area(ST_GeomFromText(
  'POLYGON((0 0,10 0,10 20,0 20,0 0),(1 1,3 1,3 3,1 3,1 1))'));
SELECT ST_Area(ST_GeomFromText(
  'POLYGON((179 0,-179 0,-179 1,179 1,179 0))',4326,'axis-order=long-lat'));
```

Pinned MySQL 8.4.11 returned 196 and approximately 24,619,443,710.34 for
these two queries. The differential run covered 414 results, including
392 geographic probes across EPSG 4326, 4258, 4267, and 4030. Fsdb's
memory and WAL modes agreed throughout. Cartesian values, diagnostics,
and prepared metadata matched MySQL. The largest geographic difference
was about 0.713 square meters on a 475-square-meter Clarke 1866 polygon.

A stored generated column using `ST_Area(shape)` matched the MySQL
indexed range result and NULL handling for WGS 84 parcels. The same
query matched after terminating and reopening the WAL-backed server.

## Area of geographic overlay results

In a 36-pair WGS 84 quadrilateral sample, 15 symmetric differences
returned a different geometry type. In one equatorial pair, both
engines measured the directed differences at about 64.59 and 22.51
billion square meters. MySQL's forward symmetric difference returned
only the latter polygon. Reversing the operands returned both polygons
on MySQL, as both orders did on Fsdb. The existing geographic overlay
gap therefore affects area as well as the reported geometry type.

```sql
SET @a = ST_GeomFromText('POLYGON((
  1.232678937691 -0.499506348621, 4.232678937691 -0.399506348621,
  3.632678937691 2.500493651379, 0.732678937691 1.200493651379,
  1.232678937691 -0.499506348621))',4326,'axis-order=long-lat');
SET @b = ST_GeomFromText('POLYGON((
  2.632678937691 0.800493651379, 5.232678937691 -0.649506348621,
  4.332678937691 2.100493651379, 2.532678937691 1.700493651379,
  2.632678937691 0.800493651379))',4326,'axis-order=long-lat');
SELECT ROUND(ST_Area(ST_SymDifference(@a,@b))),
       ROUND(ST_Area(ST_SymDifference(@b,@a)));
```

### Where symmetric difference diverges

For the same inputs, compare the internal union of the directed differences
with an explicit SQL union. The latter first serializes each intermediate
geometry, which can change the coordinates used by the union.

```sql
SET @ab = ST_Difference(@a,@b);
SET @ba = ST_Difference(@b,@a);
WITH results AS (
  SELECT 1 AS n, 'A minus B' AS operation, @ab AS g
  UNION ALL SELECT 2, 'B minus A', @ba
  UNION ALL SELECT 3, 'XOR A, B', ST_SymDifference(@a,@b)
  UNION ALL SELECT 4, 'XOR B, A', ST_SymDifference(@b,@a)
)
SELECT operation, ST_GeometryType(g), ROUND(ST_Area(g)) FROM results ORDER BY n;

SELECT ST_GeometryType(g), ROUND(ST_Area(g)) FROM (SELECT ST_Union(@ab,@ba) AS g) AS u;
SELECT ST_GeometryType(g), ROUND(ST_Area(g)) FROM (SELECT ST_Union(@ba,@ab) AS g) AS u;
```

| Operation | MySQL type and rounded area (m²) | Fsdb type and rounded area (m²) |
| --- | --- | --- |
| A minus B | POLYGON, 64,588,256,568 | POLYGON, 64,588,256,568 |
| B minus A | POLYGON, 22,506,879,148 | POLYGON, 22,506,879,148 |
| XOR A, B | POLYGON, 22,506,879,148 | MULTIPOLYGON, 87,095,135,715 |
| XOR B, A | MULTIPOLYGON, 87,095,135,715 | MULTIPOLYGON, 87,095,135,715 |
| Union AB, BA | POLYGON, 110,776,053,411 | MULTIPOLYGON, 87,095,135,715 |
| Union BA, AB | POLYGON, 110,776,053,411 | MULTIPOLYGON, 87,095,135,715 |

Across the 36 pairs, Fsdb matched MySQL on type and rounded area within
1 m² for all 72 directed differences and 44 of 72 symmetric differences.
The pinned Linux MySQL explicit unions matched the corresponding symmetric
differences in 63 of 72 cases. Native macOS MySQL 8.4.11 and the pinned Linux
build agreed in both operand orders for the four pairs where swapping
operands changed the result. Their symmetric differences differed in both
directions for 11 other pairs.

On macOS, Fsdb initially returned error 1235 for ten explicit unions. In
the fixture above, two endpoints from opposite subtractions were equal within Boost's
radian tolerance, and the geodesic solver introduced a false interior
crossing. The union now recognizes rounded endpoint contacts before solving
for a crossing and gives both output rings the same coordinate at the
contact. All ten previously rejected outputs now pass `ST_IsValid` in both
engines, including a round trip through MySQL. Three of the ten also match
MySQL on type and area, raising the explicit union total from 43 to 46 of
72. The other seven still differ in type or area. For one of the recovered
orders, MySQL's own union output fails its validity check.
[Boost geographic endpoint handling](https://github.com/boostorg/geometry/blob/boost-1.84.0/include/boost/geometry/strategies/geographic/intersection.hpp)

An ARM64 Linux Fsdb replay reduced explicit union errors from 14 to two.
All 12 recovered results passed Fsdb's validity check. Type and area
matches against pinned MySQL rose from 45 to 46 of 72.

A separate run varied offsets around geographic rectangle contacts at four
latitudes and checked both operand orders. Of 160 explicit unions, matches
on type, rounded area, and validity rose from 92 to 98. In the six changed
cases, the type and area stayed the same and the result became valid,
matching MySQL. The 82 direct union controls retained their type and area.

Feeding both engines the same intermediate WKT still reproduces the
explicit union mismatch in the equatorial fixture above, even when MySQL
generated the directed differences. For the polar fixture
`-72/-175/2`, MySQL produces two lobes from its own serialized differences
and one lobe from Fsdb's, while Fsdb produces two lobes from either. The
directed differences can agree on type and area while their vertex
coordinates still affect a later union.

MySQL delegates polygon symmetric difference to Boost Geometry, which
unions the two intermediate multipolygons with their solver coordinates.
A standalone ARM64 Linux replay using Boost Geometry 1.84 and GCC
`-ffp-contract=off` matched the pinned MySQL build on all 72 symmetric
differences. The same replay with `-ffp-contract=fast` matched 54 of 72.
An Apple Clang build matched the native MySQL build on all 72.
[MySQL polygon dispatch](https://github.com/mysql/mysql-server/blob/mysql-8.4.11/sql/gis/symdifference_functor.cc#L683-L690)
[Boost's directed differences and final union](https://github.com/boostorg/geometry/blob/boost-1.84.0/include/boost/geometry/algorithms/sym_difference.hpp#L105-L147)

The Boost traversal trace for the SQL fixture produces one new ring in
both operand orders. In the forward order, finalized turns mark both input
rings as traversed, so only the new ring survives. In reverse, the larger
input ring is eligible for selection because its turns remain unfinalized,
and Boost returns it alongside the new ring. A parity implementation
needs to keep the intermediate coordinates and follow the union's turn
traversal and ring selection. The four raw equatorial cuts from Fsdb on
macOS matched the pinned Linux Boost replay bit for bit. Two change when
converted to degrees and back, as do 29 of the 144 cuts across the sample.
Raw Fsdb cuts matched 141 of 144 native macOS Boost cuts on macOS. On
ARM64 Linux, they matched 138 of 144 with GCC contraction enabled and 88
of 144 with it disabled. The pinned MySQL behavior follows the replay
with contraction disabled. A scratch build using separate multiplication
and addition in the crossing solver and its azimuth calculation matched
all 144 uncontracted Linux cuts. That comparison covered the raw solver
output. Full SQL overlay parity also requires the union traversal.
[Boost overlay traversal and ring selection](https://github.com/boostorg/geometry/blob/boost-1.84.0/include/boost/geometry/algorithms/detail/overlay/overlay.hpp)

Carrying raw cut coordinates into Fsdb's final union produced identical
SQL output with and without the intermediate degree conversion, for
both fused and unfused crossing calculations. The instrumented Linux
Boost replay matched MySQL on all 72 symmetric-difference types and
areas. In each of the 28 cases that Fsdb missed, Boost emitted one ring
from traversal and kept neither input ring. In 18 of those 28 cases the
returned type and rounded area matched one of the directed differences.
The other ten require reconstructing the traversed boundary.

### Triangle reproduction and blocked rings

The [triangle fixture](2026-11-28-geographic-symmetric-difference.sql)
reproduces the discrepancy in both operand orders using three vertices per
input and one decimal place. Both engines return valid polygons from each
directed subtraction, with rounded areas of 33,327,316,996 and 31,109,677,775
m². For symmetric difference and the explicit union of the subtractions,
MySQL returns one valid polygon of 33,327,316,996 m². Fsdb returns a valid
multipolygon of 64,436,994,771 m². The explicit union still diverges when
both engines import either pair of intermediate WKB polygons, using SRID
4326 and longitude-latitude axis order.

In an ARM64 Linux Boost 1.84 trace with floating-point contraction disabled,
the union walk follows the A-minus-B boundary in both operand orders.
The ring from B minus A is untraversed. Its turns are
classified as intersection operations, which make it ineligible for union
ring selection in this case. The equatorial quadrilaterals above also
exercise the separate case where both input rings were traversed.
[Boost ring eligibility](https://github.com/boostorg/geometry/blob/boost-1.84.0/include/boost/geometry/algorithms/detail/overlay/overlay.hpp)

The reduction replay combined the original quadrilaterals and their
single-vertex deletions at 12, 8, 6, 4, 3, 2, 1, and 0 decimal places,
yielding 200 pairs.
Fsdb matched the pinned MySQL image on type, rounded area, and validity
for all 400 directed subtractions and 189 of 400 symmetric differences.
Using the direct symmetric-difference boundary matched 128. Keeping the
subtract-then-union path but disabling rounded endpoint contacts matched
151. Routing the final union through the general boundary overlay matched
159, with two gains and 32 losses.

The instrumented Boost replay agreed with MySQL's type and area within
1 m² in 362 of the 400 symmetric differences. In the 154 of those cases
where Fsdb differed on type or area, Boost kept only rings produced by
traversal. It blocked at least one untraversed input ring in 56 of the 154.
These cases exercise both the boundary walk and the selection of input
rings that the walk leaves untraversed.

### Turn classification at rounded endpoints

The same geographic point can be an endpoint for coordinate output and
a crossing for traversal. In the triangle fixture, the upper contact is
at the latitude-ordered end of both arcs. The side tests still straddle
in both directions. Boost uses a source endpoint for the intersection
coordinate and gives the two arcs opposing union and intersection
operations. At the lower contact, one arc starts at the other arc's
interior according to the side tests. Its departure also produces
opposing operations. In both operand orders, the union operation at each
contact continues on the A-minus-B ring. Coordinate equality alone loses
this distinction.
[Geographic segment relations](https://github.com/boostorg/geometry/blob/boost-1.84.0/include/boost/geometry/strategies/geographic/intersection.hpp)
[Areal turn classification](https://github.com/boostorg/geometry/blob/boost-1.84.0/include/boost/geometry/algorithms/detail/overlay/get_turn_info.hpp)

An experimental boundary walk used these two kinds of turns on exterior
rings with distinct contact positions. It matched the triangle's type,
area, validity, and ordered vertices within `1e-8` degrees in both operand
orders. On the 400-case reduction sweep it improved symmetric-difference
matches from 189 to 191, with the existing matches preserved. The 40
translated symmetric differences and 440 directed differences were
unchanged. Touches and clustered turns still need classification and
traversal rules. Of the 154 type or area mismatches explained by the
Boost replay, 56 have only unclustered touch and start turns. Another
48 contain at least one cluster. A coincident turn cluster needs a
separate traversal decision from a single touch.

Pinned MySQL's explicit `ST_Union` of the serialized subtraction results
agreed with its `ST_SymDifference` on type, validity, and rounded area
within 1 m² in 342 of 400 observations. That count held for subtraction
output from either engine. Given the same serialized inputs, the
experimental walk improved Fsdb's matches against MySQL's explicit union
from 186 to 188 for each source. The two SQL forms exercise different
precision paths and need separate reference results.

### Touch turns and region switching

The [touch-turn fixture](2026-11-28-geographic-touch-turns.sql) includes
two triangles whose directed subtractions agree in both engines. At one
contact, a departure connects the two rings. At the other, a touch admits
both outgoing arcs. Boost switches rings at that touch because both rings
belong to the same overlay region. The walk produces one valid polygon
of 76,682,078,477 m². Fsdb's fragment union returns two lobes totaling
64,128,917,866 m². Both results are reproducible in either operand order.
[Boost traversal region selection](https://github.com/boostorg/geometry/blob/boost-1.84.0/include/boost/geometry/algorithms/detail/overlay/traversal_switch_detector.hpp)

An experimental walk tracks the incoming ring at the touch. A second
arc pair near that contact also appears to straddle, but its intersection
is outside the finite arcs. Rejecting that second turn recovers the
triangle result. Across 440 symmetric differences, the experiment gains
42 matches and loses eight against pinned MySQL on both ARM64 and x64
Linux. It leaves all 440 directed differences and 242 direct-union
controls unchanged. On the separate explicit-union replay it gains 44
matches and loses four for each source of serialized operands.

The fixture's rounded quadrilaterals expose one of those tradeoffs. In
MySQL, symmetric difference returns an invalid multipolygon of
87,095,141,737 m², while the explicit union returns a valid polygon of
110,776,063,837 m². Current Fsdb returns the multipolygon for both forms.
The experimental walk returns the polygon for both. A single traversal
result cannot satisfy both SQL contracts for these inputs.

Passing the subtraction solver's radians to the final turn classifier
preserves the distinction in that fixture. With the Linux crossing
calculation used for the two subtractions, the experiment gains 44
matches and loses four across the 440 symmetric differences. The four
remaining losses preserve the geometry type and rounded area while
reporting valid results where MySQL reports invalid ones. The walk still
represents near-endpoint positions as vertices. A turn fraction can place
a contact just before or after that vertex and change which source
coordinates the walk emits. Copying intermediate vertices by source arc
restored the rounded areas of four other multipolygons. Exchanging the
two engines' WKB for the remaining validity losses isolated a separate
`ST_IsValid` divergence. MySQL rejected the prototype's WKB in both
operand orders for both input pairs. In that experiment, Fsdb accepted
that same WKB. It also accepted MySQL's WKB in one order for each pair.
The near-tangent lobes in the SQL fixture reproduce one of these pairs.

The [rounded contact audit](2026-12-15-geographic-rounded-contacts.md)
replays identical MySQL WKB in both engines. For the near-tangent lobes,
Fsdb now matches MySQL's `0` in both operand orders on macOS ARM64,
Linux ARM64, and Linux x64. This check leaves the choice of rings in
`ST_SymDifference` to MySQL.

### Linux rounding in directed differences

Directed geographic polygon differences on ARM64 and x64 Linux now use
the uncontracted crossing calculation for their boundary cuts. On both
architectures, exact ordered WKT matches against pinned MySQL rose from
87 to 224 of 360 seeded small-polygon cases and from 11 to 56 of 120 cases
with 18–72 vertices. All cases still match within `1e-8` degrees at each
vertex, in order.

The reduced regression varies the latitude of one crossing in a triangle
by one representable step. MySQL 8.4 returns `1.6928406656768045` on both
Linux architectures. The previous Fsdb calculation returns
`1.6928406656768047`.

The intermediate subtractions in symmetric difference retain their
existing crossing calculation. Switching the entire path to uncontracted
cuts lost one match in the translated quadrilateral replay. Its final
union still needs turn classification and ring selection. The directed
change leaves all 440 symmetric-difference observations in the reduction
and translation replays unchanged on both Linux architectures.

### Ring starts in geographic differences

MySQL visits pairs of monotone source and clipping sections before it
visits the edges within them. The source is walked clockwise and the clip
in reverse. Ranking proper crossings by edge alone left 11 differences
in the seeded sample. When both operands have more than 16 sections,
MySQL starts visiting them through a spatial partition. Fsdb uses both
visitation orders to choose the first vertex of each clipped ring and to
order the clipped rings. Complete rings keep their source start and precede
clipped rings.
[Boost section pairs](https://github.com/boostorg/geometry/blob/boost-1.84.0/include/boost/geometry/algorithms/detail/overlay/get_turns.hpp)

The change made the ordered vertices agree with MySQL within
`1e-8` degrees in all 72 directed differences, up from zero. A separate
378-case replay varied ring starts, winding, holes, and positions from
70° south to 66° north. Matches rose from 126 to 318. In a seeded
360-case replay of three- to eight-vertex polygons, matches rose
from 58 to 360. A third replay used 120 cases with 18- to 72-vertex
zigzag rings. Matches rose from 17 to 120. All previous matches held in
the three replays. Symmetric-difference type and rounded area stayed the
same across the 360 seeded small-polygon cases.

### Exterior contacts in geographic differences

When the clip touches the outside of a retained source ring, MySQL
starts its clockwise walk at the first contact turn. The walk removes
collinear vertices when appending a turn and again at closure. Vertices
strictly inside a shared run are ordinary vertices during the walk.
This explains why a partial overlap can move the start to the next
corner and why an isolated corner contact can keep unrelated collinear
source vertices.

Fsdb now follows this walk on retained rings. All 60 adjacent cases
in the 378-case replay match, bringing that total from 318 to 378.
An additional 880-case replay varied whole and partial shared edges,
point contacts, ring starts, operand order, and latitude. Ordered
vertex matches rose from 248 to 800 without losing any previous match.
In a separate 192-case run with multiple contacts and existing holes,
matches rose from 84 to 108. The 24 gains came from clips touching
the unfilled side of an existing hole.
[Boost ring traversal and closing cleanup](https://github.com/boostorg/geometry/blob/boost-1.84.0/include/boost/geometry/algorithms/detail/overlay/traversal_ring_creator.hpp)

### Inward contacts in geographic differences

An inward point contact can leave a valid hole that touches another
ring at one vertex. Fsdb previously walked through both boundaries as
a single self-touching ring. It now separates a loop when its edges
match a complete reversed clipping ring at a known contact. The same
step can separate multiple holes and keep a notch on the remaining
boundary. All 40 previously invalid outputs in the 880-case replay
now pass `ST_IsValid` with the same rounded area.

When a clip shares an edge from the inside, the result may switch
between source and clipping edges or split into multiple polygons.
Fsdb ranks those switches by the incoming edges in the original rings,
using the same section order as for proper crossings. It removes
collinear vertices as the walk reaches each contact.

The 880-case replay now matches all ordered vertices within `1e-8`
degrees. The 192 compound cases also match, up from 108, including
two touching holes, two notches, opposite-edge cuts, and a notch
combined with a separate touching hole.
