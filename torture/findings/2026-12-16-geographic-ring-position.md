# Geographic points and lines on polygon rings

The point below lies on the equatorial edge of a hole in EPSG 4326.
MySQL 8.4.11 returns `0, 1, 1, 0`. Fsdb previously returned `1, 0, 1, 0`,
putting the point in the polygon interior. Both engines now agree.

```sql
SELECT ST_Within(q, p), ST_Touches(q, p), ST_Intersects(q, p), ST_Distance(q, p)
FROM (
  SELECT ST_GeomFromText('POINT(0 2)', 4326) AS q,
         ST_GeomFromText(
           'POLYGON((-3 0,-3 4,1 4,1 0,-3 0),(-2 1,0 1,0 3,-2 3,-2 1))',
           4326
         ) AS p
) AS shapes;
```

Replacing the point with `LINESTRING(-2 1.0000001,0 1.0000001)` also gives
`0, 1, 1, 0` in both line directions. This resolves the
[earlier disjoint result](2026-12-16-geographic-linux-distances.md#remaining-differences).
The winding calculation already detected boundary contact. Reducing its
answer to a Boolean discarded that information. A second check based on
distance and segment alignment could then assign the wrong position.

Fsdb now keeps the winding result through the shell and hole checks.
For a multipolygon, an interior hit takes precedence over boundary contact.
Only outside points need a distance projection. Lines that run beside a
meridian can have different turns at the two corners, even when winding
places every sampled point on the edge.

## A line beside a hole

```sql
SELECT ST_Intersects(l, p), ST_Touches(l, p), ST_Within(l, p), ST_Crosses(l, p)
FROM (
  SELECT ST_GeomFromText(
           'LINESTRING(1.5 0.500000000000001,3 0.500000000000001)', 4326
         ) AS l,
         ST_GeomFromText(
           'POLYGON((0 0,0 4,4 4,4 0,0 0),(0.5 0.5,3.5 0.5,3.5 3.5,0.5 3.5,0.5 0.5))',
           4326
         ) AS p
) AS shapes;
```

The previous regression expected no intersection. The pinned and native
MySQL builds both give `1, 0, 0, 0`, as recorded in the
[October probe](2026-10-14-geographic-edge-topology-audit.md#near-machine-precision-hole-edge-offsets).
Replace both longitudes to reproduce the following results in both engines.

| Longitude | Intersects | Touches | Within | Crosses |
|---|---:|---:|---:|---:|
| `0.4999999999999` | 1 | 0 | 1 | 0 |
| `0.499999999999999` | 1 | 0 | 0 | 0 |
| `0.5` | 1 | 1 | 0 | 0 |
| `0.500000000000001` | 1 | 0 | 0 | 0 |
| `0.5000000000001` | 0 | 0 | 0 | 0 |

## Scope of the comparison

Each platform used its own MySQL 8.4.11 reference. Linux used the
[pinned image](../compose.yaml) on ARM64 and emulated x64. macOS used
a private ARM64 server. The table counts cases with at least one different
predicate from `9b4c66de` to `cd1cac94`. The deliberately close offsets
and repeated controls make these counts unsuitable for estimating the
frequency of errors in an application.

| Cases | Per platform | Linux ARM64 and x64, each | macOS ARM64 |
|---|---:|---:|---:|
| Points on shells and holes, both windings, SRIDs 4326, 4258 and 4267 | 1,080 | 72 → 0 | 72 → 0 |
| Two endpoints and both line directions at seven longitudes | 28 | 16 → 0 | 16 → 0 |
| [Earlier directed line sample](2026-12-16-geographic-linux-distances.md) | 2,808 | 23 → 19 | 26 → 22 |
| Six line lengths and placements beside shells, holes and split edges | 252 | 136 → 34 | 136 → 34 |
| Six locations, two meridians, both directions and varying offsets | 1,600 | 859 → 322 | 843 → 319 |
| Partial corner overlaps on 48 generated rectangles, seed 94081 | 1,536 | 895 → 310 | 898 → 310 |
| **Total** | **7,304** | **2,001 → 685** | **1,991 → 685** |

The line samples compare the four predicates above. The 28-case group
also checks disjointness. The point sample checks intersection, disjointness,
within, contains and both orders of touches. The 252-case group records
separate line/edge and endpoint diagnostics outside the four scored columns.
The first two groups also compare distance separately. All 1,108 distances
now agree within one centimetre, down from 16 differences.

All previously matching rows stayed correct, but some already failing
rows changed which predicates failed. Of 31,404 predicate values on each
Linux platform, 2,585 changed to match MySQL and 151 changed away from it.
On macOS those counts were 2,568 and 154. All three platforms ended with
1,203 individual predicate differences.

## Remaining differences

Both examples below describe `cd1cac94`. The
[meridian turn follow-up](2026-12-16-geographic-meridian-turns.md)
resolves them and lists the remaining cases.

* In the second query, use `LINESTRING(2 0.499999999999999,3.5 0.499999999999999)`.
  MySQL gives `1, 0, 0, 0`. Fsdb changed from `0, 0, 0, 0` to `1, 1, 0, 0`.
  The intersection now agrees but the extra touch remains a regression.
* On the first polygon, `LINESTRING(-2 2.9999999,0 2.9999999)` still
  crosses in fsdb and touches in MySQL. Moving a line to the other end
  of the same hole edge can change its relation.

Run `just test --filter-test-case geographic` for the SQL regressions.
Separately, the [edge probe](../scripts/geographic-edge-oracle.py)
matched 448 original and 5,000 seeded relations in each direction
on both ARM64 platforms, with seed 148731 and 2,500 generated polygons.
The 7,168 overlay checks per platform agreed at the probe's coordinate
tolerance of 10⁻⁸ degrees. The [endpoint checks](../probes/geographic-endpoints/README.md)
passed the default, `--polygons`, `--line-pairs 1000` and `--crossing` runs.
