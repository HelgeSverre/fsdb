# Geographic lines can be disjoint at zero distance

Use `ST_Intersects` to decide whether two lines meet. MySQL 8.4.11
can return zero metres for a shared endpoint, a point of contact
between nearly coincident lines, or two disjoint lines. EPSG 4326
takes latitude first.

```sql
SELECT ST_Intersects(a, b), ST_Disjoint(a, b), ST_Touches(a, b),
       ST_Overlaps(a, b), ST_Distance(a, b)
FROM (
  SELECT ST_GeomFromText('LINESTRING(0.5 0.500000000000001,2 0.500000000000001)', 4326) AS a,
         ST_GeomFromText('LINESTRING(0.5 0.5,3.5 0.5)', 4326) AS b
) AS shapes;
```

Change the longitude of **both** endpoints of `a` and leave `b` alone.
MySQL and fsdb give the following results on Linux and macOS ARM64.

| Longitude of a | Intersects | Disjoint | Touches | Overlaps | Metres |
|---|---:|---:|---:|---:|---:|
| 0.500000000000001 | 1 | 0 | 1 | 0 | 0 |
| 0.5000000001 | 0 | 1 | 0 | 0 | 0 |
| 0.5 | 1 | 0 | 0 | 0 | 0 |

Fsdb previously returned an overlap in the first row and an intersection
in the second. In the third row the shorter line lies entirely on the
longer one. Neither a touch nor a partial overlap describes containment.

## How fsdb decides contact

For a pair of two-vertex lines, fsdb checks the geographic bounds before
comparing the endpoint bearings. A segment that changes longitude must
enter the other segment's expanded bounds. Two meridians compare their
expanded bounds directly. The distance calculation can still round to
zero outside those bounds.

The side tests start at the southern endpoint of each arc. A candidate
contact must lie in the forward direction and within the arc's length.
For collinear arcs, measuring both endpoints along the shorter arc
distinguishes contact, overlap and containment. When lengths tie, the
first operand supplies the reference arc. `ST_Contains(a,b)` therefore
uses the same ordering as `ST_Within(b,a)`. A line made of one repeated
position can lie inside an arc. Two distinct positions whose separation
rounds to zero can only touch that arc.

For longer lines, a shared vertex can be interior to both paths. Fsdb
continues to check the complete paths for crossing and coverage. The
two-vertex results below do not establish parity for multipart paths.

## Point-to-line distance

The [earlier GRS 1980 example](2026-12-16-geographic-linux-distances.md#remaining-differences)
now returns zero on both ARM64 platforms. Fsdb previously returned
about 0.09535 metres on macOS. The estimate on the sphere, the initial
distance on the ellipsoid and the successive projections have different
rounding rules. In particular, a spherical segment with zero haversine
uses its first endpoint. The bearing calculation uses paired sine and
cosine values and shares the angular ratio between the two directions.

Some platform differences are observable in SQL. For the following
point just beyond a very short segment, MySQL and fsdb return about
0.21316 metres on Linux ARM64 and 0.23352 metres on macOS ARM64.

```sql
SELECT ST_Distance(
  ST_GeomFromText('POINT(80.000002 166)', 4326),
  ST_GeomFromText('LINESTRING(80 166,80.000001 166)', 4326)
);
```

## Comparison with MySQL 8.4.11

Each column counts rows with a difference before and after the change,
from `c2490167` to `ecef65f3`. Each Release build used the MySQL results
for its own platform. Linux used the [pinned image](../compose.yaml).
The samples deliberately stress nearly coincident endpoints and include
repeated controls, so the counts do not estimate failure rates in applications.

| Sample | Rows per platform | Linux ARM64 | macOS ARM64 |
|---|---:|---:|---:|
| Two-vertex lines, eight predicates | 62,684 | 29,657 → 0 | 29,461 → 0 |
| Same pairs, `ST_Distance(a,b)=0` | 62,684 | 1,991 → 0 | 2,043 → 0 |
| [Earlier line and polygon sample](2026-12-17-geographic-line-extensions.md), all columns | 68,656 | 66 → 0 | 66 → 0 |
| [Earlier distances](2026-12-16-geographic-linux-distances.md#comparison) | 13,784 | 0 → 0 | 1 → 0 |
| Additional point-to-line distances | 10,287 | 67 → 0 | 137 → 0 |

The first two rows overlap. Counting a pair once across all nine outputs
gives 30,298 differing pairs on Linux and 30,088 on macOS before the
changes. The predicates were intersects, disjoint, touches, crosses,
overlaps, within, contains and equals. The 62,684 cases included 60,497
distinct SQL statements. They included 12,000 global pairs and 16,000
random pairs generated with a second seed. The line predicate change
(`73aca5c6`) left 75 zero-distance
differences on each platform. The projection change (`5eb544b8`)
resolved those as well.

The last two rows count absolute differences of at least one centimetre.
The additional sample combined 287 cases reduced from line comparisons
with 10,000 seeded point-to-line cases. The largest remaining differences
were about 1.25 mm on Linux and 8.10 mm on macOS.
These samples cover SRIDs 4326, 4258 and 4267. This run did not repeat
the earlier x64 comparison.

## Regression checks

Run the focused tests from the repository root.

```sh
just test --filter-test-case "geographic line pairs"
just test --filter-test-case "geographic projections"
```

The first refactor (`d7839655`) preserved all nine outputs for the
original 30,348 pairs. The final refactor preserved the recorded values
for every sample in the table. The [edge checks](../scripts/geographic-edge-oracle.py)
covered 448 fixed and 5,000 seeded line/polygon pairs in each direction
and 7,168 overlay results per platform. The [endpoint probes](../probes/geographic-endpoints/README.md)
also checked 2,500 independent pairs per SRID, shared endpoints, ring
validity and polygons with holes against the Linux oracle.
