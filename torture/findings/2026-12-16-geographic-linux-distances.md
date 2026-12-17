# Geographic distances and hole boundaries on Linux and macOS

An exact point on a meridian could appear metres from the line. The first
query below used to return about 1.2453 metres. The second treated a
collapsed segment as a line and returned about 1.2201 metres. MySQL 8.4.11
and fsdb now return zero and 110577.2256877041 metres respectively.

```sql
SELECT ST_Distance(
  ST_GeomFromText('POINT(2 1)', 4326),
  ST_GeomFromText('LINESTRING(1 1,3 1)', 4326)
) AS on_meridian;

SELECT ST_Distance(
  ST_GeomFromText('POINT(4 1)', 4326),
  ST_GeomFromText('LINESTRING(3 1,3 1)', 4326)
) AS collapsed;
```

## How the distance is computed

Fsdb resolves exact endpoints before projecting. A repeated endpoint
reduces the segment to a single vertex. For points on one meridian the
arc calculation precedes the near-equality check. This preserves the
roughly 1.106 nanometres between
`POINT(0 1)` and `POINT(0.00000000000001 1)` in EPSG 4326.

For an interior projection, fsdb converts the coordinates using the
reference system's angular unit. It starts with a spherical projection,
then refines the nearest position in radians using Newton's method. The
[point-to-segment strategy](https://github.com/mysql/mysql-server/blob/mysql-8.4.11/extra/boost/boost_1_84_0/boost/geometry/strategies/geographic/distance_cross_track.hpp)
and [Andoyer inverse](https://github.com/mysql/mysql-server/blob/mysql-8.4.11/extra/boost/boost_1_84_0/boost/geometry/formulas/andoyer_inverse.hpp)
in MySQL's Boost sources explain why the seed and subsequent steps use
different distance calculations.

Rounding a product before adding it to another term can change the side
of a boundary or the endpoint chosen for projection. Fsdb uses separate
operations for the affected calculations on Linux ARM64 and x64 and
retains fused arithmetic on macOS ARM64. Bearings used for ring winding,
accepted turns and rejected contacts follow the same platform choice.
For example, each of the following MySQL results was reproduced by fsdb
on the corresponding platform.

| EPSG 4326 case | Linux ARM64 and x64 | macOS ARM64 |
|---|---:|---:|
| Distance from `POINT(88 1.00001)` to `LINESTRING(86 1,88 1)` in metres | 2.453529709 | 0.095359916 |
| `ST_Within` and `ST_Intersects` for `POINT(88 2.99999)` and the polygon below | 1, 1 | 0, 0 |

```sql
SELECT ST_Within(p, a), ST_Intersects(p, a)
FROM (
  SELECT ST_GeomFromText('POINT(88 2.99999)', 4326) AS p,
         ST_GeomFromText(
           'POLYGON((85 0,85 4,89 4,89 0,85 0),(86 1,88 1,88 3,86 3,86 1))',
           4326
         ) AS a
) AS shapes;
```

## Comparison

The baseline was `1b737c5d` and the final implementation was `991fbecc`.
Each column compares Release builds with MySQL 8.4.11 on the same platform.
Linux used the [pinned image](../compose.yaml) on ARM64 and its x64 image
under emulation on Apple silicon. macOS used native Homebrew MySQL.
The cells show differences before and after. A distance difference counted
at an absolute error of at least 0.01 metres, except for the tiny offsets
where the threshold was 10⁻¹² metres. Relations required exact agreement.

| Sample | Linux ARM64 | Linux x64 | macOS ARM64 |
|---|---:|---:|---:|
| 8,984 EPSG 4326 distances | 1,636 → 0 | 1,637 → 0 | 1,382 → 0 |
| 4,800 additional distances across three reference systems | 1,172 → 0 | 1,174 → 0 | 1,046 → 1 |
| 40 tiny coordinate offsets | 5 → 0 | 5 → 0 | 5 → 0 |
| 2,808 directed line/polygon relations near holes | 154 → 23 | 154 → 23 | 26 → 26 |

The first sample combines 3,234 short-distance and projection cases
(random seed 215472), ten controls at each of 175 latitudes and 4,000
endpoint cases (seed 376159). The additional sample uses seed 768301,
200 segments and eight checks per segment in each of SRIDs 4326, 4258
and 4267. The relation sweep checks both line directions for four seeded
cases and eight offsets at each of 175 latitudes. It compares
`ST_Crosses`, `ST_Touches`, `ST_Within` and `ST_Intersects` together.
These targeted samples overrepresent near-coincident coordinates.

The [geographic edge oracle](../scripts/geographic-edge-oracle.py) also
matched all 448 original and 1,000 seeded relations in each line direction
on each platform. Both Linux builds previously differed on one original
and six seeded directed cases. The 189 near-hole points now agree on
position and distance, including the one position and seven distances
that previously differed on Linux. The 49 polar points, four exterior
points, 100 seeded point-to-line distances and 7,168 overlay comparisons
also agreed. Overlay checks use both operand orders, both line directions
and a coordinate tolerance of 10⁻⁸ degrees.

The script starts native servers. The Linux replay used the same generators
and comparisons against container endpoints, recording the Linux MySQL
polar result above in place of the script's native expectation. The
[endpoint probe](../probes/geographic-endpoints/README.md) also passed
its default, `--crossing`, `--line-pairs 1000` and `--polygons` checks
against the pinned ARM64 server. Run `just test --filter-test-case geographic`
for the focused regressions without a MySQL installation.

## Remaining differences

The extra distance sample found one near-endpoint case in SRID 4258.
MySQL returned zero on all three platforms. Fsdb returned zero on Linux
and 0.09534668596559202 metres on macOS, unchanged from the baseline.
The [projection follow-up](2026-12-17-geographic-line-contacts.md#point-to-line-distance)
now returns zero on both ARM64 platforms.

```sql
SELECT ST_Distance(
  ST_GeomFromText('POINT(78.0693359787 -33.6122180511)', 4258),
  ST_GeomFromText(
    'LINESTRING(78.0693354611 -33.6122175336,78.4019568420 -32.6120324515)',
    4258
  )
) AS metres;
```

The wider relation sweep also found lines just inside the longitude
bounds of a hole. For this example MySQL returned 1 for both predicates
and fsdb returned 0 for both on all three platforms. The
[ring contact follow-up](2026-12-16-geographic-ring-position.md) now
matches both predicates. The [meridian turn comparison](2026-12-16-geographic-meridian-turns.md)
covers the case near the other corner.

```sql
SELECT ST_Touches(l, a), ST_Intersects(l, a)
FROM (
  SELECT ST_GeomFromText('LINESTRING(-2 1.0000001,0 1.0000001)', 4326) AS l,
         ST_GeomFromText(
           'POLYGON((-3 0,-3 4,1 4,1 0,-3 0),(-2 1,0 1,0 3,-2 3,-2 1))',
           4326
         ) AS a
) AS shapes;
```
